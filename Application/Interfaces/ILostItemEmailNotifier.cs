namespace Application.Interfaces;

public sealed record LostItemEmailPayload(
    Guid ReportId,
    Guid BookingId,
    string BookingCode,
    string RecipientEmail,
    string RecipientName,
    string StationName,
    string? LockerCode,
    string Description,
    string Status,
    string? StaffResponse,
    bool LockerHoldApplied,
    DateTime OccurredAtUtc);

/// <summary>
/// Sends formal English transactional emails for lost-item reports:
/// confirmation upon creation and detailed outcome updates when resolved by operations staff.
/// </summary>
public interface ILostItemEmailNotifier
{
    Task<bool> SendReportReceivedAsync(LostItemEmailPayload payload, CancellationToken ct = default);
    Task<bool> SendReportResolvedAsync(LostItemEmailPayload payload, CancellationToken ct = default);
}
