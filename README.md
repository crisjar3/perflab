# PerfLab

How far can one API process and one PostgreSQL instance be pushed before adding Redis, a
distributed cache, replicas, or more application instances?

PerfLab is a controlled performance experiment around one read-heavy endpoint. It starts with an
intentionally expensive EF Core implementation and applies progressively lower-level
optimizations until the HTTP hot path uses page-first SQL, raw Npgsql, and direct JSON streaming.
Every strategy runs against a real PostgreSQL 16 database with the same data and resource limits.

In one local 40M-row run, a single V4 API container capped at 2 CPU / 2 GB RAM sustained 900
requests per second against a single PostgreSQL container capped at 4 CPU / 4 GB RAM, with zero
failed requests during a 20-second step. This is an observed result on one host, not a general
capacity guarantee.

## Why This Exists

The experiment answers a deliberately narrow question:

> If the only available components are one API and one database, how much performance can be
> recovered by fixing the endpoint itself?

The optimization scope includes:

- query shape and index access;
- projection and tracking behavior;
- OFFSET versus keyset pagination;
- database and DbContext pooling;
- prepared statements and typed parameters;
- row materialization and allocations;
- JSON serialization and response streaming;
- repeatable seeding, container isolation, and load-test execution.

It intentionally does not use Redis, an external cache, an in-process dimension cache, read
replicas, or horizontal API scaling. That restriction makes the cost of each local optimization
visible instead of hiding an inefficient endpoint behind another component.

## What This Is Not

PerfLab is not a production reference architecture. In a critical environment, relying on one API
process and one database node would usually be the wrong availability model, even when the
endpoint is fast.

A production system is more likely to add:

- multiple API instances behind a load balancer, to absorb load and remove the API as a single
  point of failure;
- database high availability and failover, to tolerate a database-node failure;
- read replicas, when read pressure can be separated without violating consistency requirements;
- caching, when repeated deterministic reads and an explicit staleness policy make it valid;
- queues or backpressure, when bursts should be smoothed instead of passed directly to the DB;
- metrics, traces, alerting, circuit breakers, and capacity planning, so degradation is detected
  before clients experience it.

The useful lesson is not that those components are unnecessary. It is that an optimized endpoint
gives every later scaling mechanism a better starting point.

## Latest Full Comparison

This is the committed snapshot from session `2026-07-14_01-39-50`. It used the full 40M-event
database, a deep logical page around row 100,000, a page size of 200, sequential strategy isolation,
100-second confirmed steps, and a 2% failure threshold.

[Open the complete comparison report](reports/comparison.html)

```mermaid
xychart-beta
    title "Confirmed max sustained throughput"
    x-axis [Baseline, V2, V3, V4]
    y-axis "Requests per second" 0 --> 900
    bar [20, 110, 600, 900]
```

| Strategy | Started at | Confirmed max | p95 at max | First rejected | Failure at rejection | Result |
|----------|-----------:|--------------:|-----------:|---------------:|---------------------:|--------|
| `baseline` | 5 req/s | **20 req/s** | 5,681.1 ms | 40 req/s | 24.6% | Broke at 40 |
| `v2` | 20 req/s | **110 req/s** | 3,786.8 ms | 160 req/s | 30.5% | Broke at 160 |
| `v3` | 110 req/s | **600 req/s** | 19.9 ms | 900 req/s | 6.7% | Broke at 900 |
| `v4` | 600 req/s | **>= 900 req/s** | 1,760.3 ms | Not reached | 0% at 900 | Suite ceiling passed |

The throughput progression was:

```text
baseline       20 req/s  | 1.0x
v2            110 req/s  | 5.5x baseline
v3            600 req/s  | 30.0x baseline
v4         >= 900 req/s  | >= 45.0x baseline
```

V4 reached the highest configured rate without crossing the failure threshold, so `900 req/s` is
a measured lower bound, not its exact breaking point. At the shared 600 req/s step, V3 reported a
19.9 ms p95 and V4 an 18.9 ms p95, both with zero failures. At 900 req/s their behavior separated:

