using System.Diagnostics;
using PerfLab.Benchmarks;

// A manual Stopwatch harness instead of BenchmarkDotNet. These are real-I/O queries measured in
// milliseconds against a 40M-row Postgres; the baseline's deep-OFFSET + full-graph Include is so
// slow that BenchmarkDotNet's in-process toolchain aborts it ("takes too long to run"). BDN targets
// nanosecond micro-benchmarks — for slow DB calls a plain timed loop over a shared seed is the right
// tool. Allocations come from GC.GetTotalAllocatedBytes so the AsNoTracking win is still visible.

const int warmup = 2;
var iters = int.TryParse(Environment.GetEnvironmentVariable("PERFLAB_ITERS"), out var it) ? it : 15;

var bench = new EventsQueryBenchmarks { PageSize = 200 };
Console.WriteLine("Seeding Postgres once (the slow part at 40M rows)...");
var seedSw = Stopwatch.StartNew();
bench.Setup();
seedSw.Stop();
Console.WriteLine($"Seed complete in {seedSw.Elapsed.TotalSeconds:F0}s. Measuring ({warmup} warmup + {iters} iters each)...\n");

var cases = new (string Name, Func<Task<int>> Run)[]
{
    ("baseline", bench.Baseline_FullEntity_Offset),
    ("v2", bench.V2_NoTracking_Projection_Offset),
    ("v3", bench.V3_KeysetSeek_Prepared),
    ("v4", bench.V4_RawNpgsql_DataReader),
};

var requestedCases = Environment.GetEnvironmentVariable("PERFLAB_BENCH_CASES");
if (!string.IsNullOrWhiteSpace(requestedCases))
{
    var requested = requestedCases
        .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    cases = cases.Where(c => requested.Contains(c.Name)).ToArray();
}

var results = new List<(string Name, double MeanMs, double MedianMs, double AllocKb, int Rows)>();

foreach (var (name, run) in cases)
{
    for (var i = 0; i < warmup; i++) await run();

    var times = new List<double>(iters);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
    var rows = 0;

    for (var i = 0; i < iters; i++)
    {
        var sw = Stopwatch.StartNew();
        rows = await run();
        sw.Stop();
        times.Add(sw.Elapsed.TotalMilliseconds);
    }

    var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
    times.Sort();
    var mean = times.Average();
    var median = times[times.Count / 2];
    var allocKb = (allocAfter - allocBefore) / 1024.0 / iters;
    results.Add((name, mean, median, allocKb, rows));
    Console.WriteLine($"  {name,-9} mean {mean,8:F1} ms · median {median,8:F1} ms · alloc {allocKb,8:F0} KB/op · rows {rows}");
}

bench.Cleanup();

var baseMean = results[0].MeanMs;
var baseAlloc = results[0].AllocKb;
Console.WriteLine("\n==================== DATA-LAYER COMPARISON (40M rows, deep page, size 200) ====================");
Console.WriteLine($"{"strategy",-10}{"mean ms",12}{"median ms",12}{"alloc KB/op",14}{"vs base",10}{"alloc vs base",16}");
foreach (var r in results)
    Console.WriteLine(
        $"{r.Name,-10}{r.MeanMs,12:F1}{r.MedianMs,12:F1}{r.AllocKb,14:F0}" +
        $"{baseMean / r.MeanMs,9:F1}x{r.AllocKb / baseAlloc,15:F2}x");
Console.WriteLine("=============================================================================================");
