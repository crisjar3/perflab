# Iterations — how to add a case and read the load comparison

The comparison that matters here is the **endpoint under concurrent HTTP load** — that's what a
real client hits, every time. Timing an isolated query is synthetic; this measures the whole request
path (Kestrel-less TestServer + JSON + EF Core + Postgres) the way traffic actually exercises it.

Each optimization is a **strategy** the endpoint can serve (`/events?strategy=...`). By default the
load test runs every strategy sequentially and prints one comparison table. `--parallel N` can run
up to N strategies concurrently for exploratory runs; each still receives a dedicated API,
Postgres, network, and cloned DB volume. Keep `--parallel 1` for official comparisons because
parallel strategies contend for host CPU and I/O.

---

## Add a case — 3 edits

### 1. Add the query variant

`src/PerfLab.Core/Data/EventsRepository.cs` — same signature as the others. Example (the **v2 already
in the repo**):

```csharp
public static async Task<IReadOnlyList<EventDto>> GetNoTrackingProjectionAsync(
    AppDbContext db, EventQuery query, CancellationToken ct = default)
{
    IQueryable<Event> q = db.Events.AsNoTracking();
    // ...same filters...
    return await q
        .OrderByDescending(e => e.CreatedAt)
        .Skip((query.Page - 1) * query.Size)
        .Take(query.Size)
        .Select(e => new EventDto(e.Id, e.UserId, e.EventType, e.Amount, e.Region, e.CreatedAt))
        .ToListAsync(ct);
}
```

### 2. Wire it into the endpoint switch

`src/PerfLab.Api/Endpoints/EventsEndpoints.cs` — add a `case` to the `strategy` switch:

```csharp
IReadOnlyList<EventDto> result = strategy?.ToLowerInvariant() switch
{
    "v2" => await EventsRepository.GetNoTrackingProjectionAsync(db, query, ct),
    "v3" => await RunV3(tunedFactory, query, ct),        // pooled context + keyset seek
    "v4" => await EventsRepository.GetYourNextThingAsync(db, query, ct),   // <- your new case
    _    => await EventsRepository.GetBaselineAsync(db, query, ct),
};
```

### 3. Add the strategy name to the load test

`tests/PerfLab.LoadTests/Program.cs` — one entry in the array:

```csharp
string[] strategies = ["baseline", "v2", "v3"];
```

---

## Run it

```bash
dotnet run -c Release --project tests/PerfLab.LoadTests
```

Spins its own seeded Postgres, boots the real API, and load-tests each strategy in turn
(`rate` req/s for `duration`, both tunable at the top of `Program.cs`).

## Read the comparison

Open **`reports/comparison.html`** — one self-contained page, always the same path, updated every
run. It contains:

- **Test setup** — the exact endpoint + query params hit, the load model (open-model injection:
  `rate` req/s for `duration` = N requests per strategy), concurrency behavior, and the DB state.
- **Latest run, ranked by p95** (best first), with `ok`/`fail`/`rps`/percentiles and a `p95 vs base`
  delta column so you see the improvement at a glance.
- **p95 progress chart** — one point per run, so you literally watch the tail latency drop as you iterate.
- **History table** — p95 per strategy per run.

The rolling history lives in `reports/history.json`.

The console also prints the same table at the end of each run:

```
==================== LOAD COMPARISON ====================
strategy          ok    fail       rps      p95 ms      p99 ms
baseline         524      76      26.2     20594.7     21004.3
v2               600       0      30.0     15409.1     15679.5
=========================================================
```

Read it like this:
- `fail` → requests that fell over (HTTP 500, usually connection-pool exhaustion under load). The
  baseline starts dropping them; a good optimization drives this to `0`.
- `p95 / p99 ms` → tail latency. Lower is better. v2 shaves the tail because it allocates less and
  frees the DB connection sooner.
- `rps` → sustained throughput.

Reports on disk (**txt + html only**), one subfolder per strategy:

```
reports/<timestamp>/
    baseline/baseline-load.txt   baseline/baseline-load.html
    v2/v2-load.txt               v2/v2-load.html
```

(`nbomber-log-*.txt` in each folder is the run log, not a report.) Run from the repo root so
`reports/` lands there. To compare two sessions (e.g. before/after an index), keep both timestamped
folders and diff the `.txt` files.

---

## Database cases (index, config)

A DB change has no new C# — you change the schema and re-run the **same** strategies. Add the index
to `db/seed.sql` after the seed block:

```sql
CREATE INDEX IF NOT EXISTS ix_events_region_type_created
    ON events (region, event_type_id, created_at DESC, id DESC)
    INCLUDE (user_id, campaign_id, device_id, amount);
```

Then recreate the volume so the seed re-runs, and load-test again:

```bash
docker compose down -v
dotnet run -c Release --project tests/PerfLab.LoadTests
```

Expect the seq scan to vanish: `fail` → 0 and `p95` from tens of seconds to milliseconds.

---

## Note on the query micro-benchmark

`tests/PerfLab.Benchmarks` (BenchmarkDotNet) still measures a single query in isolation — precise for
allocations, but synthetic: no client ever runs a query without the API in front of it. Treat it as a
secondary lens; the load comparison above is the one that reflects production.

See the roadmap at the bottom of the [README](README.md).