| Strategy at 900 req/s | Successful RPS | p95 | Failure rate | Verdict |
|-----------------------|---------------:|----:|-------------:|---------|
| `v3` | 839.5 | 15,155.2 ms | 6.7% | Rejected |
| `v4` | 900.0 | 1,760.3 ms | 0.0% | Accepted |

The adaptive strategy handoff reduced scheduled load from 3,540 seconds to 1,840 seconds, a
**1.92x protocol speedup** before setup overhead. Total wall-clock time was 2,750.8 seconds
(45 minutes 50.8 seconds), including volume cloning and container lifecycle work.

<details>
<summary>Exact run envelope</summary>

| Setting | Value |
|---------|-------|
| Endpoint | `GET /events?strategy={strategy}&region=eu&type=3&size=200` |
| Pagination | Deep page around row 100,000; OFFSET for baseline/V2, aligned cursor for V3/V4 |
| API resources | 2 CPU / 2 GB RAM |
| PostgreSQL resources | 4 CPU / 4 GB RAM / 1 GB shared memory |
| Database | PostgreSQL 16, 40M events, covering index |
| Rate ladder | `5,10,20,40,70,110,160,220,300,400,600,900` |
| Step duration | 100 seconds confirmed, 10 seconds warmup |
| Failure threshold | 2% |
| Seed fingerprint | `12244e41dd3fd90f` (reused) |
| API image fingerprint | `a2445f42a4caa235` (reused) |

</details>

The acceptance rule for this run considers request failures only. Baseline at 20 req/s and V2 at
110 req/s are therefore classified as passing despite multi-second p95 latency. A production SLO
should add an explicit latency threshold instead of treating zero failures as sufficient.

An independent longer V4 probe at 1,000 req/s for 200 seconds produced 5,358 failures out of
200,000 requests, or 2.679%. That step failed the same 2% rule, suggesting the observed boundary is
between 900 and 1,000 req/s under these test conditions, although it was not part of this exact
sweep session.

These numbers are evidence from a specific local run. Hardware, Docker configuration, thermal
behavior, background processes, storage, seed cardinality, step duration, and query distribution
all affect the result. Re-run the suite on the target machine before drawing capacity conclusions.

## Technology

| Area | Implementation |
|------|----------------|
| Runtime | .NET 9 and ASP.NET Core Minimal API |
| ORM | EF Core 9.0.17 with Npgsql EF provider 9.0.4 |
| Driver | Npgsql 9.0.5 |
| Database | PostgreSQL 16 |
| Containers | Docker and Testcontainers.PostgreSql 4.13.0 |
| HTTP load | NBomber 6.5.0 and NBomber.Http 6.2.1 |
| Data timing | Manual `Stopwatch` loop plus `GC.GetTotalAllocatedBytes` |

The benchmark project still contains BenchmarkDotNet attributes and a package reference, but its
active executable uses a manual harness. These operations are real networked database calls that
take milliseconds or seconds; the naive deep-page case can be too slow for BenchmarkDotNet's
normal in-process iteration model. The manual runner keeps one seeded database alive, warms each
case, times each operation, and reports per-operation allocations.

## System Under Test

```text
NBomber or curl
      |
      v
ASP.NET Core /events
      |
      +-- baseline: EF tracking + Include + OFFSET
      +-- v2:       EF no-tracking projection + OFFSET
      +-- v3:       pooled EF read model + keyset SQL
      +-- v4:       raw Npgsql + page-first SQL + direct JSON streaming
      |
      v
PostgreSQL 16
```

All four strategies are selected through the same endpoint:

```http
GET /events?strategy=v4&region=eu&type=3&size=200
```

The endpoint returns the same logical `EventDto` fields:

```text
id, userId, userName, eventTypeId, eventTypeCode, amount, region,
campaignId, campaignName, deviceOs, tags, createdAt
```

`size` defaults to 50 and is capped at 500. Baseline and V2 use `page` for OFFSET pagination. V3
and V4 use the `(afterCreated, afterId)` cursor for keyset pagination. If a keyset cursor is omitted,
V3 and V4 return the first page.

