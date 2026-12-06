using System.Net;
using System.Text.Json;
using Application.DTOs.Auth;
using Application.Interfaces;
using Domain.Entities;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Infrastructure.Services;

/// <summary>
/// Dịch vụ gửi thông báo đa kênh (In-App WebPush, Email SMTP)
/// dựa trên cấu hình kênh nhận thông báo (UC-T22) của từng người dùng.
/// </summary>
public class UserAlertService : IUserAlertService
{
    private readonly ISmartLockerDbContext _db;
    private readonly SmtpSettings _smtp;
    private readonly ILogger<UserAlertService> _logger;
    private readonly ILockerNotificationService? _notifications;

    public UserAlertService(
        ISmartLockerDbContext db,
        IOptionsSnapshot<SmtpSettings> smtp,
        ILogger<UserAlertService> logger,
        ILockerNotificationService? notifications = null)
    {
        _db = db;
        _smtp = smtp.Value;
        _logger = logger;
        _notifications = notifications;
    }

    public async Task NotifyUserAsync(
        Guid userId,
        UserAlertCategory category,
        string notificationType,
        string titleVi,
        string bodyVi,
        string titleEn,
        string bodyEn,
        Guid? bookingId = null,
        string? deepLink = null,
        CancellationToken ct = default)
    {
        try
        {
            var user = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct);
            if (user == null) return;

            var prefs = await LoadPreferencesAsync(userId, ct);
            if (!IsCategoryEnabled(prefs, category)) return;

            var isEn = string.Equals(prefs.PreferredLanguage, "en", StringComparison.OrdinalIgnoreCase);
            var localizedTitle = isEn ? titleEn : titleVi;
            var localizedBody = isEn ? bodyEn : bodyVi;
            var dbType = ToDbNotificationType(notificationType);
            var now = DateTime.UtcNow;

            // 1. In-App Notification (luôn lưu cho Security/Overdue hoặc khi EnableWebPush = true)
            if (category == UserAlertCategory.Security || category == UserAlertCategory.OverduePenalty || prefs.EnableWebPush)
            {
                _db.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    BookingId = bookingId,
                    Channel = "PUSH",
                    Status = "SENT",
                    NotificationType = dbType,
                    Title = titleVi,
                    Body = bodyVi,
                    DeepLink = deepLink,
                    SentAt = now,
                    CreatedAt = now
                });
            }

            // 2. Email Notification (khi EnableEmail = true — luôn gửi bằng tiếng Anh, bỏ qua email ảo @guest.invalid)
            var isDeliverableEmail = !string.IsNullOrWhiteSpace(user.Email)
                && !user.Email.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase);

            if (prefs.EnableEmail && isDeliverableEmail)
            {
                var (emailSent, emailErr) = await TrySendEmailAsync(
                    user.Email!, user.FullName, titleEn, bodyEn, deepLink, notificationType, category, isEn: true, ct);
                _db.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    BookingId = bookingId,
                    Channel = "EMAIL",
                    Status = emailSent ? "SENT" : "FAILED",
                    NotificationType = dbType,
                    Title = titleEn.Length > 200 ? titleEn[..200] : titleEn,
                    Body = bodyEn,
                    DeepLink = deepLink,
                    SentAt = emailSent ? now : null,
                    FailedReason = emailErr,
                    CreatedAt = now
                });
            }

            await _db.SaveChangesAsync(ct);

            if (_notifications != null && (category == UserAlertCategory.Security || category == UserAlertCategory.OverduePenalty || prefs.EnableWebPush))
            {
                try { await _notifications.NotifyUserNotificationsChangedAsync(userId, ct); }
                catch { /* SignalR push is best-effort; polling recovers */ }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi gửi thông báo cho user {UserId} ({Type})", userId, notificationType);
        }
    }

    private static string ToDbNotificationType(string notificationType) => notificationType switch
    {
        "BOOKING_HOLD_15M" or "BOOKING_CONFIRMED" or "CHECKIN_REMINDER" or "STORED_CONFIRM" or "EXPIRY_WARNING"
            or "BOOKING_EXTENDED" or "BOOKING_CANCELLED" or "BOOKING_EXPIRED"
            or "OVERDUE_START" or "OVERDUE_6H" or "OVERDUE_24H" or "OVERDUE_48H"
            or "OVERDUE_72H_WARNING" or "ABANDON_NOTICE" or "COMPLETED"
            or "INCIDENT_ALERT" or "GENERIC" => notificationType,
        "CHECK_IN_STORED" => "STORED_CONFIRM",
        "OVERDUE_ALERT" => "OVERDUE_START",
        "BOOKING_COMPLETED" => "COMPLETED",
        "SECURITY_PASSWORD_CHANGED" or "SECURITY_PASSWORD_RESET" => "INCIDENT_ALERT",
        _ => "GENERIC"
    };

    private async Task<NotificationPreferenceDto> LoadPreferencesAsync(Guid userId, CancellationToken ct)
    {
        var latestPrefLog = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.Action == "USER_NOTIFICATION_PREFS")
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (latestPrefLog != null && !string.IsNullOrWhiteSpace(latestPrefLog.Details))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<NotificationPreferenceDto>(latestPrefLog.Details);
                if (saved != null) return saved;
            }
            catch
            {
                // Fallback to default preferences
            }
        }

        return new NotificationPreferenceDto
        {
            EnableEmail = true,
            EnableSms = false,
            EnableWebPush = true,
            BookingConfirmAlert = true,
            CheckInReminderAlert = true,
            ExpiryWarningAlert = true,
            OverduePenaltyAlert = true,
            PromotionalAlert = false,
            PreferredLanguage = "vi"
        };
    }

    private static bool IsCategoryEnabled(NotificationPreferenceDto prefs, UserAlertCategory category) => category switch
    {
        UserAlertCategory.Security => true,
        UserAlertCategory.OverduePenalty => true,
        UserAlertCategory.BookingConfirm => prefs.BookingConfirmAlert,
        UserAlertCategory.CheckInReminder => prefs.CheckInReminderAlert,
        UserAlertCategory.ExpiryWarning => prefs.ExpiryWarningAlert,
        UserAlertCategory.RefundUpdate => prefs.BookingConfirmAlert,
        UserAlertCategory.Promotional => prefs.PromotionalAlert,
        _ => true
    };

    private async Task<(bool ok, string? error)> TrySendEmailAsync(
        string toEmail,
        string? fullName,
        string title,
        string body,
        string? deepLink,
        string notificationType,
        UserAlertCategory category,
        bool isEn,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_smtp.Username) ||
            string.IsNullOrWhiteSpace(_smtp.Password) ||
            _smtp.Username == "REPLACE_ME" ||
            _smtp.Password == "your-app-password")
        {
            _logger.LogWarning("SMTP chưa được cấu hình, bỏ qua gửi email thông báo tới {Email}", toEmail);
            return (false, "SMTP not configured");
        }

        try
        {
            var fromEmail = !string.IsNullOrWhiteSpace(_smtp.FromEmail) ? _smtp.FromEmail.Trim() : _smtp.Username.Trim();
            var fromName = !string.IsNullOrWhiteSpace(_smtp.FromName) ? _smtp.FromName.Trim() : "SmartLocker";
            var appPassword = _smtp.Password.Replace(" ", "");

            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress(fromName, fromEmail));
            msg.To.Add(MailboxAddress.Parse(toEmail));
            msg.Subject = $"[SmartLocker] {title}";

            var targetUrl = !string.IsNullOrWhiteSpace(deepLink)
                ? (deepLink.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || deepLink.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? deepLink
                    : $"https://www.smartlocker.id.vn{deepLink}")
                : "https://www.smartlocker.id.vn";

            var vnTime = DateTime.UtcNow.AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(fullName) ? (isEn ? "Customer" : "Quý khách") : fullName);
            var safeTitle = WebUtility.HtmlEncode(title);
            var safeBody = WebUtility.HtmlEncode(body);
            var isWelcome = string.Equals(notificationType, "WELCOME_SYSTEM", StringComparison.OrdinalIgnoreCase);
            var isPromo = string.Equals(notificationType, "PROMO_VOUCHER_NEW", StringComparison.OrdinalIgnoreCase);

            var badgeText = notificationType switch
            {
                "BOOKING_HOLD_15M" => isEn ? "15-Minute Locker Hold" : "Giữ chỗ tủ 15 phút – Chờ thanh toán",
                "STORED_CONFIRM" or "CHECK_IN_STORED" => isEn ? "Luggage Stored Successfully" : "Gửi tủ thành công",
                "COMPLETED" or "BOOKING_COMPLETED" => isEn ? "Locker Returned Successfully" : "Trả tủ thành công",
                "BOOKING_CANCELLED" => isEn ? "Booking Cancelled" : "Xác nhận hủy đặt tủ",
                "BOOKING_EXPIRED" => isEn ? "Hold Expired (15 Minutes)" : "Hết thời gian giữ chỗ 15 phút",
                "EXPIRY_WARNING" => isEn ? "Rental Expiring Soon" : "Nhắc nhở sắp hết hạn thuê tủ",
                "OVERDUE_START" => isEn ? "Overdue Locker Notice" : "Thông báo đơn quá hạn",
                "OVERDUE_6H" or "OVERDUE_24H" or "OVERDUE_48H" => isEn ? "Overdue Locker Reminder" : "Nhắc nhở quá hạn trả tủ",
                "OVERDUE_72H_WARNING" => isEn ? "Urgent 72h Overdue Warning" : "Cảnh báo khẩn cấp quá hạn 72h",
                "ABANDON_NOTICE" => isEn ? "72h Unclaimed Luggage Notice" : "Thông báo xử lý hành lý quá hạn 72h",
                "OVERDUE_SETTLED" => isEn ? "Overdue Surcharge Settled" : "Đã thanh toán phụ phí quá hạn",
                "BOOKING_EXTENDED" => isEn ? "Rental Extended" : "Gia hạn thời gian thuê thành công",
                "BOOKING_CONFIRMED" => isEn ? "Payment Confirmed" : "Thanh toán thành công",
                "REFUND_APPROVED" => isEn ? "Refund Approved & Processed" : "Hoàn tiền đã được phê duyệt",
                "REFUND_REJECTED" => isEn ? "Refund Request Update" : "Cập nhật yêu cầu hoàn tiền",
                _ when isWelcome => isEn ? "Welcome to SmartLocker" : "Chào mừng đến với SmartLocker",
                _ when isPromo => isEn ? "New Promo Voucher" : "Ưu đãi mới từ SmartLocker",
                _ when category == UserAlertCategory.Security => isEn ? "Account Security Alert" : "Cảnh báo bảo mật tài khoản",
                _ => isEn ? "SmartLocker Notification" : "Thông báo từ SmartLocker"
            };

            var greeting = isEn ? $"Hello {safeName}," : $"Xin chào {safeName},";
            var timeLabel = isEn
                ? $"Actual time: {vnTime} (GMT+7)"
                : $"Thời gian thực tế: {vnTime} (GMT+7)";

            var btnText = notificationType switch
            {
                "BOOKING_HOLD_15M" => isEn ? "Complete Payment Now" : "Hoàn tất thanh toán ngay",
                "EXPIRY_WARNING" => isEn ? "Extend Rental / View Booking" : "Gia hạn thêm / Xem đơn tủ",
                "OVERDUE_START" or "OVERDUE_6H" or "OVERDUE_24H" or "OVERDUE_48H" or "OVERDUE_72H_WARNING" => isEn ? "Pay Overdue & Retrieve Luggage" : "Thanh toán phụ phí & Nhận đồ",
                "ABANDON_NOTICE" => isEn ? "View Booking & Contact Support" : "Xem đơn & Liên hệ hỗ trợ",
                "OVERDUE_SETTLED" => isEn ? "View Unlock Ticket" : "Xem vé mở tủ",
                "STORED_CONFIRM" or "CHECK_IN_STORED" => isEn ? "Track Booking & Extend" : "Theo dõi tủ & Gia hạn",
                "COMPLETED" or "BOOKING_COMPLETED" => isEn ? "View Receipt & Rate Station" : "Xem chi tiết & Đánh giá trạm",
                "BOOKING_CANCELLED" or "BOOKING_EXPIRED" => isEn ? "View My Bookings" : "Xem lịch sử đặt chỗ",
                "REFUND_APPROVED" or "REFUND_REJECTED" => isEn ? "View Booking & Refund Details" : "Xem chi tiết đơn & hoàn tiền",
                _ when isWelcome => isEn ? "Explore SmartLocker Stations" : "Khám phá trạm SmartLocker",
                _ when isPromo => isEn ? "Book a Locker & Apply Code" : "Đặt tủ & Áp dụng mã",
                _ => isEn ? "Open SmartLocker" : "Mở SmartLocker"
            };

            var footerNote = !isWelcome && category == UserAlertCategory.Security
                ? (isEn
                    ? "If you did not authorize this change, please contact our 24/7 Support Hotline at 1900 1234 or support@smartlocker.vn immediately."
                    : "Nếu bạn không thực hiện thay đổi này, vui lòng liên hệ ngay Tổng đài hỗ trợ 24/7: 1900 1234 hoặc support@smartlocker.vn.")
                : isPromo
                    ? (isEn
                        ? "You received this offer because promotional alerts are enabled in your SmartLocker notification settings."
                        : "Bạn nhận được ưu đãi này vì đang bật thông báo khuyến mãi trong cài đặt SmartLocker.")
                    : (isEn
                        ? "Need assistance? Contact our 24/7 Support Hotline at 1900 1234 or support@smartlocker.vn."
                        : "Cần hỗ trợ? Liên hệ Tổng đài 24/7: 1900 1234 hoặc support@smartlocker.vn.");

            var bodyBuilder = new BodyBuilder
            {
                TextBody = $"{greeting}\n\n{title}\n{body}\n{timeLabel}\n{targetUrl}\n\n{footerNote}",
                HtmlBody = $@"
<div style=""font-family: 'Segoe UI', Arial, sans-serif; max-width: 560px; margin: 0 auto; background: #f8f9ff; padding: 20px; border-radius: 16px;"">
  <div style=""background: linear-gradient(135deg, #2563eb, #004ac6); padding: 28px 24px; text-align: center; border-radius: 16px 16px 0 0;"">
    {EmailBrandHelper.LogoImgHtml}
    <h1 style=""color: #ffffff; margin: 0; font-size: 24px; letter-spacing: -0.3px;"">SmartLocker</h1>
    <p style=""color: rgba(255,255,255,0.88); margin: 6px 0 0; font-size: 13px; font-weight: 600;"">{badgeText}</p>
  </div>
  <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-top: none; border-radius: 0 0 16px 16px; padding: 26px 24px;"">
    <h2 style=""margin: 0 0 12px; color: #0b1c30; font-size: 19px;"">{safeTitle}</h2>
    <p style=""margin: 0 0 12px; color: #334155; font-size: 14px; line-height: 1.6;"">{greeting}</p>
    <p style=""margin: 0 0 16px; color: #1e293b; font-size: 14px; line-height: 1.65; background: #f8f9ff; border-left: 3px solid #2563eb; padding: 14px; border-radius: 8px;"">{safeBody}</p>
    <p style=""margin: 0 0 20px; color: #64748b; font-size: 12px;"">{timeLabel}</p>
    <a href=""{targetUrl}"" style=""display: inline-block; background: #2563eb; color: #ffffff; text-decoration: none; font-weight: 700; font-size: 13px; padding: 11px 20px; border-radius: 10px;"">{btnText}</a>
    <hr style=""border: none; border-top: 1px solid #e2e8f0; margin: 22px 0 14px;"" />
    <p style=""margin: 0 0 6px; color: #64748b; font-size: 12px; line-height: 1.5;"">{footerNote}</p>
    <p style=""margin: 0; color: #94a3b8; font-size: 11px;"">&copy; 2026 SmartLocker. Smart Luggage Storage Network.</p>
  </div>
</div>"
            };
            EmailBrandHelper.AttachLogo(bodyBuilder);
            msg.Body = bodyBuilder.ToMessageBody();

            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(_smtp.Host, _smtp.Port, MailKit.Security.SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(_smtp.Username.Trim(), appPassword, ct);
            await smtp.SendAsync(msg, ct);
            await smtp.DisconnectAsync(true, ct);

            _logger.LogInformation("✅ Đã gửi email thông báo ({Title}) tới {Email}", title, toEmail);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Không gửi được email thông báo tới {Email}", toEmail);
            return (false, ex.Message);
        }
    }
}
