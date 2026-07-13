using Microsoft.EntityFrameworkCore;
using PerfLab.Core.Contracts;

namespace PerfLab.Core.Data;

/// <summary>
/// Single source of truth for the events query under optimization. The endpoint and the benchmark
/// both call these, so they measure the same code. Each step adds one optimization:
///   baseline → Include the whole graph + change tracking + OFFSET + in-memory DTO map
///   v2       → AsNoTracking + projection across the joins (only the shown columns) + OFFSET
///   v3       → pooled context + prepared statement + row-value KEYSET seek, joined in raw SQL
/// </summary>
public static class EventsRepository
{
    /// <summary>
    /// BASELINE — intentionally naive. <c>Include</c>s every relation (so EF materializes the full
    /// User/EventType/Campaign/Device entities AND the whole Tag collection — the latter LEFT-JOINs
    /// and multiplies rows, a cartesian blow-up), tracks all of it, pages with OFFSET, then maps to
    /// the DTO in memory. The "bad" line to beat.
    /// </summary>
    public static async Task<IReadOnlyList<EventDto>> GetBaselineAsync(
        AppDbContext db, EventQuery query, CancellationToken ct = default)
    {
        IQueryable<Event> q = db.Events
            .Include(e => e.User)
            .Include(e => e.EventTypeRef)
            .Include(e => e.Campaign)
            .Include(e => e.Device)
            .Include(e => e.Tags);

        if (!string.IsNullOrEmpty(query.Region))
            q = q.Where(e => e.Region == query.Region);
        if (query.Type.HasValue)
            q = q.Where(e => e.EventTypeId == query.Type.Value);
        if (query.From.HasValue)
            q = q.Where(e => e.CreatedAt >= query.From.Value);
        if (query.To.HasValue)
            q = q.Where(e => e.CreatedAt <= query.To.Value);

        List<Event> rows = await q
            .OrderByDescending(e => e.CreatedAt)
            .Skip((query.Page - 1) * query.Size)
            .Take(query.Size)
            .ToListAsync(ct);

        return rows
            .Select(e => new EventDto(
                e.Id, e.UserId, e.User.Name, e.EventTypeId, e.EventTypeRef.Code, e.Amount, e.Region,
                e.CampaignId, e.Campaign.Name, e.Device.Os,
                e.Tags.Select(t => t.Name).ToArray(), e.CreatedAt))
            .ToList();
    }

    /// <summary>
    /// ITERATION 2 — AsNoTracking + projection to the DTO inside the query. EF translates the
    /// navigations into JOINs and the tag collection into a correlated subquery, selecting ONLY the
    /// columns the DTO shows — no full entities, no change-tracking snapshots, no cartesian blow-up.
    /// Still OFFSET paging; that's killed in v3.
    /// </summary>
    public static async Task<IReadOnlyList<EventDto>> GetNoTrackingProjectionAsync(
        AppDbContext db, EventQuery query, CancellationToken ct = default)
    {
        IQueryable<Event> q = db.Events.AsNoTracking();

        if (!string.IsNullOrEmpty(query.Region))
            q = q.Where(e => e.Region == query.Region);
        if (query.Type.HasValue)
            q = q.Where(e => e.EventTypeId == query.Type.Value);
        if (query.From.HasValue)
            q = q.Where(e => e.CreatedAt >= query.From.Value);
        if (query.To.HasValue)
            q = q.Where(e => e.CreatedAt <= query.To.Value);

        return await q
            .OrderByDescending(e => e.CreatedAt)
            .Skip((query.Page - 1) * query.Size)
            .Take(query.Size)
            .Select(e => new EventDto(
                e.Id, e.UserId, e.User.Name, e.EventTypeId, e.EventTypeRef.Code, e.Amount, e.Region,
                e.CampaignId, e.Campaign.Name, e.Device.Os,
                e.Tags.Select(t => t.Name).ToArray(), e.CreatedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// ITERATION 3 — pooled <see cref="TunedDbContext"/> + prepared statement + row-value KEYSET
    /// seek, joined and tag-aggregated in raw SQL straight into DTOs.
    ///
    /// The seek predicate is the ROW-VALUE form <c>(created_at, id) &lt; (@c, @id)</c>, which Postgres
    /// pushes into the index Cond — a real SEEK, reading ~<c>Size</c> index rows instead of
    /// OFFSET-scanning past the whole page. It seeks the events by the covering index FIRST, then
    /// decorates just those ~<c>Size</c> rows with dimension joins and an <c>array_agg</c> of tags.
    /// EF/LINQ can't express a row-value comparison, so this uses <c>FromSqlInterpolated</c> against
    /// the keyless <see cref="EventDto"/> read model. Requires region + type.
    /// </summary>
    public static async Task<IReadOnlyList<EventDto>> GetKeysetSeekAsync(
        TunedDbContext db, EventQuery query, CancellationToken ct = default)
    {
        var region = query.Region ?? string.Empty;
        short type = query.Type ?? 0;
        int take = query.Size;

        // FromSqlInterpolated parameterizes every interpolated value (safe + prepared). The whole
        // statement is written out per branch because a raw SQL fragment can't be interpolated in.
        IQueryable<EventDto> q = query is { AfterCreated: { } after, AfterId: { } afterId }
            ? db.Set<EventDto>().FromSqlInterpolated(
                $"""
                 SELECT e.id, e.user_id, u.name AS user_name, e.event_type_id, et.code AS event_type_code,
                        e.amount, e.region, e.campaign_id, c.name AS campaign_name, d.os AS device_os,
                        COALESCE((SELECT array_agg(t.name)
                                  FROM event_tags xt JOIN tags t ON t.id = xt.tag_id
                                  WHERE xt.event_id = e.id), ARRAY[]::text[]) AS tags,
                        e.created_at
                 FROM events e
                 JOIN users u        ON u.id  = e.user_id
                 JOIN event_types et ON et.id = e.event_type_id
                 JOIN campaigns c    ON c.id  = e.campaign_id
                 JOIN devices d      ON d.id  = e.device_id
                 WHERE e.region = {region} AND e.event_type_id = {type}
                   AND (e.created_at, e.id) < ({after}, {afterId})
                 ORDER BY e.created_at DESC, e.id DESC
                 LIMIT {take}
                 """)
            : db.Set<EventDto>().FromSqlInterpolated(
                $"""
                 SELECT e.id, e.user_id, u.name AS user_name, e.event_type_id, et.code AS event_type_code,
                        e.amount, e.region, e.campaign_id, c.name AS campaign_name, d.os AS device_os,
                        COALESCE((SELECT array_agg(t.name)
                                  FROM event_tags xt JOIN tags t ON t.id = xt.tag_id
                                  WHERE xt.event_id = e.id), ARRAY[]::text[]) AS tags,
                        e.created_at
                 FROM events e
                 JOIN users u        ON u.id  = e.user_id
                 JOIN event_types et ON et.id = e.event_type_id
                 JOIN campaigns c    ON c.id  = e.campaign_id
                 JOIN devices d      ON d.id  = e.device_id
                 WHERE e.region = {region} AND e.event_type_id = {type}
                 ORDER BY e.created_at DESC, e.id DESC
                 LIMIT {take}
                 """);

        return await q.AsNoTracking().ToListAsync(ct);
    }
}
