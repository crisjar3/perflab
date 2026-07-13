using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using NBomber.Contracts.Stats;
using NBomber.CSharp;
using NBomber.Http.CSharp;
using Npgsql;
using PerfLab.LoadTests;
using Testcontainers.PostgreSql;

// --- knobs ---
const string region = "eu";
const short type = 3;
const int size = 200;                    // LARGE page: makes full-entity materialization cost real,
                                         // so the baseline's tracking + heap fetch actually shows up
const int deepOffset = 100000;
string[] strategies = ["baseline", "v2", "v3"];

// Offered req/s ramp. Starts low: at 40M the baseline is ~250ms/op, so it saturates 2 CPU at only a
// handful of req/s — the low end is where its ceiling lives, the high end is for v2/v3.
int[] rates = [5, 10, 20, 40, 70, 110, 160, 220, 300, 400];
const int stepSec = 20;                 // measured seconds per rate step (sweeps break early, so the
                                        // whole 3-strategy run stays in minutes; bump for tighter tails)
const int warmupRate = 5;               // warm the cache/pool/prepared-statements first
const int warmupSec = 10;
const double failThresholdPct = 2.0;    // a strategy "breaks" when failures exceed this

// controlled environment: hard CPU + memory caps, identical for every strategy.
const long apiCpus = 2_000_000_000;                // 2 CPU
const long apiMemory = 2L * 1024 * 1024 * 1024;    // 2 GB
const long pgCpus = 4_000_000_000;                 // 4 CPU
const long pgMemory = 4L * 1024 * 1024 * 1024;     // 4 GB

var seedSql = await File.ReadAllTextAsync(FindSeed());
// Fast smoke runs: PERFLAB_SEED_ROWS shrinks the 40M events seed (event_tags scales with it).
var seedRows = Environment.GetEnvironmentVariable("PERFLAB_SEED_ROWS");
if (!string.IsNullOrEmpty(seedRows))
    seedSql = seedSql.Replace("generate_series(1, 40000000)", $"generate_series(1, {seedRows})");
var deepPage = deepOffset / size + 1;

Console.WriteLine("Building API image...");
var apiImage = new ImageFromDockerfileBuilder()
    .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), string.Empty)
    .WithDockerfile("src/PerfLab.Api/Dockerfile")
    .WithName("perflab-api-loadtest:latest")
    .WithCleanUp(false)
    .Build();
await apiImage.CreateAsync();

var session = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
const string reportsRoot = "reports";
var reportFolder = Path.Combine(reportsRoot, session);
var sweeps = new List<StrategySweep>();

// Seed ONE Postgres and reuse it across every strategy. A 40M-row seed is far too slow to repeat
// per strategy, and the DB is read-only during the sweep so sharing is safe. Each strategy still
// gets its own fresh, resource-capped API container, so the API side stays isolated.
await using var network = new NetworkBuilder().Build();
await network.CreateAsync();

await using var postgres = new PostgreSqlBuilder("postgres:16")
    .WithDatabase("perflab").WithUsername("perflab").WithPassword("perflab")
    .WithNetwork(network).WithNetworkAliases("postgres")
    .WithCreateParameterModifier(p =>
    {
        p.HostConfig.NanoCPUs = pgCpus;
        p.HostConfig.Memory = pgMemory;
        p.HostConfig.ShmSize = 1L * 1024 * 1024 * 1024; // 1GB /dev/shm for parallel-query shared memory
    })
    .Build();
await postgres.StartAsync();

var pgHostConn = postgres.GetConnectionString();
Console.WriteLine("Seeding Postgres once (the slow part at 40M rows)...");
await SeedAsync(pgHostConn, seedSql);
var (cursorCreated, cursorId) = await ResolveCursorAsync(pgHostConn, region, type, deepOffset);
Console.WriteLine("Seed complete. Starting sweeps.");

