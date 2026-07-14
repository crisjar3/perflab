using Microsoft.EntityFrameworkCore;
using Npgsql;
using PerfLab.Core.Contracts;
using PerfLab.Core.Data;

namespace PerfLab.Api.Endpoints;

public static class EventsEndpoints
{
    public static IEndpointRouteBuilder MapEventsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/events", async (
            AppDbContext db,
            IDbContextFactory<TunedDbContext> tunedFactory,
            NpgsqlDataSource rawDataSource,
            string? region,
            short? type,
            DateTime? from,
            DateTime? to,
            int? page,
            int? size,
            string? strategy,
            DateTime? afterCreated,
            long? afterId,
            CancellationToken ct) =>
        {
            var query = new EventQuery(
                Region: region,
                Type: type,
                From: ToUtc(from),
                To: ToUtc(to),
                Page: page is > 0 ? page.Value : 1,
                Size: size is > 0 and <= 500 ? size.Value : 50,
                AfterCreated: ToUtc(afterCreated),
                AfterId: afterId);

            if (strategy?.Equals("v4", StringComparison.OrdinalIgnoreCase) == true)
            {
                return (IResult)new RawNpgsqlEventsResult(rawDataSource, query);
            }

            // ?strategy= picks the implementation so the load test can A/B them over real HTTP.
            // baseline/v2 use the plain scoped context + OFFSET paging; v3 uses the pooled tuned
            // context + keyset (cursor) paging.
            IReadOnlyList<EventDto> result = strategy?.ToLowerInvariant() switch
            {
                "v2" => await EventsRepository.GetNoTrackingProjectionAsync(db, query, ct),
                "v3" => await RunV3(tunedFactory, query, ct),
                _ => await EventsRepository.GetBaselineAsync(db, query, ct),
            };

            return Results.Ok(result);
        });

        return app;
    }

    private static async Task<IReadOnlyList<EventDto>> RunV3(
        IDbContextFactory<TunedDbContext> factory, EventQuery query, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await EventsRepository.GetKeysetSeekAsync(db, query, ct);
    }

    private sealed class RawNpgsqlEventsResult(
        NpgsqlDataSource dataSource,
        EventQuery query) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            await EventsRepository.WriteRawNpgsqlKeysetJsonAsync(
                dataSource,
                query,
                httpContext.Response.BodyWriter,
                httpContext.RequestAborted);
            await httpContext.Response.BodyWriter.FlushAsync(httpContext.RequestAborted);
        }
    }

    // timestamptz params must be UTC for Npgsql. Treat naive input as UTC, convert the rest.
    private static DateTime? ToUtc(DateTime? value)
    {
        if (value is null)
            return null;

        return value.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
            : value.Value.ToUniversalTime();
    }
}
