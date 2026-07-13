# PerfLab

A C# playground for iterating a single endpoint until it's optimized "to the millimeter" —
**without** reaching for a cache DB (the classic move) yet. First we exhaust the hard path:
query, indexes, projection, paging, materialization, pooling, streaming. Every improvement is
measured against a **real Postgres** (Testcontainers, no mocks).

## Stack

- .NET 9, ASP.NET Core Minimal API
- PostgreSQL 16
- EF Core 9 (Npgsql provider)
- Testcontainers (real ephemeral DB in tests/benchmarks)
- BenchmarkDotNet (data-access micro-benchmark)
- NBomber (HTTP load test)

## Layout

```
src/
  PerfLab.Core/    Event + dimensions, DbContexts, EventsRepository, Contracts  <- code under optimization
  PerfLab.Api/     Minimal API, GET /events, Dockerfile
tests/
  PerfLab.Benchmarks/  BenchmarkDotNet + Testcontainers (data layer)
  PerfLab.LoadTests/   NBomber + WebApplicationFactory + Testcontainers (HTTP)
db/
  seed.sql         schema + 40M-row seed (generate_series, in-DB)
docker-compose.yml Postgres + API for local runs
```

### Schema (star-ish, 5 relations)

```
events (FACT, 40M rows)
  ├─ user_id       → users        (1:N)
  ├─ event_type_id → event_types  (1:N)
  ├─ campaign_id   → campaigns    (1:N)
  ├─ device_id     → devices      (1:N)
  └─ tags          ↔ tags via event_tags  (N:M, ~2 tags/event ≈ 80M join rows)
```

The `/events` DTO pulls a few display columns across those joins (user name, event-type code,
campaign name, device OS, tag names). The baseline `Include`s the whole graph; the tuned paths
project only those columns.

`PerfLab.Core.EventsRepository` is the **single source of truth** for the query. The HTTP endpoint
and the benchmark both call it, so they measure the same code.

## Baseline (intentionally naive)

The starting point is the worst thing most people ship, on purpose — so each iteration shows a
measurable gain:

- change-tracking ON (no `AsNoTracking`)
- **`Include` the whole object graph** — eager-loads the full User/EventType/Campaign/Device entities
  AND the entire tag collection. The tag `Include` LEFT-JOINs the N:M, so rows **multiply** (a
  cartesian blow-up) before EF de-duplicates them in memory
- **full-entity materialization** — loads every column, including the wide "cold" ones the endpoint
  never returns, so the fact-table read can't be answered index-only and falls to **heap fetches**
- `OFFSET`/`LIMIT` paging → a deep page scans past ~100k index rows to return one page
- DTO mapping done in memory after the round-trip

