using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using NBomber.Contracts.Stats;
using NBomber.CSharp;
using NBomber.Http.CSharp;
using Npgsql;
using PerfLab.LoadTests;
using Testcontainers.PostgreSql;

if (args.Any(arg => arg is "--help" or "-h"))
{
    RunConfig.PrintHelp();
    return;
}

RunConfig config;
try
{
    config = RunConfig.Load(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    Console.Error.WriteLine("Run with --help to see the available flags.");
    Environment.ExitCode = 2;
    return;
}

var total = Stopwatch.StartNew();
var root = FindRepoRoot();
var seedSql = await LoadSeedSqlAsync(config);
var seedFingerprint = ShortHash($"seed-v2|{config.PostgresImage}|{config.SeedRows ?? "full"}|{seedSql}");
var seedVolume = $"perflab-seed-{seedFingerprint}";
var session = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
const string reportsRoot = "reports";
var reportFolder = Path.Combine(reportsRoot, session);
var deepPage = config.DeepOffset / config.Size + 1;

Console.WriteLine("PerfLab load sweep");
Console.WriteLine($"  mode: {config.SweepMode}");
Console.WriteLine($"  strategies: {string.Join(", ", config.Strategies)}");
Console.WriteLine($"  parallel strategies: {config.Parallelism}");
Console.WriteLine($"  rates: {string.Join(", ", config.Rates)}");
Console.WriteLine(config.SweepMode == "full"
    ? $"  duration per rate: {config.ConfirmStepSec}s"
    : $"  discovery/confirm: {config.DiscoveryStepSec}s / {config.ConfirmStepSec}s");
Console.WriteLine($"  seed: {seedFingerprint}");

await EnsureDockerAvailableAsync();
var (apiImage, apiFingerprint, apiImageReused) = await EnsureApiImageAsync(root, config);
var seedReused = await EnsureSeedTemplateAsync(config, seedSql, seedVolume);

var sweeps = await RunStrategiesAsync(
    config, seedVolume, apiImage, session, reportFolder, deepPage);

total.Stop();

Console.WriteLine("\n==================== SWEEP RESULT ====================");
Console.WriteLine($"{"strategy",-12}{"starts at",12}{"max sustained",16}{"breaks at",12}  why");
foreach (var st in sweeps)
    Console.WriteLine($"{st.Name,-12}{st.StartRate,12}{(st.MaxSustainedRate?.ToString() ?? "-"),16}{(st.BreakingRate?.ToString() ?? "no break"),12}  {st.Reason ?? "-"}");
Console.WriteLine("=====================================================");

var plannedLoadSeconds = config.Strategies.Length * config.WarmupSec
    + sweeps.SelectMany(s => s.Steps).Sum(s => s.DurationSeconds);
var legacyEquivalentSeconds = sweeps.Sum(s =>
{
    var rateCount = s.BreakingRate.HasValue
        ? Array.IndexOf(config.Rates, s.BreakingRate.Value) + 1
        : config.Rates.Length;
    if (rateCount <= 0)
        rateCount = config.Rates.Length;
    return config.WarmupSec + (rateCount * config.ConfirmStepSec);
});

var setup = new TestSetup(
    EndpointTemplate: $"GET /events?strategy={{strategy}}&region={config.Region}&type={config.Type}&size={config.Size}",
    Pagination: $"DEEP page (~row {config.DeepOffset:N0}) - baseline/v2 use OFFSET (?page={deepPage}), v3/v4 use a keyset cursor",
    Resources: $"API: 2 CPU / {config.ApiMemory / (1024 * 1024 * 1024)}GB; Postgres: 4 CPU / {config.PostgresMemory / (1024 * 1024 * 1024)}GB; shm 1GB (hard caps, identical for all)",
    Database: $"PostgreSQL 16; seed rows: {config.SeedRows ?? "40000000"}; covering index; one cloned DB volume per strategy",
    SweepMode: config.SweepMode,
    SweepRange: string.Join(",", config.Rates),
    DiscoveryStepSeconds: config.DiscoveryStepSec,
    ConfirmStepSeconds: config.ConfirmStepSec,
    WarmupSeconds: config.WarmupSec,
    FailThresholdPct: config.FailThresholdPct,
    SeedFingerprint: seedFingerprint,
    SeedReused: seedReused,
    ApiImage: $"{apiImage} ({apiFingerprint})",
    ApiImageReused: apiImageReused,
    Parallelism: config.Parallelism,
    WallClockSeconds: total.Elapsed.TotalSeconds,
    PlannedLoadSeconds: plannedLoadSeconds,
    LegacyEquivalentSeconds: legacyEquivalentSeconds);

var report = new SweepReport(session, setup, sweeps);
var htmlPath = ConsolidatedReport.Render(reportsRoot, report);
Console.WriteLine($"Report: {Path.GetFullPath(htmlPath)}");
return;

static async Task<List<StrategySweep>> RunStrategiesAsync(
    RunConfig config,
    string seedVolume,
    string apiImage,
    string session,
    string reportFolder,
    int deepPage)
{
    var results = new StrategySweep[config.Strategies.Length];

    if (config.Parallelism == 1)
    {
        for (var i = 0; i < config.Strategies.Length; i++)
        {
            var strategy = config.Strategies[i];
            var startRate = i == 0
                ? config.Rates[0]
                : results[i - 1].MaxSustainedRate ?? config.Rates[0];
            Console.WriteLine($"\n########## SWEEP - {strategy} (starts at {startRate} req/s) ##########");
            results[i] = await RunStrategyAsync(
                config, strategy, seedVolume, apiImage, session, reportFolder, deepPage, startRate);
        }

        return results.ToList();
    }

    using var slots = new SemaphoreSlim(config.Parallelism);
    var tasks = config.Strategies.Select((strategy, index) => Task.Run(async () =>
    {
        await slots.WaitAsync();
        try
        {
            Console.WriteLine($"\n########## SWEEP - {strategy} (parallel slot) ##########");
            results[index] = await RunStrategyAsync(
                config, strategy, seedVolume, apiImage, session, reportFolder, deepPage, config.Rates[0]);
        }
        finally
        {
            slots.Release();
        }
    })).ToArray();

    await Task.WhenAll(tasks);
    return results.ToList();
}

static async Task<StrategySweep> RunStrategyAsync(
    RunConfig config,
    string strategy,
    string seedVolume,
    string apiImage,
    string session,
    string reportFolder,
    int deepPage,
    int startRate)
{
    var strategyVolume = $"perflab-{Sanitize(session)}-{Sanitize(strategy)}";
    await RemoveVolumeAsync(strategyVolume);
    await CreateVolumeAsync(strategyVolume);

    try
    {
        Console.WriteLine($"Cloning seed volume {seedVolume} -> {strategyVolume}...");
        await CloneVolumeAsync(config.PostgresImage, seedVolume, strategyVolume);

        await using (var network = new NetworkBuilder().Build())
        {
            await network.CreateAsync();

            await using var postgres = BuildPostgres(config, strategyVolume)
                .WithNetwork(network)
                .WithNetworkAliases("postgres")
                .Build();
            await postgres.StartAsync();

            var (cursorCreated, cursorId) = await ResolveCursorAsync(
                postgres.GetConnectionString(), config.Region, config.Type, config.DeepOffset);

            await using var api = new ContainerBuilder(apiImage)
                .WithNetwork(network)
                .WithEnvironment("ConnectionStrings__Default",
                    "Host=postgres;Port=5432;Database=perflab;Username=perflab;Password=perflab;Maximum Pool Size=80")
                .WithEnvironment("ASPNETCORE_URLS", "http://+:8080")
                .WithPortBinding(8080, true)
                .WithCreateParameterModifier(p =>
                {
                    p.HostConfig ??= new();
                    p.HostConfig.NanoCPUs = config.ApiCpus;
                    p.HostConfig.Memory = config.ApiMemory;
                })
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/")))
                .Build();
            await api.StartAsync();

            var apiBase = new UriBuilder("http", api.Hostname, api.GetMappedPublicPort(8080)).Uri;
            using var client = new HttpClient { BaseAddress = apiBase, Timeout = TimeSpan.FromSeconds(60) };
            var url = strategy is "v3" or "v4"
                ? $"/events?strategy={strategy}&region={config.Region}&type={config.Type}&size={config.Size}" +
                  $"&afterCreated={Uri.EscapeDataString(cursorCreated.ToString("O"))}&afterId={cursorId}"
                : $"/events?strategy={strategy}&region={config.Region}&type={config.Type}&size={config.Size}&page={deepPage}";

            if (config.WarmupSec > 0)
            {
                Console.WriteLine($"warm-up: {config.WarmupRate} req/s for {config.WarmupSec}s...");
                RunStep(client, url, "warmup", config.WarmupRate, config.WarmupSec,
                    Path.Combine(reportFolder, strategy, "warmup"), $"warmup_{strategy}");
            }
            else
            {
                Console.WriteLine("warm-up: skipped");
            }

            StrategySweep sweep = config.SweepMode.Equals("full", StringComparison.OrdinalIgnoreCase)
                ? await RunFullSweepAsync(config, client, url, api, strategy, strategyVolume, reportFolder, startRate)
                : await RunFastConfirmedSweepAsync(config, client, url, api, strategy, strategyVolume, reportFolder, startRate);

            await api.DisposeAsync();
            await postgres.DisposeAsync();
            return sweep;
        }
    }
    finally
    {
        await RemoveVolumeAsync(strategyVolume);
    }
}

static async Task<StrategySweep> RunFastConfirmedSweepAsync(
    RunConfig config,
    HttpClient client,
    string url,
    IContainer api,
    string strategy,
    string strategyVolume,
    string reportFolder,
    int startRate)
{
    var steps = new List<SweepStep>();
    int? maxSustained = null;
    int? breakingRate = null;
    string? reason = null;
    var rateIndex = Array.IndexOf(config.Rates, startRate);
    if (rateIndex < 0)
        throw new InvalidOperationException($"Starting rate {startRate} is not in the configured rate list.");

    while (rateIndex < config.Rates.Length)
    {
        SweepStep? discoveryFail = null;
        for (; rateIndex < config.Rates.Length; rateIndex++)
        {
            var rate = config.Rates[rateIndex];
            var step = RunMeasuredStep(config, client, url, strategy, reportFolder, "discovery", rate, config.DiscoveryStepSec);
            steps.Add(step);

            if (!Passed(config, step))
            {
                discoveryFail = step;
                rateIndex++;
                break;
            }
        }

        if (discoveryFail is null)
        {
            var topIndex = config.Rates.Length - 1;
            var confirmedTop = Confirm(config, client, url, strategy, reportFolder, config.Rates[topIndex], steps);
            if (Passed(config, confirmedTop))
            {
                maxSustained = confirmedTop.Rate;
                break;
            }

            maxSustained = ConfirmHighestPassing(config, client, url, strategy, reportFolder, steps, topIndex - 1);
            breakingRate = confirmedTop.Rate;
            reason = await ExtractReasonAsync(api);
            break;
        }

        var failIndex = Array.IndexOf(config.Rates, discoveryFail.Rate);
        maxSustained = ConfirmHighestPassing(config, client, url, strategy, reportFolder, steps, failIndex - 1);
        var confirmedFail = Confirm(config, client, url, strategy, reportFolder, discoveryFail.Rate, steps);

        if (!Passed(config, confirmedFail))
        {
            breakingRate = confirmedFail.Rate;
            reason = await ExtractReasonAsync(api);
            break;
        }

        maxSustained = confirmedFail.Rate;
        rateIndex = failIndex + 1;
    }

    return new StrategySweep(strategy, startRate, breakingRate, maxSustained, reason, strategyVolume, steps);
}

static async Task<StrategySweep> RunFullSweepAsync(
    RunConfig config,
    HttpClient client,
    string url,
    IContainer api,
    string strategy,
    string strategyVolume,
    string reportFolder,
    int startRate)
{
    var steps = new List<SweepStep>();
    int? maxSustained = null;
    int? breakingRate = null;
    string? reason = null;
    var startIndex = Array.IndexOf(config.Rates, startRate);
    if (startIndex < 0)
        throw new InvalidOperationException($"Starting rate {startRate} is not in the configured rate list.");

    var startingStep = RunMeasuredStep(
        config, client, url, strategy, reportFolder, "confirmed", startRate, config.ConfirmStepSec);
    steps.Add(startingStep);

    if (Passed(config, startingStep))
    {
        maxSustained = startRate;

        for (var i = startIndex + 1; i < config.Rates.Length; i++)
        {
            var rate = config.Rates[i];
            var step = RunMeasuredStep(
                config, client, url, strategy, reportFolder, "confirmed", rate, config.ConfirmStepSec);
            steps.Add(step);
            if (Passed(config, step))
            {
                maxSustained = rate;
                continue;
            }

            breakingRate = rate;
            reason = await ExtractReasonAsync(api);
            Console.WriteLine(
                $"    -> {strategy} exceeded the {config.FailThresholdPct:0.##}% failure threshold at {rate} req/s; " +
                "skipping higher rates.");
            break;
        }
    }
    else
    {
        breakingRate = startRate;
        Console.WriteLine(
            $"    -> {strategy} failed at the inherited starting rate {startRate} req/s; probing lower rates.");

        for (var i = startIndex - 1; i >= 0; i--)
        {
            var rate = config.Rates[i];
            var step = RunMeasuredStep(
                config, client, url, strategy, reportFolder, "confirmed", rate, config.ConfirmStepSec);
            steps.Add(step);
            if (Passed(config, step))
            {
                maxSustained = rate;
                break;
            }

            breakingRate = rate;
        }

        reason = await ExtractReasonAsync(api);
        Console.WriteLine(maxSustained.HasValue
            ? $"    -> {strategy} boundary found: sustains {maxSustained} req/s and breaks at {breakingRate} req/s."
            : $"    -> {strategy} did not sustain the lowest configured rate {config.Rates[0]} req/s.");
    }

    return new StrategySweep(strategy, startRate, breakingRate, maxSustained, reason, strategyVolume, steps);
}

static int? ConfirmHighestPassing(
    RunConfig config,
    HttpClient client,
    string url,
    string strategy,
    string reportFolder,
    List<SweepStep> steps,
    int startIndex)
{
    for (var i = startIndex; i >= 0; i--)
    {
        var confirmed = Confirm(config, client, url, strategy, reportFolder, config.Rates[i], steps);
        if (Passed(config, confirmed))
            return confirmed.Rate;
    }

    return null;
}

static SweepStep Confirm(
    RunConfig config,
    HttpClient client,
    string url,
    string strategy,
    string reportFolder,
    int rate,
    List<SweepStep> steps)
{
    var step = RunMeasuredStep(config, client, url, strategy, reportFolder, "confirmed", rate, config.ConfirmStepSec);
    steps.Add(step);
    return step;
}

static SweepStep RunMeasuredStep(
    RunConfig config,
    HttpClient client,
    string url,
    string strategy,
    string reportFolder,
    string phase,
    int rate,
    int seconds)
{
    var folder = Path.Combine(reportFolder, strategy, $"{phase}_r{rate}_{seconds}s");
    var name = $"{strategy}_{phase}_r{rate}_{seconds}s";
    Console.WriteLine($"  {phase}: {rate} req/s for {seconds}s...");
    var step = RunStep(client, url, phase, rate, seconds, folder, name);
    Console.WriteLine($"    -> achieved {step.AchievedRps:F0} rps, p95 {step.P95:F0} ms, fail {step.FailPct:F1}%");
    return step;
}

static bool Passed(RunConfig config, SweepStep step) => step.FailPct <= config.FailThresholdPct;

static SweepStep RunStep(
    HttpClient client,
    string url,
    string phase,
    int rate,
    int seconds,
    string folder,
    string name)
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
    return new SweepStep(phase, rate, seconds, s.Ok.Request.RPS, s.Ok.Latency.Percent95, failPct, ok, fail);
}

