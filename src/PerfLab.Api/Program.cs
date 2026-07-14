using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PerfLab.Api.Endpoints;
using PerfLab.Core.Data;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? "Host=localhost;Port=5432;Database=perflab;Username=perflab;Password=perflab";

// baseline + v2: a plain scoped context, a new one per request.
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

// v3 ONLY: a POOLED DbContext factory over a tuned connection string. Per the EF Core docs, a
// PooledDbContextFactory is the most performant pooling option (more than DI-injected contexts):
// disposed contexts are reset and returned to a pool instead of being re-created each request.
// (Npgsql already pools the physical connections; this pools the DbContext instances.)
//
// MaxAutoPrepare ON: after a statement is seen a few times, Npgsql prepares it server-side, so the
// planning cost is paid once instead of per request. The keyset here uses the ROW-VALUE predicate
// `(created_at, id) < ($1, $2)`, which stays an index SEEK even under a prepared/generic plan
// (verified with EXPLAIN: 20 rows read, Heap Fetches 0). The old OR-form was the thing that couldn't
// seek — not prepared statements. With the row-value form, auto-prepare is a pure win.
var tunedConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
{
    MinPoolSize = 10,          // keep warm connections so the pool doesn't cold-start under load
    MaxAutoPrepare = 20        // prepare (compile) hot statements on the server after a few uses
}.ConnectionString;

builder.Services.AddPooledDbContextFactory<TunedDbContext>(options => options
    .UseNpgsql(tunedConnectionString)
    .EnableThreadSafetyChecks(false)); // safe: every request gets its own context, never shared

// v4 ONLY: raw Npgsql owns its own data source, so we can tune the driver harder without changing
// v3's EF context or the shared benchmark conditions.
var rawConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
{
    MinPoolSize = 10,
    MaxAutoPrepare = 128,
    AutoPrepareMinUsages = 1,
    NoResetOnClose = true
}.ConnectionString;

builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(rawConnectionString));

var app = builder.Build();

// Warm v3's pooled factory + tuned data source at startup, so the first request doesn't race a
// cold connection (that was the transient 500 / "connection refused" on the first v3 hit).
var tunedFactory = app.Services.GetRequiredService<IDbContextFactory<TunedDbContext>>();
await using (var warmup = await tunedFactory.CreateDbContextAsync())
{
    await warmup.Database.CanConnectAsync();
}

var rawDataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await using (var warmup = await rawDataSource.OpenConnectionAsync())
await using (var cmd = new NpgsqlCommand("SELECT 1", warmup))
{
    await cmd.ExecuteNonQueryAsync();
}

app.MapGet("/", () => Results.Ok(new { service = "PerfLab.Api", status = "ok" }));
app.MapEventsEndpoints();

app.Run();
