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

/// <summary>
/// Dữ liệu biên nhận gia hạn tủ (UC-T07) dùng cho email xác nhận thanh toán gia hạn.
/// Thời gian truyền vào ở dạng UTC.
/// </summary>
public sealed record ExtensionReceipt(
    Guid UserId,
    Guid BookingId,
    Guid PaymentId,
    string BookingCode,
    string OrderCode,
    string StationName,
    string? StationAddress,
    string? LockerCode,
    string Size,
    DateTime OldEndAtUtc,
    DateTime NewEndAtUtc,
    decimal Amount,
    DateTime PaidAtUtc);

public interface IUserAlertService
{
    /// <summary>
    /// Gửi biên nhận gia hạn thành công (thông báo trong app + email) đúng một lần cho mỗi giao dịch.
    /// </summary>
    Task SendExtensionReceiptAsync(ExtensionReceipt receipt, CancellationToken ct = default);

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