The `events` table is deliberately **wide** (cold columns like `session_id`, `user_agent`, `payload`
the covering index doesn't hold) and **connected** (5 relations). Both matter: a full-entity load +
graph `Include` defeats the covering index and explodes materialization, while a hot-column
projection over the joins stays lean. That gap is what makes the `AsNoTracking` + projection win
*measurable* instead of a rounding error.

## Prerequisites

- .NET SDK 9
- **Docker Desktop running** (Testcontainers and docker-compose both need the daemon)

## Run it

### 1. Build

```bash
dotnet build PerfLab.sln -c Release
```

### 2. Endpoint + DB via docker-compose

```bash
docker compose up -d --build
# first start seeds 40M events + relations + N:M join (several minutes) before the API is healthy
curl "http://localhost:8080/events?region=eu&type=3&size=50"
```

Query params: `region`, `type`, `from`, `to` (UTC ISO-8601), `page`, `size` (max 500).

Tear down (keep data): `docker compose down` · wipe the seed too: `docker compose down -v`

### 3. Data-layer benchmark (BenchmarkDotNet + real Postgres)

```bash
dotnet run -c Release --project tests/PerfLab.Benchmarks
```

Spins its own ephemeral Postgres, seeds once, reports mean / p95 / allocations.

> **The 40M seed takes tens of minutes.** For a fast correctness/smoke run, shrink it:
> `PERFLAB_SEED_ROWS=300000 dotnet run -c Release --project tests/PerfLab.Benchmarks`
> (same env var works for the load test). The relative ladder only shows at full scale.

### 4. HTTP load test (NBomber + real Postgres)

```bash
dotnet run -c Release --project tests/PerfLab.LoadTests
```

Seeds **one** resource-capped Postgres (40M rows — the slow part), then sweeps each strategy on its
own fresh, capped API container, ramping the offered req/s until it breaks. Reports max sustained
throughput, p95, and *why* each strategy broke (read from the API logs).

## Measured numbers (data-layer, deep page = row ~100k, size 200)

Measured against the real seeded **40M-row** Postgres (star schema, 5 relations). Same query, three
implementations, 15 iterations each:

| Strategy   | Mean     | Median  | Alloc / op | vs baseline    | alloc vs baseline |
|------------|---------:|--------:|-----------:|---------------:|------------------:|
| `baseline` | 249.0 ms | 251.6 ms | 2735 KB   | 1.0×           | 1.00×             |
| `v2`       |  22.1 ms |  20.8 ms |  578 KB   | **11.3× faster** | **0.21× (4.7× less)** |
| `v3`       |   6.5 ms |   4.3 ms |  190 KB   | **38× faster**   | **0.07× (14× less)** |

- **baseline → v2** is *only* `AsNoTracking` + projection (same OFFSET paging): no full-entity loads,
  no change-tracking snapshots, no cartesian tag `Include` — so it drops from **2.7 MB/op to 578 KB**
  and runs 11× faster, on the same SQL shape.
- **v2 → v3** swaps OFFSET for a **row-value keyset seek** on a pooled + prepared context: a deep page
  stops scanning past 100k index rows and reads only the 200 it returns → another ~3.4×, down to
  190 KB/op.

Run it yourself: `dotnet run -c Release --project tests/PerfLab.Benchmarks` (the 40M seed takes tens
of minutes — see the `PERFLAB_SEED_ROWS` smoke tip above). The HTTP load sweep
(`tests/PerfLab.LoadTests`) shows the same ladder as *max sustained req/s* under concurrency.

## Adding an optimization case

See **[ITERATIONS.md](ITERATIONS.md)** — how to add a case, what to run, and how the comparison
shows up (BenchmarkDotNet `Ratio` table + exported reports; NBomber run folders).

## Optimization roadmap

Each step is a method in `EventsRepository` + a `[Benchmark]`, compared against the baseline:

1. ✅ `AsNoTracking` + projection straight to DTO — **implemented** (`GetNoTrackingProjectionAsync`).
   With the wide table + covering index this is index-only vs the baseline's heap-fetching
   full-entity load.
2. ✅ Covering index `(region, event_type_id, created_at DESC, id DESC) INCLUDE (user_id, campaign_id,
   device_id, amount)` — in `db/seed.sql`. Used by every strategy; the tuned ones stay index-only,
   the baseline defeats it by loading cold columns + the full graph.
3. ✅ **Keyset (seek) paging** — `GetKeysetSeekAsync`, pooled context + prepared statement. Uses the
   **row-value** predicate `(created_at, id) < (@c, @id)` so Postgres seeks (reads ~`Size` rows)
   instead of OFFSET-scanning past 100k. The naive OR-form `(created_at < @c OR (…))` does **not**
   seek — that was the bug that made the first keyset attempt slower than the baseline.
4. Dapper, then raw Npgsql (`DataReader`, streaming) as the ceiling comparison.
5. **Only at the end**: cache — to see what it really adds on top of an already-tuned endpoint.

> Why keyset uses raw `FromSql`: EF/LINQ can't express a row-value tuple comparison, and the OR-form
> it *can* express is not sargable. So v3 runs `FromSqlInterpolated` against a keyless `EventDto`
> read model — still projecting only the covered columns, so it stays index-only with no tracking.

## Reports

The **load test is the primary comparison** — it validates the endpoint the way clients hit it. It
runs every strategy sequentially and produces:

- **`reports/comparison.html`** ← open this. A single self-contained page: latest-run table + a p95
  progress chart that grows one point per run, so you watch iterations improve over time.
- Per-run NBomber reports (**txt + html only**), one subfolder per strategy:

```
reports/
    comparison.html              <- the consolidated one, always the same path
    history.json                 <- rolling run history behind the chart
    <timestamp>/
        baseline/baseline-load.txt   baseline/baseline-load.html
        v2/v2-load.txt               v2/v2-load.html
```

Run from the repo root so `reports/` lands there. See **[ITERATIONS.md](ITERATIONS.md)** for the full
workflow and how to read it.

> NBomber is **free for personal use only**. For organization/commercial use you need a license, or
> swap it for an OSS load tool (k6, bombardier).

The query micro-benchmark (`tests/PerfLab.Benchmarks`, BenchmarkDotNet) is a secondary, synthetic
lens; its reports land in `BenchmarkDotNet.Artifacts/results/`.