The API parses `from` and `to` UTC filters, and baseline/V2 apply them. The optimized V3/V4 SQL is
currently specialized for the benchmark scenario (`region`, `type`, cursor, and size) and does not
apply date-range filters. The load runner intentionally uses only the common benchmark contract.
Do not treat V3/V4 as production-equivalent date-filter implementations until that behavior is
implemented and tested.

## Data Model

The database is a wide fact table plus dimensions and a many-to-many tag relation:

```text
events (40,000,000 rows by default)
  |-- user_id       -> users        (100,000)
  |-- event_type_id -> event_types  (10)
  |-- campaign_id   -> campaigns    (500)
  |-- device_id     -> devices      (50)
  `-- id             -> event_tags  (~2 rows/event) -> tags (40)
```

The event table includes hot response columns and deliberately wide cold columns such as
`session_id`, `ip_address`, `user_agent`, `referrer`, and `payload`. This makes full-entity
materialization expensive and gives projection/index-only access a meaningful advantage.

The shared covering index is:

```sql
CREATE INDEX ix_events_region_type_created
ON events (region, event_type_id, created_at DESC, id DESC)
INCLUDE (user_id, campaign_id, device_id, amount);
```

The seed is generated inside PostgreSQL with `generate_series`, avoiding millions of application
round trips. After seeding, the test fixtures execute `VACUUM (ANALYZE)` so the visibility map and
planner statistics are ready. They also set `max_parallel_workers_per_gather = 0` to reduce noise
for this OLTP-style paginated read.

## Optimization Ladder

| Strategy | Data access | Pagination | Main cost or optimization |
|----------|-------------|------------|---------------------------|
| `baseline` | EF Core tracked entities | OFFSET | Full graph `Include`, wide entities, tag row multiplication, in-memory DTO mapping |
| `v2` | EF Core `AsNoTracking` projection | OFFSET | Reads only DTO columns and avoids tracking snapshots, but still scans skipped rows |
| `v3` | Pooled EF Core keyless read model over `FromSql` | Keyset | Row-value seek, pooled contexts, prepared query, DTO materialization |
| `v4` | V4-only raw Npgsql data source | Keyset | Page-first SQL, typed parameters, ordinal reader, aggressive prepare, direct HTTP JSON streaming |

### Baseline

The baseline is intentionally naive. It tracks entities, loads the complete object graph, reads
cold columns the response never returns, expands the many-to-many tag join, de-duplicates that
graph in EF, skips a deep OFFSET, and only then maps entities to DTOs.

### V2

V2 keeps the same OFFSET semantics but uses `AsNoTracking` and projects directly to `EventDto`.
This isolates the gain from eliminating change-tracking snapshots, full entities, cold columns,
and graph materialization without changing pagination.

### V3

V3 uses a pooled `TunedDbContext`, a keyless DTO read model, and parameterized SQL. Its cursor
predicate is a row-value comparison:

```sql
(created_at, id) < (@after_created, @after_id)
```

That predicate matches the index order and lets PostgreSQL seek to the cursor. The logically
equivalent OR form is avoided because it did not produce the same index-seek behavior in this
experiment. V3 uses Npgsql auto-prepare without changing baseline or V2.

### V4

V4 is an endpoint optimization, not an empty response shortcut. The API returns a custom
`IResult`; its `ExecuteAsync` method writes the complete JSON array to Kestrel's `BodyWriter` and
flushes it. Returning the `IResult` only defers body generation to ASP.NET Core's normal result
execution stage.

Its hot path performs the following work:

1. Open a connection from a V4-only `NpgsqlDataSource`.
2. Execute typed Npgsql parameters with aggressive auto-prepare.
3. Materialize only the ordered event page in `WITH page AS MATERIALIZED (...)`.
4. Join users, event types, campaigns, devices, and tags only for that small page.
5. Aggregate tags in stable `tag_id` order.
6. Read columns by ordinal from `NpgsqlDataReader`.
7. Write JSON tokens directly to the response `PipeWriter`.

The V4-only connection settings are:

```text
MinPoolSize=10
MaxAutoPrepare=128
AutoPrepareMinUsages=1
NoResetOnClose=true
```

They are isolated from V3 so a V4 optimization cannot silently improve another strategy. The HTTP
path avoids building a `List<EventDto>` and avoids a second serializer pass. The data-layer harness
still exposes a list-returning V4 method so query/materialization costs can be compared without
the HTTP stack.

## Fair Test Model

The official local comparison runs strategies sequentially with `--parallel 1`. For each selected
strategy, the runner creates:

- one dedicated API container;
- one dedicated PostgreSQL container;
- one dedicated Docker network;
- one writable cloned database volume.

No active database volume or container is shared between strategies. The only shared database
artifact is an inactive seed-template volume used as the source for a physical clone.

Sequential sweeps also reuse the previous strategy's result as a search starting point, without
sharing runtime resources. The first selected strategy starts at the lowest configured rate. Each
later strategy starts at the previous strategy's confirmed `max sustained` rate. If that rate
passes, the search continues upward; if it fails, the runner walks downward through configured
rates until it finds the highest acceptable boundary.

The seed-template fingerprint includes the effective `db/seed.sql`, requested seed row count,
PostgreSQL image, and runner seed-schema version. A matching template is reused unless reseeding is
forced. If it does not exist, the runner seeds once, creates indexes, vacuums/analyzes the database,
applies the test DB configuration, and stores the resulting volume as a template.

The API image is also tagged by a fingerprint of its source and publish inputs. Unchanged images
are reused. Seed and image reuse reduce setup time but do not cache endpoint data or let one
strategy reuse another strategy's live resources.

During load tests, every strategy receives the same hard limits:

| Container | CPU cap | Memory cap | Shared memory |
|-----------|--------:|-----------:|--------------:|
| API | 2 CPUs | 2 GB | Docker default |
| PostgreSQL | 4 CPUs | 4 GB | 1 GB |

These caps are applied by `tests/PerfLab.LoadTests`. The manual `docker compose` stack does not set
hard CPU or memory limits. Also, a 2 GB API cap is not the same claim as running the entire machine
in 2 GB: Docker, the load generator, PostgreSQL, and the host OS still require resources.

`--parallel N` controls how many complete strategy environments run concurrently. It does not
control requests per second or the API's internal worker count. Parallel runs keep containers,
networks, and cloned DB volumes separate, but they still share the physical host's CPU, storage,
and Docker daemon. Use parallelism only to shorten exploratory runs; use `--parallel 1` for fair
latency and maximum-sustained-throughput comparisons. Because concurrent strategies do not have a
completed predecessor result to inherit, every strategy in parallel mode starts at the lowest
configured rate.

## Prerequisites

- .NET SDK 9;
- Docker Desktop or another reachable Docker Engine;
- enough free disk for PostgreSQL, the seed template, and active clones.

The full seed contains 40M events and roughly two tag relations per event. Local disk use can reach
tens of gigabytes. A previous full run occupied about 22 GB for the database volume; this varies by
PostgreSQL version and storage state. Each concurrently active strategy also needs a temporary
clone, so check free disk before using `--parallel` with the full seed.

## Build

From the repository root:

```powershell
dotnet restore
dotnet build PerfLab.sln -c Release
```

## Run The API Manually

Start PostgreSQL and the API:

```powershell
docker compose up -d --build
docker compose ps
```

On the first run, PostgreSQL creates the complete 40M-row seed. The API waits until the
`perflab_seed_state` completion marker exists, so `postgres` can remain in `starting` state for
several minutes. Follow progress with:

```powershell
docker compose logs -f postgres
```

After both services are healthy, call V4:

```powershell
curl.exe -sS -o v4-response.json `
  -w "status=%{http_code} total=%{time_total}s bytes=%{size_download}`n" `
  "http://localhost:8080/events?strategy=v4&region=eu&type=3&size=200"