static async Task<bool> EnsureSeedTemplateAsync(RunConfig config, string seedSql, string seedVolume)
{
    var exists = await DockerResourceExistsAsync("volume", seedVolume);
    if (exists && config.ReuseSeed && !config.ForceReseed)
    {
        Console.WriteLine($"Reusing seed template volume: {seedVolume}");
        return true;
    }

    if (exists)
        await RemoveVolumeAsync(seedVolume);

    Console.WriteLine($"Creating seed template volume: {seedVolume}");
    await CreateVolumeAsync(seedVolume);

    try
    {
        await using var postgres = BuildPostgres(config, seedVolume).Build();
        await postgres.StartAsync();
        Console.WriteLine("Seeding Postgres template (the slow part at 40M rows)...");
        await SeedAsync(postgres.GetConnectionString(), seedSql);
        await postgres.DisposeAsync();
        Console.WriteLine("Seed template complete.");
        return false;
    }
    catch
    {
        await RemoveVolumeAsync(seedVolume);
        throw;
    }
}

static PostgreSqlBuilder BuildPostgres(RunConfig config, string volumeName) =>
    new PostgreSqlBuilder(config.PostgresImage)
        .WithDatabase("perflab")
        .WithUsername("perflab")
        .WithPassword("perflab")
        .WithVolumeMount(volumeName, "/var/lib/postgresql/data")
        .WithCreateParameterModifier(p =>
        {
            p.HostConfig ??= new();
            p.HostConfig.NanoCPUs = config.PostgresCpus;
            p.HostConfig.Memory = config.PostgresMemory;
            p.HostConfig.ShmSize = config.PostgresShm;
        });

