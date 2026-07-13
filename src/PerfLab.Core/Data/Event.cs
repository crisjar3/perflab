namespace PerfLab.Core.Data;

/// <summary>
/// Row of the <c>events</c> fact table (40M rows). It carries:
///   - the six "hot" scalar columns the covering index holds,
///   - four foreign keys into dimension tables (users, event_types, campaigns, devices) — the
///     one-to-many relations,
///   - a many-to-many with <see cref="Tag"/> through <c>event_tags</c>,
///   - and several wide "cold" columns the endpoint never returns.
///
/// The baseline <c>.Include()</c>s the whole graph (and pays a cartesian blow-up on the tag
/// collection); the tuned paths project only the columns the DTO needs.
/// </summary>
public sealed class Event
{
    // --- hot scalar columns (covered by ix_events_region_type_created) ---
    public long Id { get; set; }
    public long UserId { get; set; }
    public short EventTypeId { get; set; }
    public int CampaignId { get; set; }
    public int DeviceId { get; set; }
    public decimal Amount { get; set; }
    public string Region { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    // --- one-to-many navigations (the "many" side) ---
    public User User { get; set; } = null!;
    public EventType EventTypeRef { get; set; } = null!;
    public Campaign Campaign { get; set; } = null!;
    public Device Device { get; set; } = null!;

    // --- many-to-many with Tag ---
    public List<Tag> Tags { get; } = [];

    // --- cold columns: never projected by the query, NOT in the covering index ---
    public Guid SessionId { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string Referrer { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
}
