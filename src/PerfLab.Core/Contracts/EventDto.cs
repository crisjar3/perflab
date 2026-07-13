namespace PerfLab.Core.Contracts;

/// <summary>
/// Shape returned by the <c>/events</c> endpoint. It pulls a few display columns across the
/// one-to-many relations (user name, event-type code, campaign name, device OS) and the
/// many-to-many tag names — so the projection genuinely has to touch the joins, but only for the
/// columns shown, never the full related entities.
/// </summary>
public sealed record EventDto(
    long Id,
    long UserId,
    string UserName,
    short EventTypeId,
    string EventTypeCode,
    decimal Amount,
    string Region,
    int CampaignId,
    string CampaignName,
    string DeviceOs,
    string[] Tags,
    DateTime CreatedAt);