static async Task<(string Image, string Fingerprint, bool Reused)> EnsureApiImageAsync(string root, RunConfig config)
{
    var fingerprint = HashProjectInputs(root);
    var image = $"perflab-api-loadtest:{fingerprint}";
    if (await DockerResourceExistsAsync("image", image))
    {
        Console.WriteLine($"Reusing API image: {image}");
        return (image, fingerprint, true);
    }

    Console.WriteLine($"Building API image: {image}");
    var apiImage = new ImageFromDockerfileBuilder()
        .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), string.Empty)
        .WithDockerfile("src/PerfLab.Api/Dockerfile")
        .WithName(image)
        .WithCleanUp(false)
        .Build();
    await apiImage.CreateAsync();
    return (image, fingerprint, false);
}

static async Task<string> LoadSeedSqlAsync(RunConfig config)
{
    var seedSql = await File.ReadAllTextAsync(FindSeed());
    if (!string.IsNullOrEmpty(config.SeedRows))
        seedSql = seedSql.Replace("generate_series(1, 40000000)", $"generate_series(1, {config.SeedRows})");
    return seedSql;
}

static async Task SeedAsync(string connectionString, string seedSql)
{
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();

    await using (var cmd = new NpgsqlCommand(seedSql, conn) { CommandTimeout = 3600 })
        await cmd.ExecuteNonQueryAsync();

    await using (var vacuum = new NpgsqlCommand("VACUUM (ANALYZE);", conn) { CommandTimeout = 3600 })
        await vacuum.ExecuteNonQueryAsync();

    await using (var noParallel = new NpgsqlCommand(
        "ALTER DATABASE perflab SET max_parallel_workers_per_gather = 0;", conn))
        await noParallel.ExecuteNonQueryAsync();
}