foreach (var strategy in strategies)
{
    Console.WriteLine($"\n########## SWEEP · {strategy} ##########");

    await using var api = new ContainerBuilder()
        .WithImage("perflab-api-loadtest:latest")
        .WithNetwork(network)
        // Max Pool Size 80 < Postgres' default 100 max_connections: the app self-limits to a pool
        // it can always satisfy, so the breaking point is honest "pool exhausted under load"
        // (identical for every strategy) instead of Postgres' hard "too many clients" error.
        // v3's tuned connection string is built from this base, so it inherits the same cap.
        .WithEnvironment("ConnectionStrings__Default",
            "Host=postgres;Port=5432;Database=perflab;Username=perflab;Password=perflab;Maximum Pool Size=80")
        .WithEnvironment("ASPNETCORE_URLS", "http://+:8080")
        .WithPortBinding(8080, true)
        .WithCreateParameterModifier(p =>
        {
            p.HostConfig.NanoCPUs = apiCpus;
            p.HostConfig.Memory = apiMemory;
        })
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/")))
        .Build();
    await api.StartAsync();

    var apiBase = new UriBuilder("http", api.Hostname, api.GetMappedPublicPort(8080)).Uri;
    using var client = new HttpClient { BaseAddress = apiBase, Timeout = TimeSpan.FromSeconds(60) };

    var url = strategy == "v3"
        ? $"/events?strategy=v3&region={region}&type={type}&size={size}" +
          $"&afterCreated={Uri.EscapeDataString(cursorCreated.ToString("O"))}&afterId={cursorId}"
        : $"/events?strategy={strategy}&region={region}&type={type}&size={size}&page={deepPage}";

    // Warm-up (discarded): warms the buffer cache, connection pool and (v3) prepared statements,
    // so the first measured step isn't a cold-start false-collapse.
    Console.WriteLine($"warm-up: {warmupRate} req/s for {warmupSec}s...");
    RunStep(client, url, warmupRate, warmupSec, Path.Combine(reportFolder, strategy, "warmup"), $"warmup_{strategy}");

    var steps = new List<SweepStep>();
    int? breakingRate = null, maxSustained = null;
    string? reason = null;

    foreach (var rate in rates)
    {
        Console.WriteLine($"  step: {rate} req/s...");
        var (rps, p95, failPct, ok, fail) =
            RunStep(client, url, rate, stepSec, Path.Combine(reportFolder, strategy, $"r{rate}"), $"{strategy}_r{rate}");
        steps.Add(new SweepStep(rate, rps, p95, failPct, ok, fail));
        Console.WriteLine($"    -> achieved {rps:F0} rps, p95 {p95:F0} ms, fail {failPct:F1}%");

        if (failPct <= failThresholdPct)
        {
            maxSustained = rate;
        }
        else
        {
            breakingRate = rate;
            reason = await ExtractReasonAsync(api);
            Console.WriteLine($"    !! BROKE at {rate} req/s — {reason}");
            break;
        }
    }

    sweeps.Add(new StrategySweep(strategy, breakingRate, maxSustained, reason, steps));

    await api.DisposeAsync();
    NpgsqlConnection.ClearAllPools();
}

Console.WriteLine("\n==================== SWEEP RESULT ====================");
Console.WriteLine($"{"strategy",-12}{"max sustained",16}{"breaks at",12}  why");
foreach (var st in sweeps)
    Console.WriteLine($"{st.Name,-12}{(st.MaxSustainedRate?.ToString() ?? "-"),16}{(st.BreakingRate?.ToString() ?? "no break"),12}  {st.Reason ?? "-"}");
Console.WriteLine("=====================================================");

var setup = new TestSetup(
    EndpointTemplate: $"GET /events?strategy={{strategy}}&region={region}&type={type}&size={size}",
    Pagination: $"DEEP page (~row {deepOffset:N0}) — baseline/v2 use OFFSET (?page={deepPage}), v3 uses a keyset cursor",
    Resources: $"API: 2 CPU / {apiMemory / (1024 * 1024 * 1024)}GB · Postgres: 4 CPU / {pgMemory / (1024 * 1024 * 1024)}GB · shm 1GB (hard caps, identical for all)",
    Database: "PostgreSQL 16 · events 40M rows + users/event_types/campaigns/devices (1:N) + tags (N:M) · covering index",
    SweepRange: $"{rates[0]}→{rates[^1]}",
    StepSeconds: stepSec, WarmupSeconds: warmupSec, FailThresholdPct: failThresholdPct);

var report = new SweepReport(session, setup, sweeps);
var htmlPath = ConsolidatedReport.Render(reportsRoot, report);
Console.WriteLine($"Report: {Path.GetFullPath(htmlPath)}");
return;

