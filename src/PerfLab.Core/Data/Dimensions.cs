namespace PerfLab.Core.Data;

// Dimension tables — the "one" side of the one-to-many relations to events, plus the tag
// dimension behind the many-to-many. Kept small; the fact table (events) is the big one.

/// <summary>A user. One user has many <see cref="Event"/>s.</summary>
public sealed class User
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTime SignupDate { get; set; }

    public List<Event> Events { get; } = [];
}

/// <summary>Lookup for the kind of event. One type has many <see cref="Event"/>s.</summary>
public sealed class EventType
{
    public short Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public List<Event> Events { get; } = [];
}

/// <summary>A marketing campaign an event is attributed to. One campaign has many events.</summary>
public sealed class Campaign
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Channel { get; set; } = string.Empty;
    public decimal Budget { get; set; }

    public List<Event> Events { get; } = [];
}

/// <summary>A device profile. One device profile is shared by many events.</summary>
public sealed class Device
{
    public int Id { get; set; }
    public string Os { get; set; } = string.Empty;
    public string Browser { get; set; } = string.Empty;
    public string FormFactor { get; set; } = string.Empty;

    public List<Event> Events { get; } = [];
}

/// <summary>A tag. Many-to-many with <see cref="Event"/> through the <c>event_tags</c> join.</summary>
public sealed class Tag
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    public List<Event> Events { get; } = [];
}
