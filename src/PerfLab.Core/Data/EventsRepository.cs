using System.Buffers;
using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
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

    /// <summary>
    /// ITERATION 4 — raw Npgsql hot path. Same SQL shape as v3 (covering-index keyset seek first,
    /// then joins + tag aggregation only for the returned page), but without EF query/model
    /// materialization in the measured path. Npgsql owns the pool and auto-prepare cache; this method
    /// only opens a pooled connection, binds typed parameters, and reads DTOs by ordinal.
    /// </summary>
    public static async Task<IReadOnlyList<EventDto>> GetRawNpgsqlKeysetAsync(
        NpgsqlDataSource dataSource, EventQuery query, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = CreateKeysetCommand(conn, query, RawKeysetFirstPageSql, RawKeysetWithCursorSql);

        var rows = new List<EventDto>(query.Size);
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);

        while (await reader.ReadAsync(ct))
        {
            rows.Add(new EventDto(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt16(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetFieldValue<string[]>(10),
                reader.GetFieldValue<DateTime>(11)));
        }

        return rows;
    }

    /// <summary>
    /// V4 HTTP hot path: streams the same DTO-shaped JSON directly from Npgsql into the response.
    /// The query and filters stay identical, but the endpoint avoids allocating the DTO list and
    /// records, then writes directly into Kestrel's response buffer without a second serializer pass.
    /// </summary>
    public static async Task WriteRawNpgsqlKeysetJsonAsync(
        NpgsqlDataSource dataSource,
        EventQuery query,
        IBufferWriter<byte> output,
        CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = CreateKeysetCommand(conn, query, RawKeysetFirstPageSql, RawKeysetWithCursorSql);
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);

        using var writer = new Utf8JsonWriter(output, RawJsonWriterOptions);
        writer.WriteStartArray();

        while (await reader.ReadAsync(ct))
        {
            writer.WriteStartObject();
            writer.WriteNumber(Json.Id, reader.GetInt64(0));
            writer.WriteNumber(Json.UserId, reader.GetInt64(1));
            writer.WriteString(Json.UserName, reader.GetString(2));
            writer.WriteNumber(Json.EventTypeId, reader.GetInt16(3));
            writer.WriteString(Json.EventTypeCode, reader.GetString(4));
            writer.WriteNumber(Json.Amount, reader.GetDecimal(5));
            writer.WriteString(Json.Region, reader.GetString(6));
            writer.WriteNumber(Json.CampaignId, reader.GetInt32(7));
            writer.WriteString(Json.CampaignName, reader.GetString(8));
            writer.WriteString(Json.DeviceOs, reader.GetString(9));
            writer.WritePropertyName(Json.Tags);
            writer.WriteStartArray();
            foreach (var tag in reader.GetFieldValue<string[]>(10))
                writer.WriteStringValue(tag);
            writer.WriteEndArray();
            writer.WriteString(Json.CreatedAt, reader.GetFieldValue<DateTime>(11));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();
    }

    private static NpgsqlCommand CreateKeysetCommand(
        NpgsqlConnection conn,
        EventQuery query,
        string firstPageSql,
        string withCursorSql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = query is { AfterCreated: not null, AfterId: not null }
            ? withCursorSql
            : firstPageSql;

        cmd.Parameters.Add("region", NpgsqlDbType.Text).Value = query.Region ?? string.Empty;
        cmd.Parameters.Add("type", NpgsqlDbType.Smallint).Value = query.Type ?? (short)0;
        cmd.Parameters.Add("take", NpgsqlDbType.Integer).Value = query.Size;

        if (query is { AfterCreated: { } after, AfterId: { } afterId })
        {
            cmd.Parameters.Add("after_created", NpgsqlDbType.TimestampTz).Value = after;
            cmd.Parameters.Add("after_id", NpgsqlDbType.Bigint).Value = afterId;
        }

        return cmd;
    }

    private static readonly JsonWriterOptions RawJsonWriterOptions = new()
    {
        SkipValidation = true
    };

    private static class Json
    {
        public static readonly JsonEncodedText Id = JsonEncodedText.Encode("id");
        public static readonly JsonEncodedText UserId = JsonEncodedText.Encode("userId");
        public static readonly JsonEncodedText UserName = JsonEncodedText.Encode("userName");
        public static readonly JsonEncodedText EventTypeId = JsonEncodedText.Encode("eventTypeId");
        public static readonly JsonEncodedText EventTypeCode = JsonEncodedText.Encode("eventTypeCode");
        public static readonly JsonEncodedText Amount = JsonEncodedText.Encode("amount");
        public static readonly JsonEncodedText Region = JsonEncodedText.Encode("region");
        public static readonly JsonEncodedText CampaignId = JsonEncodedText.Encode("campaignId");
        public static readonly JsonEncodedText CampaignName = JsonEncodedText.Encode("campaignName");
        public static readonly JsonEncodedText DeviceOs = JsonEncodedText.Encode("deviceOs");
        public static readonly JsonEncodedText Tags = JsonEncodedText.Encode("tags");
        public static readonly JsonEncodedText CreatedAt = JsonEncodedText.Encode("createdAt");
    }

    private const string RawKeysetFirstPageSql =
        """
        WITH page AS MATERIALIZED (
            SELECT e.id, e.user_id, e.event_type_id, e.amount, e.region,
                   e.campaign_id, e.device_id, e.created_at
            FROM events e
            WHERE e.region = @region AND e.event_type_id = @type
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT @take
        )
        SELECT page.id, page.user_id, u.name AS user_name,
               page.event_type_id, et.code AS event_type_code,
               page.amount, page.region, page.campaign_id,
               c.name AS campaign_name, d.os AS device_os,
               COALESCE(
                   array_agg(t.name ORDER BY xt.tag_id) FILTER (WHERE t.name IS NOT NULL),
                   ARRAY[]::text[]) AS tags,
               page.created_at
        FROM page
        JOIN users u        ON u.id  = page.user_id
        JOIN event_types et ON et.id = page.event_type_id
        JOIN campaigns c    ON c.id  = page.campaign_id
        JOIN devices d      ON d.id  = page.device_id
        LEFT JOIN event_tags xt ON xt.event_id = page.id
        LEFT JOIN tags t         ON t.id = xt.tag_id
        GROUP BY page.id, page.user_id, u.name, page.event_type_id, et.code,
                 page.amount, page.region, page.campaign_id, c.name, d.os, page.created_at
        ORDER BY page.created_at DESC, page.id DESC
        """;

    private const string RawKeysetWithCursorSql =
        """
        WITH page AS MATERIALIZED (
            SELECT e.id, e.user_id, e.event_type_id, e.amount, e.region,
                   e.campaign_id, e.device_id, e.created_at
            FROM events e
            WHERE e.region = @region AND e.event_type_id = @type
              AND (e.created_at, e.id) < (@after_created, @after_id)
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT @take
        )
        SELECT page.id, page.user_id, u.name AS user_name,
               page.event_type_id, et.code AS event_type_code,
               page.amount, page.region, page.campaign_id,
               c.name AS campaign_name, d.os AS device_os,
               COALESCE(
                   array_agg(t.name ORDER BY xt.tag_id) FILTER (WHERE t.name IS NOT NULL),
                   ARRAY[]::text[]) AS tags,
               page.created_at
        FROM page
        JOIN users u        ON u.id  = page.user_id
        JOIN event_types et ON et.id = page.event_type_id
        JOIN campaigns c    ON c.id  = page.campaign_id
        JOIN devices d      ON d.id  = page.device_id
        LEFT JOIN event_tags xt ON xt.event_id = page.id
        LEFT JOIN tags t         ON t.id = xt.tag_id
        GROUP BY page.id, page.user_id, u.name, page.event_type_id, et.code,
                 page.amount, page.region, page.campaign_id, c.name, d.os, page.created_at
        ORDER BY page.created_at DESC, page.id DESC
        """;
}