static async Task<(DateTime Created, long Id)> ResolveCursorAsync(
    string connectionString, string region, short type, int deepOffset)
{
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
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

static async Task<string> ExtractReasonAsync(IContainer api)
{
    var (stdout, stderr) = await api.GetLogsAsync();
    var logs = stdout + "\n" + stderr;

    (string[] Keys, string Label)[] signatures =
    [
        (["connection pool has been exhausted"], "Npgsql connection pool exhausted (Max Pool Size reached; requests queued past the connection Timeout)"),
        (["53300", "too many clients"], "Postgres max_connections reached (too many clients)"),
        (["53100", "shared memory segment"], "Postgres /dev/shm exhausted by parallel-query workers"),
        (["57014", "canceling statement"], "query canceled / statement timeout"),
        (["Timeout during reading attempt"], "connection read timeout under load"),
    ];

    var best = "";
    var bestCount = 0;
    foreach (var (keys, label) in signatures)
    {
        var count = keys.Sum(k => CountOccurrences(logs, k));
        if (count > bestCount)
        {
            bestCount = count;
            best = label;
        }
    }

    if (bestCount > 0)
        return $"{best} (x{bestCount})";
    if (logs.Contains("Exception", StringComparison.Ordinal))
        return "HTTP 500 (unhandled exception); see container logs";
    return "requests timed out client-side (server could not keep up)";
}

static int CountOccurrences(string haystack, string needle)
{
    int count = 0, i = 0;
    while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
    {
        count++;
        i += needle.Length;
    }
    return count;
}

static async Task<bool> DockerResourceExistsAsync(string type, string name)
{
    var result = await RunDockerAsync([type, "inspect", name], allowFailure: true);
    return result.ExitCode == 0;
}

static async Task EnsureDockerAvailableAsync()
{
    var result = await RunDockerAsync(["version", "--format", "{{.Server.Version}}"], allowFailure: true);
    if (result.ExitCode != 0)
    {
        throw new InvalidOperationException(
            "Docker is not available. Start Docker Desktop and rerun the load test.\n" +
            result.StandardError);
    }
}

static async Task CreateVolumeAsync(string name) =>
    await RunDockerAsync(["volume", "create", name], allowFailure: false);

static async Task RemoveVolumeAsync(string name) =>
    await RunDockerAsync(["volume", "rm", "-f", name], allowFailure: true);

static async Task CloneVolumeAsync(string image, string source, string destination) =>
    await RunDockerAsync(
        [
            "run", "--rm",
            "-v", $"{source}:/from:ro",
            "-v", $"{destination}:/to",
            image,
            "bash", "-lc", "cd /from && tar -cpf - . | tar -xpf - -C /to"
        ],
        allowFailure: false);

static async Task<DockerResult> RunDockerAsync(string[] args, bool allowFailure)
{
    var psi = new ProcessStartInfo("docker")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (var arg in args)
        psi.ArgumentList.Add(arg);

    using var process = Process.Start(psi)
        ?? throw new InvalidOperationException("Failed to start docker CLI.");
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    var stderrTask = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    var result = new DockerResult(process.ExitCode, await stdoutTask, await stderrTask);

    if (result.ExitCode != 0 && !allowFailure)
    {
        var command = "docker " + string.Join(" ", args);
        throw new InvalidOperationException($"{command} failed with exit code {result.ExitCode}\n{result.StandardError}");
    }

    return result;
}

static string HashProjectInputs(string root)
{
    var files = new List<string>
    {
        Path.Combine(root, "Directory.Build.props"),
        Path.Combine(root, "src", "PerfLab.Api", "Dockerfile"),
    };
    AddFiles(files, Path.Combine(root, "src", "PerfLab.Api"));
    AddFiles(files, Path.Combine(root, "src", "PerfLab.Core"));

    using var sha = SHA256.Create();
    foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
    {
        if (!File.Exists(file))
            continue;
        var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
        UpdateHash(sha, Encoding.UTF8.GetBytes(rel));
        UpdateHash(sha, File.ReadAllBytes(file));
    }
    sha.TransformFinalBlock([], 0, 0);
    return ToHex(sha.Hash!)[..16];
}

static void AddFiles(List<string> files, string directory)
{
    if (!Directory.Exists(directory))
        return;
    files.AddRange(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Where(path => !IsBuildOutput(path)));
}

static bool IsBuildOutput(string path)
{
    var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    return parts.Contains("bin", StringComparer.OrdinalIgnoreCase)
        || parts.Contains("obj", StringComparer.OrdinalIgnoreCase);
}

static string ShortHash(string value)
{
    using var sha = SHA256.Create();
    return ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(value)))[..16];
}

