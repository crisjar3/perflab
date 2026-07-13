namespace PerfLab.Core.Contracts;

/// <summary>
/// Filter + paging parameters for the events query. Dates are expected in UTC
/// (Npgsql maps <c>timestamptz</c> to <see cref="DateTimeKind.Utc"/>).
/// </summary>
public sealed record EventQuery(
    string? Region,
    short? Type,
    DateTime? From,
    DateTime? To,
    int Page = 1,
    int Size = 50,
    // Keyset cursor (v3): the last row seen, as (created_at, id). When set, the query seeks
    // straight past it instead of OFFSET-scanning to the page.
    DateTime? AfterCreated = null,
    long? AfterId = null);