```

Call a keyset page by passing the last row from the previous response:

```powershell
curl.exe -sS `
  "http://localhost:8080/events?strategy=v4&region=eu&type=3&size=200&afterCreated=2026-01-01T00:00:00Z&afterId=123"
```

Use the first response's real `createdAt` and `id` values instead of the example cursor.

Stop the services but keep the seeded volume:

```powershell
docker compose down
```

Delete the PerfLab Compose volume and force a full seed on the next start:

```powershell
docker compose down -v
```

`docker compose down -v` is destructive for the local PerfLab database. It is useful when the
schema changed or PostgreSQL reports errors such as `relation "users" does not exist`, which
usually means an old or incomplete volume was reused. The current Compose file versions the volume
as `pgdata_v2` and gates API startup on the seed marker to prevent that state.

## Data-Layer Benchmark

Run all four query implementations:

```powershell
dotnet run -c Release --project tests/PerfLab.Benchmarks
```

The harness performs two warmup calls and 15 measured iterations per selected case. It reports
mean latency, median latency, allocated KB per operation, returned rows, and ratios relative to the
first selected case.

The default run creates its own ephemeral PostgreSQL container and seeds 40M events. For a fast
correctness run comparing only V3 and V4:

```powershell
$env:PERFLAB_SEED_ROWS = "300000"
$env:PERFLAB_DEEP_OFFSET = "200"
$env:PERFLAB_ITERS = "5"
$env:PERFLAB_BENCH_CASES = "v3,v4"

dotnet run -c Release --project tests/PerfLab.Benchmarks

Remove-Item Env:PERFLAB_SEED_ROWS, Env:PERFLAB_DEEP_OFFSET, Env:PERFLAB_ITERS, Env:PERFLAB_BENCH_CASES
```

