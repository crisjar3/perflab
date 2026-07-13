using Npgsql;
using Testcontainers.PostgreSql;

namespace PerfLab.Benchmarks;

/// <summary>
/// Spins a real, ephemeral Postgres via Testcontainers (no mocks) and runs db/seed.sql
/// once. The 10M-row seed is expensive, so start this a single time in [GlobalSetup]
/// and share it across all benchmark invocations.
/// </summary>
public sealed class PostgresFixture : IAsyncDisposable
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16")
        .WithDatabase("perflab")
        .WithUsername("perflab")
        .WithPassword("perflab")
        // Default container /dev/shm is 64MB; a parallel VACUUM/query over the wide 10M-row table
        // overruns it ("53100: No space left on device"). Give it room, same as the load test.
        .WithCreateParameterModifier(p => p.HostConfig.ShmSize = 1L * 1024 * 1024 * 1024)
        .Build();

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();

        var seedSql = await File.ReadAllTextAsync(SeedPath());

        // Fast smoke runs: PERFLAB_SEED_ROWS shrinks the 40M events seed. event_tags derives from
        // events, so it scales down automatically.
        var rows = Environment.GetEnvironmentVariable("PERFLAB_SEED_ROWS");
        if (!string.IsNullOrEmpty(rows))
            seedSql = seedSql.Replace("generate_series(1, 40000000)", $"generate_series(1, {rows})");

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using (var cmd = new NpgsqlCommand(seedSql, conn) { CommandTimeout = 3600 })
            await cmd.ExecuteNonQueryAsync();

        // CRITICAL: set the visibility map so the covering index can serve index-ONLY scans. Without
        // it, every index read on the freshly-seeded (never-vacuumed) table falls back to heap fetches
        // for visibility checks — on the wide 10M-row table that turns a deep query into 100k random
        // heap reads and times out. VACUUM can't run inside the seed's transaction, so it's here.
        await using (var vacuum = new NpgsqlCommand("VACUUM (ANALYZE);", conn) { CommandTimeout = 3600 })
            await vacuum.ExecuteNonQueryAsync();

        // OLTP-style paginated read, not analytics: parallel workers only add /dev/shm pressure and
        // noise. Disable them so each measured op reflects a single-worker index scan. Applies to the
        // new connections each benchmark op opens.
        await using (var noParallel = new NpgsqlCommand(
            "ALTER DATABASE perflab SET max_parallel_workers_per_gather = 0;", conn))
            await noParallel.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    // Walk up from the binary until we find db/seed.sql at the repo root.
    private static string SeedPath()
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
}