static void UpdateHash(HashAlgorithm hash, byte[] bytes)
{
    hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
    hash.TransformBlock([0], 0, 1, null, 0);
}

static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PerfLab.sln")))
            return dir.FullName;
        dir = dir.Parent;
    }

    throw new FileNotFoundException($"PerfLab.sln not found walking up from {AppContext.BaseDirectory}");
}

static string FindSeed()
{
    var root = FindRepoRoot();
    var candidate = Path.Combine(root, "db", "seed.sql");
    if (File.Exists(candidate))
        return candidate;

    throw new FileNotFoundException($"db/seed.sql not found under {root}");
}

static string Sanitize(string value)
{
    var chars = value.ToLowerInvariant()
        .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-')
        .ToArray();
    return new string(chars);
}

sealed record DockerResult(int ExitCode, string StandardOutput, string StandardError);

sealed record RunConfig(
    string SweepMode,
    string Region,
    short Type,
    int Size,
    int DeepOffset,
    string[] Strategies,
    int Parallelism,
    int[] Rates,
    int DiscoveryStepSec,
    int ConfirmStepSec,
    int WarmupRate,
    int WarmupSec,
    double FailThresholdPct,
    bool ReuseSeed,
    bool ForceReseed,
    string? SeedRows,
    string PostgresImage,
    long ApiCpus,
    long ApiMemory,
    long PostgresCpus,
    long PostgresMemory,
    long PostgresShm)
{
    private static readonly string[] DefaultStrategies = ["baseline", "v2", "v3", "v4"];
    private static readonly int[] DefaultRates = [5, 10, 20, 40, 70, 110, 160, 220, 300, 400, 600, 900];
    private static readonly HashSet<string> KnownStrategies =
        new(DefaultStrategies, StringComparer.OrdinalIgnoreCase);

    public static RunConfig Load(string[] args)
    {
        var config = new RunConfig(
            SweepMode: Env("PERFLAB_SWEEP_MODE", "full"),
            Region: Env("PERFLAB_REGION", "eu"),
            Type: (short)EnvInt("PERFLAB_TYPE", 3),
            Size: EnvInt("PERFLAB_SIZE", 200),
            DeepOffset: EnvInt("PERFLAB_DEEP_OFFSET", 100_000),
            Strategies: EnvList("PERFLAB_STRATEGIES", DefaultStrategies),
            Parallelism: EnvInt("PERFLAB_PARALLEL", 1),
            Rates: EnvIntList("PERFLAB_RATES", DefaultRates),
            DiscoveryStepSec: EnvInt("PERFLAB_DISCOVERY_STEP_SEC", 10),
            ConfirmStepSec: EnvInt("PERFLAB_CONFIRM_STEP_SEC", 100),
            WarmupRate: EnvInt("PERFLAB_WARMUP_RATE", 5),
            WarmupSec: EnvInt("PERFLAB_WARMUP_SEC", 10),
            FailThresholdPct: EnvDouble("PERFLAB_FAIL_THRESHOLD_PCT", 2.0),
            ReuseSeed: EnvBool("PERFLAB_REUSE_SEED", true),
            ForceReseed: EnvBool("PERFLAB_FORCE_RESEED", false),
            SeedRows: Environment.GetEnvironmentVariable("PERFLAB_SEED_ROWS"),
            PostgresImage: Env("PERFLAB_POSTGRES_IMAGE", "postgres:16"),
            ApiCpus: 2_000_000_000,
            ApiMemory: 2L * 1024 * 1024 * 1024,
            PostgresCpus: 4_000_000_000,
            PostgresMemory: 4L * 1024 * 1024 * 1024,
            PostgresShm: 1L * 1024 * 1024 * 1024);

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--")
                continue;

            var equalsIndex = token.IndexOf('=');
            var name = (equalsIndex >= 0 ? token[..equalsIndex] : token).ToLowerInvariant();
            var inlineValue = equalsIndex >= 0 ? token[(equalsIndex + 1)..] : null;

            string ReadValue()
            {
                if (!string.IsNullOrWhiteSpace(inlineValue))
                    return inlineValue;
                if (++i >= args.Length || args[i].StartsWith('-'))
                    throw new ArgumentException($"{name} requires a value.");
                return args[i];
            }

            switch (name)
            {
                case "--strategies":
                case "--versions":
                case "-s":
                    config = config with { Strategies = ParseList(ReadValue(), name) };
                    break;
                case "--parallel":
                case "-p":
                    config = config with { Parallelism = ParsePositiveInt(ReadValue(), name) };
                    break;
                case "--rates":
                case "--rate":
                case "-r":
                    config = config with { Rates = ParseIntList(ReadValue(), name) };
                    break;
                case "--duration":
                case "--confirm-seconds":
                case "-d":
                    config = config with { ConfirmStepSec = ParsePositiveInt(ReadValue(), name) };
                    break;
                case "--discovery-seconds":
                    config = config with { DiscoveryStepSec = ParsePositiveInt(ReadValue(), name) };
                    break;
                case "--test":
                    var (rate, duration) = ParseTest(ReadValue());
                    config = config with
                    {
                        SweepMode = "full",
                        Rates = [rate],
                        ConfirmStepSec = duration
                    };
                    break;
                case "--mode":
                case "--sweep-mode":
                    config = config with { SweepMode = ReadValue() };
                    break;
                case "--full":
                    config = config with { SweepMode = "full" };
                    break;
                case "--fast":
                    config = config with { SweepMode = "fast-confirmed" };
                    break;
                case "--all":
                    config = config with
                    {
                        SweepMode = "full",
                        Strategies = DefaultStrategies,
                        Rates = DefaultRates
                    };
                    break;
                case "--warmup-seconds":
                    config = config with { WarmupSec = ParseNonNegativeInt(ReadValue(), name) };
                    break;
                case "--warmup-rate":
                    config = config with { WarmupRate = ParsePositiveInt(ReadValue(), name) };
                    break;
                case "--no-warmup":
                    config = config with { WarmupSec = 0 };
                    break;
                case "--seed-rows":
                    var seedRows = ReadValue();
                    config = config with
                    {
                        SeedRows = seedRows.Equals("full", StringComparison.OrdinalIgnoreCase)
                            ? null
                            : ParsePositiveInt(seedRows, name).ToString(CultureInfo.InvariantCulture)
                    };
                    break;
                case "--deep-offset":
                    config = config with { DeepOffset = ParseNonNegativeInt(ReadValue(), name) };
                    break;
                case "--size":
                    config = config with { Size = ParsePositiveInt(ReadValue(), name) };
                    break;
                case "--region":
                    config = config with { Region = ReadValue() };
                    break;
                case "--type":
                    var type = ParsePositiveInt(ReadValue(), name);
                    if (type > short.MaxValue)
                        throw new ArgumentException($"{name} must be <= {short.MaxValue}.");
                    config = config with { Type = (short)type };
                    break;
                case "--fail-threshold":
                    config = config with { FailThresholdPct = ParsePercentage(ReadValue(), name) };
                    break;
                case "--reuse-seed":
                    config = config with { ReuseSeed = true };
                    break;
                case "--no-reuse-seed":
                    config = config with { ReuseSeed = false };
                    break;
                case "--force-reseed":
                    config = config with { ForceReseed = true };
                    break;
                case "--postgres-image":
                    config = config with { PostgresImage = ReadValue() };
                    break;
                case "--help":
                case "-h":
                    break;
                default:
                    throw new ArgumentException($"Unknown flag '{token}'.");
            }
        }

        return Validate(config);
    }

    public static void PrintHelp() => Console.WriteLine(
        """
        PerfLab HTTP load runner

        Usage:
          dotnet run -c Release --project tests/PerfLab.LoadTests -- [flags]

        Defaults:
          Runs configured rates in ascending order over baseline,v2,v3,v4.
          Each strategy stops after its first rate above the failure threshold.
          Sequential strategies start at the previous strategy's max sustained rate.
          Strategies run sequentially (--parallel 1) for official fair comparisons.

        Selection and scheduling:
          -s, --strategies, --versions <list>  baseline,v2,v3,v4
          -p, --parallel <n>                   Maximum strategies active at once
          -r, --rate, --rates <list>           Offered request rates, comma-separated
          -d, --duration <seconds>             Duration of each confirmed/full rate
              --test <rate:seconds>            One exact full test, e.g. 600:150
              --mode <full|fast-confirmed>     Sweep algorithm
              --full / --fast                  Mode shortcuts
              --all                            Restore all strategies, rates, and full mode

        Warmup and data:
              --warmup-seconds <n>             Set to 0 or use --no-warmup to skip
              --warmup-rate <rps>
              --seed-rows <n|full>
              --deep-offset <n>
              --size <1..500>
              --region <value>
              --type <value>
              --fail-threshold <0..100>
              --reuse-seed / --no-reuse-seed / --force-reseed

        Examples:
          # V3 and V4 concurrently, exactly 600 req/s for 150 seconds each
          dotnet run -c Release --project tests/PerfLab.LoadTests -- --strategies v3,v4 --parallel 2 --test 600:150

          # Sequential fast-confirmed sweep on selected versions and rates
          dotnet run -c Release --project tests/PerfLab.LoadTests -- --strategies v2,v3,v4 --fast --rates 70,160,300

        Existing PERFLAB_* environment variables remain supported; CLI flags override them.
        Parallel mode keeps containers, networks, and DB volumes isolated, but strategies contend
        for host CPU and I/O. Use --parallel 1 for official performance comparisons.
        """);

    private static RunConfig Validate(RunConfig config)
    {
        var mode = config.SweepMode.Trim().ToLowerInvariant();
        if (mode is not ("full" or "fast-confirmed"))
            throw new ArgumentException("--mode must be 'full' or 'fast-confirmed'.");

        var strategies = config.Strategies
            .Select(value => value.Trim().ToLowerInvariant())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (strategies.Length == 0)
            throw new ArgumentException("At least one strategy is required.");

        var unknown = strategies.Where(value => !KnownStrategies.Contains(value)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException(
                $"Unknown strategies: {string.Join(", ", unknown)}. Valid values: {string.Join(", ", DefaultStrategies)}.");

        if (config.Size is < 1 or > 500)
            throw new ArgumentException("--size must be between 1 and 500.");
        if (config.Rates.Length == 0)
            throw new ArgumentException("At least one positive rate is required.");
        if (config.Parallelism < 1)
            throw new ArgumentException("--parallel must be greater than zero.");
        if (string.IsNullOrWhiteSpace(config.Region))
            throw new ArgumentException("--region cannot be empty.");

        return config with
        {
            SweepMode = mode,
            Strategies = strategies,
            Rates = config.Rates.Distinct().Order().ToArray(),
            Parallelism = Math.Min(config.Parallelism, strategies.Length)
        };
    }

    private static (int Rate, int Duration) ParseTest(string value)
    {
        var parts = value.Split([':', '@', 'x', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            throw new ArgumentException("--test must use RATE:SECONDS, for example --test 600:150.");
        return (ParsePositiveInt(parts[0], "--test rate"), ParsePositiveInt(parts[1], "--test duration"));
    }

    private static string[] ParseList(string value, string name)
    {
        var parsed = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parsed.Length > 0 ? parsed : throw new ArgumentException($"{name} requires at least one value.");
    }

    private static int[] ParseIntList(string value, string name)
    {
        var parsed = ParseList(value, name).Select(item => ParsePositiveInt(item, name)).ToArray();
        return parsed.Distinct().Order().ToArray();
    }

    private static int ParsePositiveInt(string value, string name)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            throw new ArgumentException($"{name} must be a positive integer.");
        return parsed;
    }

    private static int ParseNonNegativeInt(string value, string name)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            throw new ArgumentException($"{name} must be a non-negative integer.");
        return parsed;
    }

    private static double ParsePercentage(string value, string name)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || parsed is < 0 or > 100)
            throw new ArgumentException($"{name} must be between 0 and 100.");
        return parsed;
    }

    private static string Env(string key, string fallback) =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))
            ? fallback
            : Environment.GetEnvironmentVariable(key)!.Trim();

    private static bool EnvBool(string key, bool fallback)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static int EnvInt(string key, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }

    private static double EnvDouble(string key, double fallback)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return double.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }

    private static string[] EnvList(string key, string[] fallback)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var parsed = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parsed.Length == 0 ? fallback : parsed;
    }

    private static int[] EnvIntList(string key, int[] fallback)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var parsed = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var n) ? n : 0)
            .Where(x => x > 0)
            .Distinct()
            .Order()
            .ToArray();
        return parsed.Length == 0 ? fallback : parsed;
    }
}
