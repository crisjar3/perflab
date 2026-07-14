using BenchmarkDotNet.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PerfLab.Core.Contracts;
using PerfLab.Core.Data;

namespace PerfLab.Benchmarks;

/// <summary>
/// Measures the data-access layer against a real seeded Postgres, on a DEEP page — the same shape
/// the load test hits. <see cref="MemoryDiagnoser"/> is the star here: the allocations/op column is
/// the clearest evidence for why AsNoTracking + projection wins (the baseline allocates a full wide
/// entity + a change-tracking snapshot per row; v2 allocates only the DTO). v3 adds the row-value
/// keyset seek, so it also stops reading the 100k rows the OFFSET paths scan past.
/// </summary>
[MemoryDiagnoser]
public class EventsQueryBenchmarks
{
    private const string Region = "eu";
    private const short Type = 3;
    private static readonly int DeepOffset =
        int.TryParse(Environment.GetEnvironmentVariable("PERFLAB_DEEP_OFFSET"), out var offset)
            ? offset
            : 100_000;

    private PostgresFixture _fixture = null!;
    private DbContextOptions<AppDbContext> _options = null!;
    private DbContextOptions<TunedDbContext> _tunedOptions = null!;
    private NpgsqlDataSource _rawDataSource = null!;
    private DateTime _cursorCreated;
    private long _cursorId;

    [Params(300)]
    public int PageSize { get; set; }

    private int DeepPage => DeepOffset / PageSize + 1;

    [GlobalSetup]
    public void Setup()
    {
        _fixture = new PostgresFixture();
        _fixture.InitializeAsync().GetAwaiter().GetResult();

        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;

        // v3's context: auto-prepared statements, matching the API's tuned connection string.
        var tuned = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { MaxAutoPrepare = 20 }.ConnectionString;
        _tunedOptions = new DbContextOptionsBuilder<TunedDbContext>()
            .UseNpgsql(tuned)
            .Options;
        var raw = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            MinPoolSize = 10,
            MaxAutoPrepare = 128,
            AutoPrepareMinUsages = 1,
            NoResetOnClose = true
        }.ConnectionString;
        _rawDataSource = NpgsqlDataSource.Create(raw);

        // Resolve the keyset cursor sitting at the deep offset, so v3 seeks to the same page the
        // OFFSET paths scan to.
        (_cursorCreated, _cursorId) = ResolveCursor().GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _rawDataSource.Dispose();
        _fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> Baseline_FullEntity_Offset()
    {
        await using var db = new AppDbContext(_options);
        var query = new EventQuery(Region, Type, From: null, To: null, Page: DeepPage, Size: PageSize);
        IReadOnlyList<EventDto> result = await EventsRepository.GetBaselineAsync(db, query);
        return result.Count;
    }

    [Benchmark]
    public async Task<int> V2_NoTracking_Projection_Offset()
    {
        await using var db = new AppDbContext(_options);
        var query = new EventQuery(Region, Type, From: null, To: null, Page: DeepPage, Size: PageSize);
        IReadOnlyList<EventDto> result = await EventsRepository.GetNoTrackingProjectionAsync(db, query);
        return result.Count;
    }

    [Benchmark]
    public async Task<int> V3_KeysetSeek_Prepared()
    {
        await using var db = new TunedDbContext(_tunedOptions);
        var query = new EventQuery(Region, Type, From: null, To: null, Size: PageSize,
            AfterCreated: _cursorCreated, AfterId: _cursorId);
        IReadOnlyList<EventDto> result = await EventsRepository.GetKeysetSeekAsync(db, query);
        return result.Count;
    }

    [Benchmark]
    public async Task<int> V4_RawNpgsql_DataReader()
    {
        var query = new EventQuery(Region, Type, From: null, To: null, Size: PageSize,
            AfterCreated: _cursorCreated, AfterId: _cursorId);
        IReadOnlyList<EventDto> result = await EventsRepository.GetRawNpgsqlKeysetAsync(_rawDataSource, query);
        return result.Count;
    }

    private async Task<(DateTime, long)> ResolveCursor()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        // Clamp the offset to the partition size, so a small smoke seed (where the partition has far
        // fewer than DeepOffset rows) still resolves a valid cursor instead of an empty read.
        await using var cmd = new NpgsqlCommand(
            "SELECT created_at, id FROM events WHERE region=@r AND event_type_id=@t " +
            "ORDER BY created_at DESC, id DESC " +
            "OFFSET LEAST(@o, GREATEST((SELECT count(*) FROM events WHERE region=@r AND event_type_id=@t) - 1, 0)) " +
            "LIMIT 1", conn) { CommandTimeout = 120 };
        cmd.Parameters.AddWithValue("r", Region);
        cmd.Parameters.AddWithValue("t", Type);
        cmd.Parameters.AddWithValue("o", DeepOffset);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetFieldValue<DateTime>(0), reader.GetInt64(1));
    }
}