Equivalent Bash invocation:

```bash
PERFLAB_SEED_ROWS=300000 \
PERFLAB_DEEP_OFFSET=200 \
PERFLAB_ITERS=5 \
PERFLAB_BENCH_CASES=v3,v4 \
dotnet run -c Release --project tests/PerfLab.Benchmarks
```

`PERFLAB_SEED_ROWS` changes only the C# test fixtures by rewriting the effective seed SQL. It does
not shrink the seed used by the manual `docker compose` stack.

## HTTP Load Tests

Display the built-in CLI help:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- --help
```

With no flags, the runner executes:

- strategies: `baseline,v2,v3,v4`;
- mode: `full`;
- rates: `5,10,20,40,70,110,160,220,300,400,600,900`;
- duration: 100 seconds per rate;
- warmup: 5 req/s for 10 seconds per strategy;
- fail threshold: 2%;
- strategy parallelism: 1;
- seed: 40M events, with template reuse enabled.

The first strategy begins at the lowest rate and searches upward. Every later sequential strategy
begins at the previous strategy's confirmed maximum. A pass continues upward; a failure searches
downward. Once the pass/fail boundary is established, unnecessary rates are skipped and the runner
continues with the next isolated strategy.

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests
```

If every strategy passes every rate, the default measured load is approximately 4,840 seconds, or
80 minutes 40 seconds, before image build, seed creation, volume cloning, and container startup.
In practice it can finish earlier because each strategy stops at its first failed rate. Use explicit
flags for iteration work.

### Load Model

NBomber uses an open workload with `Inject(rate, 1 second, duration)`. The runner attempts to
start the configured number of requests every second even when previous requests are still in
flight. For example, `--test 1000:200` offers 200,000 requests over 200 seconds. This exposes queue
buildup and connection-pool saturation instead of reducing arrival rate when latency rises.

### Sweep Modes

`full` executes every measured rate for the confirmed duration, so every row is official. The first
strategy searches upward from the lowest rate. Later sequential strategies start from the previous
confirmed maximum: they search upward after a pass or downward after a failure. The resulting
passing rate is reported as max sustained and the nearest tested failing rate as the breaking rate.

`fast-confirmed` uses two phases:

1. Warm the endpoint.
2. Probe configured rates for the shorter discovery duration.
3. Stop discovery at the first rate above the failure threshold.
4. Re-run the candidate passing and breaking rates for the longer confirmation duration.
5. Correct the boundary when confirmation changes the discovery result.