static (double Rps, double P95, double FailPct, long Ok, long Fail) RunStep(
    HttpClient client, string url, int rate, int seconds, string folder, string name)
{
    var scenario = Scenario.Create(name, async _ =>
        {
            var request = Http.CreateRequest("GET", url);
            return await Http.Send(client, request);
        })
        .WithoutWarmUp()
        .WithLoadSimulations(Simulation.Inject(rate, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(seconds)));

    var node = NBomberRunner
        .RegisterScenarios(scenario)
        .WithReportFolder(folder)
        .WithReportFormats(ReportFormat.Txt)
        .Run();

    var s = node.ScenarioStats[0];
    long ok = s.Ok.Request.Count, fail = s.Fail.Request.Count;
    var failPct = (ok + fail) > 0 ? 100.0 * fail / (ok + fail) : 0;
    return (s.Ok.Request.RPS, s.Ok.Latency.Percent95, failPct, ok, fail);
}

// Read the API container's logs and classify WHY the strategy started failing. Counts occurrences
// of each known signature and reports the DOMINANT one, so a single stray line can't mislabel it.
static async Task<string> ExtractReasonAsync(IContainer api)
{
    var (stdout, stderr) = await api.GetLogsAsync();
    var logs = stdout + "\n" + stderr;

    (string[] Keys, string Label)[] signatures =
    [
        (["connection pool has been exhausted"], "Npgsql connection pool exhausted (Max Pool Size reached — requests queued past the connection Timeout)"),
        (["53300", "too many clients"], "Postgres max_connections reached (too many clients)"),
        (["53100", "shared memory segment"], "Postgres /dev/shm exhausted by parallel-query workers"),
        (["57014", "canceling statement"], "query canceled / statement timeout"),
        (["Timeout during reading attempt"], "connection read timeout under load"),
    ];

    var best = ""; var bestCount = 0;
    foreach (var (keys, label) in signatures)
    {
        var count = keys.Sum(k => CountOccurrences(logs, k));
        if (count > bestCount) { bestCount = count; best = label; }
    }

    if (bestCount > 0) return $"{best} (×{bestCount})";
    if (logs.Contains("Exception")) return "HTTP 500 (unhandled exception) — see container logs";
    return "requests timed out client-side (server could not keep up)";
}

static int CountOccurrences(string haystack, string needle)
{
    int count = 0, i = 0;
    while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { count++; i += needle.Length; }
    return count;
}

static async Task SeedAsync(string connectionString, string seedSql)
{
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();

    await using (var cmd = new NpgsqlCommand(seedSql, conn) { CommandTimeout = 3600 })
        await cmd.ExecuteNonQueryAsync();

    // CRITICAL: VACUUM sets the visibility map. Without it, Postgres can't use an index-ONLY scan
    // and falls back to a parallel bitmap heap scan + sort, which exhausts /dev/shm under load
    // (error 53100) and makes the deep-OFFSET queries crash. VACUUM can't run in a transaction, so
    // it's its own command here (not in seed.sql). With it, all queries are fast index-only scans.
    await using (var vacuum = new NpgsqlCommand("VACUUM (ANALYZE);", conn) { CommandTimeout = 3600 })
        await vacuum.ExecuteNonQueryAsync();

    // Belt-and-suspenders: disable parallel query for this workload. It's an OLTP-style paginated
    // read, not analytics — parallel workers only add /dev/shm pressure. Guarantees the breaking
    // point reflects real capacity (CPU / connection pool), never a shared-memory artifact.
    await using (var noParallel = new NpgsqlCommand(
        "ALTER DATABASE perflab SET max_parallel_workers_per_gather = 0;", conn))
        await noParallel.ExecuteNonQueryAsync();
}

static async Task<(DateTime Created, long Id)> ResolveCursorAsync(
    string connectionString, string region, short type, int deepOffset)
{
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    // Clamp the offset to the partition size, so a small smoke seed still resolves a valid cursor.
    await using var cmd = new NpgsqlCommand(
        "SELECT created_at, id FROM events WHERE region=@r AND event_type_id=@t " +
        "ORDER BY created_at DESC, id DESC " +
        "OFFSET LEAST(@o, GREATEST((SELECT count(*) FROM events WHERE region=@r AND event_type_id=@t) - 1, 0)) " +
        "LIMIT 1", conn) { CommandTimeout = 120 };
    cmd.Parameters.AddWithValue("r", region);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("o", deepOffset);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetFieldValue<DateTime>(0), reader.GetInt64(1));
}

static string FindSeed()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "db", "seed.sql");
        if (File.Exists(candidate))
            return candidate;
        dir = dir.Parent;
    }

    throw new FileNotFoundException($"db/seed.sql not found walking up from {AppContext.BaseDirectory}");
}
