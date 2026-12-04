namespace Application.Interfaces;

public enum UserAlertCategory
{
    Security,
    BookingConfirm,
    CheckInReminder,
    ExpiryWarning,
    OverduePenalty,
    RefundUpdate,
    Promotional
}

public interface IUserAlertService
{
    Task NotifyUserAsync(
        Guid userId,
        UserAlertCategory category,
        string notificationType,
        string titleVi,
        string bodyVi,
        string titleEn,
        string bodyEn,
        Guid? bookingId = null,
        string? deepLink = null,
        CancellationToken ct = default);
}