Only `confirmed` steps determine the official max sustained result. Discovery is a search
optimization, not final evidence.

### CLI Flags

| Flag | Purpose |
|------|---------|
| `--strategies`, `--versions`, `-s` | Comma-separated subset of `baseline,v2,v3,v4` |
| `--parallel`, `-p` | Maximum complete strategy environments active at once |
| `--rates`, `--rate`, `-r` | Comma-separated offered request rates |
| `--duration`, `--confirm-seconds`, `-d` | Seconds for each full or confirmed rate |
| `--discovery-seconds` | Seconds for each probe in `fast-confirmed` mode |
| `--test RATE:SECONDS` | One exact rate/duration in full mode |
| `--mode`, `--sweep-mode` | Select `full` or `fast-confirmed` |
| `--full`, `--fast` | Mode shortcuts |
| `--all` | Restore all strategies, default rates, and full mode |
| `--warmup-seconds` | Warmup duration; set to 0 to skip |
| `--warmup-rate` | Offered warmup rate |
| `--no-warmup` | Disable warmup |
| `--seed-rows N|full` | Test-fixture event count |
| `--deep-offset` | Logical deep-page row used to align OFFSET and cursor tests |
| `--size` | Response page size from 1 to 500 |
| `--region`, `--type` | Benchmark partition filters |
| `--fail-threshold` | Allowed failure percentage from 0 to 100 |
| `--reuse-seed` | Reuse a matching seed template |
| `--no-reuse-seed` | Rebuild the seed template for this run |
| `--force-reseed` | Remove and recreate a matching template |
| `--postgres-image` | PostgreSQL image used by the test fixture and seed fingerprint |

CLI values override equivalent `PERFLAB_*` environment variables.

### Common Load Commands

Run V4 at exactly 1,000 req/s for 200 seconds, sequentially:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies v4 --parallel 1 --test 1000:200
```

Run V3 and V4 sequentially at 900 req/s for 20 seconds:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies v3,v4 --parallel 1 --test 900:20
```

Run V3 and V4 concurrently for an exploratory 600 req/s, 150-second test:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies v3,v4 --parallel 2 --test 600:150
```

Run a short smoke test with a smaller seed:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies v3,v4 `
  --parallel 1 `
  --seed-rows 50000 `
  --deep-offset 200 `
  --rates 20,70,160 `
  --fast `
  --discovery-seconds 3 `
  --duration 8 `
  --no-warmup
```

Run the official fast-confirmed sweep over all strategies:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies baseline,v2,v3,v4 `
  --parallel 1 `
  --fast `
  --rates 5,10,20,40,70,110,160,220,300,400,600,900
```

Environment-only example:

```powershell
$env:PERFLAB_STRATEGIES = "v3,v4"
$env:PERFLAB_PARALLEL = "1"
$env:PERFLAB_RATES = "300,600,900"
$env:PERFLAB_SWEEP_MODE = "fast-confirmed"
$env:PERFLAB_DISCOVERY_STEP_SEC = "10"
$env:PERFLAB_CONFIRM_STEP_SEC = "100"
$env:PERFLAB_WARMUP_SEC = "10"
$env:PERFLAB_FAIL_THRESHOLD_PCT = "2"
$env:PERFLAB_REUSE_SEED = "true"

dotnet run -c Release --project tests/PerfLab.LoadTests
```

## Pass And Failure Rules

For each step, the runner calculates:

```text
failure percentage = failed / (successful + failed) * 100
pass               = failure percentage <= configured threshold
```

The default threshold is 2%. A step with 5,358 failed requests out of 200,000 has:

```text
5,358 / 200,000 * 100 = 2.679%
```

It therefore fails. In NBomber's failure table, `RPS = 26.79` means approximately 26.79 failed
requests per second, not 26.79 total requests per second.

A high achieved request count does not make a step pass when failures exceed the threshold. Also,
large response latency near a fixed timeout often indicates queue or connection-pool saturation.
Inspect the API logs and the runner's captured `why it broke` field before attributing the failure
to a specific cause.

The threshold is configurable for experiments:

```powershell
dotnet run -c Release --project tests/PerfLab.LoadTests -- `
  --strategies v4 --test 1000:200 --fail-threshold 3
```

Changing the threshold changes the acceptance rule. It does not improve the endpoint, and results
with different thresholds are not directly comparable.

## Reports

Every load run replaces the consolidated report at:

```text
reports/comparison.html
```

Open that file to compare all selected strategies. It records:

- test mode, rates, durations, warmup, threshold, and parallelism;
- API/PostgreSQL resource limits and pagination alignment;
- seed and API-image fingerprints and whether they were reused;
- wall-clock time and planned load time;
- confirmed max sustained and breaking rates;
- offered versus achieved throughput;
- p95, failure percentage, successful requests, and failed requests for every step;
- the unique cloned DB volume assigned to each strategy.

NBomber writes one text report folder per step:

```text
reports/
  comparison.html
  <session>/
    v4/
      warmup/
      discovery_r300_10s/
      confirmed_r300_100s/
        nbomber_report_*.txt
        nbomber-log-*.txt
```

The current runner generates NBomber text reports and the custom consolidated HTML. It does not
generate a rolling `history.json` or per-step NBomber HTML files.

## Reading Results Responsibly

Throughput is only one signal. Compare at least:

- offered RPS versus achieved successful RPS;
- failure percentage and status codes;
- p50/p95/p99 latency and whether they increase across the step;
- response size and payload equality;
- API logs, database logs, pool timeouts, CPU, memory, and disk I/O;
- allocations in the data-layer harness;
- repeatability across multiple runs.

A short successful step proves only that the system survived that interval. It does not prove
steady-state capacity, tail-latency stability, recovery behavior, or production availability.

## Known Limitations

- The seed is synthetic and deterministic, not a production data distribution.
- The measured workload is read-only; there is no concurrent write pressure, WAL contention, or
  vacuum debt from ongoing updates.
- The suite exercises one endpoint and one dominant filter shape.
- V3/V4 currently omit the parsed date-range filters, as documented above.
- Tests run on one Docker host and do not include WAN latency, TLS termination, service-mesh cost,
  multi-region traffic, or cloud storage variability.
- There is no database failover, API instance failure, network fault injection, or recovery test.
- Parallel strategy mode shares host CPU and I/O, so it is a scheduling optimization rather than an
  official fairness mode.
- Seed and image caches reduce setup time but do not remove the disk cost of cloned DB volumes.
- Container limits are maxima, not reservations; host pressure can still affect a run.
- NBomber licensing must be reviewed before organizational or commercial use.

## Project Layout

```text
src/
  PerfLab.Core/
    Contracts/              EventQuery and EventDto
    Data/                   DbContexts and all four repository strategies
  PerfLab.Api/
    Endpoints/              /events dispatch and V4 streaming IResult
    Dockerfile
tests/
  PerfLab.Benchmarks/       Real-Postgres data timing and allocation harness
  PerfLab.LoadTests/        Docker-isolated NBomber runner and comparison report
db/
  seed.sql                  Schema, 40M seed, relations, index, completion marker
reports/
  comparison.html           Latest consolidated load comparison
docker-compose.yml          Manual PostgreSQL + API environment
ITERATIONS.md               Workflow for adding and validating strategies
```

The repository methods remain the source of truth for query behavior. Both the data-layer harness
and HTTP API invoke those implementations, while the load runner measures the real containerized
HTTP path.

## Extending The Experiment

See [ITERATIONS.md](ITERATIONS.md) for the strategy workflow. A new optimization should preserve the
request contract and logical response, receive its own explicit strategy name, run against an
isolated cloned database, and be validated for correctness before throughput is compared.

Do not claim an optimization from one best run. Keep the environment, dataset fingerprint, offered
load, duration, resource limits, threshold, and response payload constant, then repeat enough runs
to separate the change from host noise.

> NBomber is free only for personal use according to its
> [official license documentation](https://nbomber.com/docs/getting-started/license/). Organizational
> use requires the appropriate license. Alternatively, replace the load generator while preserving
> the same workload and isolation rules.
