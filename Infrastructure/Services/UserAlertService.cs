using System.Collections.Concurrent;
using System.Globalization;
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
        var pending = new List<Notification>();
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
                AddTracked(pending, new Notification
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

            // 2. Email Notification (khi EnableEmail = true — luôn gửi bằng tiếng Anh; nếu khách Walk-in có email liên hệ thì gửi tới email đó)
            var recipientEmail = user.Email;
            if (!string.IsNullOrWhiteSpace(recipientEmail)
                && recipientEmail.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase))
            {
                recipientEmail = await _db.AuditLogs.AsNoTracking()
                    .Where(a => a.Action == "WALKIN_CONTACT_EMAIL"
                        && a.TargetEntity == "User"
                        && a.TargetId == userId.ToString()
                        && a.UserEmail != null)
                    .OrderByDescending(a => a.CreatedAt)
                    .Select(a => a.UserEmail)
                    .FirstOrDefaultAsync(ct);
            }

            var isDeliverableEmail = !string.IsNullOrWhiteSpace(recipientEmail)
                && !recipientEmail.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase);

            if (prefs.EnableEmail && isDeliverableEmail)
            {
                var (emailSent, emailErr) = await TrySendEmailAsync(
                    recipientEmail!, user.FullName, titleEn, bodyEn, deepLink, notificationType, category, isEn: true, ct);
                AddTracked(pending, new Notification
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
            DetachUnsaved(pending);
            _logger.LogError(ex, "Lỗi gửi thông báo cho user {UserId} ({Type})", userId, notificationType);
        }
    }

    /// <summary>
    /// Các giá trị NotificationType mà ràng buộc CHECK chk_Notif_Type trên bảng Notifications cho phép.
    /// Lưu một giá trị khác làm SaveChanges thất bại; lỗi bị nuốt nên thông báo (chuông + bản ghi email) bị mất.
    /// Các loại mở rộng (BOOKING_EXTENDED, BOOKING_CANCELLED, BOOKING_EXPIRED, BOOKING_HOLD_15M...) được lưu là GENERIC;
    /// loại hiển thị được suy ra lại ở NotificationsController.ResolveDisplayNotificationType dựa trên tiêu đề.
    /// </summary>
    public static readonly IReadOnlySet<string> DbAllowedNotificationTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "GENERIC", "INCIDENT_ALERT", "COMPLETED", "ABANDON_NOTICE", "OVERDUE_72H_WARNING",
        "OVERDUE_48H", "OVERDUE_24H", "OVERDUE_6H", "OVERDUE_START", "EXPIRY_WARNING",
        "STORED_CONFIRM", "CHECKIN_REMINDER", "BOOKING_CONFIRMED"
    };

    public static string ToDbNotificationType(string notificationType)
    {
        var mapped = notificationType switch
        {
            "CHECK_IN_STORED" => "STORED_CONFIRM",
            "OVERDUE_ALERT" => "OVERDUE_START",
            "BOOKING_COMPLETED" => "COMPLETED",
            "SECURITY_PASSWORD_CHANGED" or "SECURITY_PASSWORD_RESET" => "INCIDENT_ALERT",
            _ => notificationType
        };
        return DbAllowedNotificationTypes.Contains(mapped) ? mapped : "GENERIC";
    }

    /// <summary>Thêm thông báo vào context và ghi nhớ để gỡ ra nếu lần lưu này thất bại.</summary>
    private void AddTracked(List<Notification> added, Notification notification)
    {
        added.Add(notification);
        _db.Notifications.Add(notification);
    }

    /// <summary>
    /// Gỡ các thông báo chưa lưu được khỏi change tracker, để chúng không làm hỏng
    /// các lần SaveChanges sau trong cùng request (ví dụ bước lưu thanh toán).
    /// </summary>
    private void DetachUnsaved(List<Notification> added)
    {
        if (_db is not DbContext ctx) return;
        foreach (var n in added)
        {
            var entry = ctx.Entry(n);
            if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        }
    }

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
        if (!IsSmtpConfigured())
        {
            _logger.LogWarning("SMTP chưa được cấu hình, bỏ qua gửi email thông báo tới {Email}", toEmail);
            return (false, "SMTP not configured");
        }

        try
        {
            var msg = CreateMessage(toEmail, $"[SmartLocker] {title}");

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

            await SendMessageAsync(msg, ct);

            _logger.LogInformation("✅ Đã gửi email thông báo ({Title}) tới {Email}", title, toEmail);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Không gửi được email thông báo tới {Email}", toEmail);
            return (false, ex.Message);
        }
    }

    private bool IsSmtpConfigured() =>
        !string.IsNullOrWhiteSpace(_smtp.Username) &&
        !string.IsNullOrWhiteSpace(_smtp.Password) &&
        _smtp.Username != "REPLACE_ME" &&
        _smtp.Password != "your-app-password";

    private MimeMessage CreateMessage(string toEmail, string subject)
    {
        var fromEmail = !string.IsNullOrWhiteSpace(_smtp.FromEmail) ? _smtp.FromEmail.Trim() : _smtp.Username.Trim();
        var fromName = !string.IsNullOrWhiteSpace(_smtp.FromName) ? _smtp.FromName.Trim() : "SmartLocker";
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(fromName, fromEmail));
        msg.To.Add(MailboxAddress.Parse(toEmail));
        msg.Subject = subject;
        return msg;
    }

    private async Task SendMessageAsync(MimeMessage msg, CancellationToken ct)
    {
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(_smtp.Host, _smtp.Port, MailKit.Security.SecureSocketOptions.StartTls, ct);
        await smtp.AuthenticateAsync(_smtp.Username.Trim(), _smtp.Password.Replace(" ", ""), ct);
        await smtp.SendAsync(msg, ct);
        await smtp.DisconnectAsync(true, ct);
    }

    // ================== UC-T07: Biên nhận gia hạn tủ ==================

    // PayOS webhook và trang return (sync) có thể xác nhận cùng một giao dịch gần như đồng thời.
    // Khóa theo PaymentId trong lúc đang gửi; sau đó bản ghi Notification (có mã giao dịch trong tiêu đề) chặn gửi lại.
    private static readonly ConcurrentDictionary<Guid, byte> ExtensionReceiptsInFlight = new();
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");

    public async Task SendExtensionReceiptAsync(ExtensionReceipt r, CancellationToken ct = default)
    {
        if (!ExtensionReceiptsInFlight.TryAdd(r.PaymentId, 0)) return;
        var pending = new List<Notification>();
        try
        {
            var marker = $"#{r.OrderCode}";
            var alreadySent = await _db.Notifications.AsNoTracking()
                .AnyAsync(n => n.BookingId == r.BookingId && n.Title.Contains(marker), ct);
            if (alreadySent) return;

            var user = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == r.UserId && u.DeletedAt == null, ct);
            if (user == null) return;

            var prefs = await LoadPreferencesAsync(r.UserId, ct);
            // Quy ước của nhóm: email Gmail luôn gửi bằng tiếng Anh; chuông thông báo trong app dùng tiếng Việt.
            const bool isEn = true;

            var oldEnd = r.OldEndAtUtc.AddHours(7).ToString("HH:mm dd/MM/yyyy");
            var newEnd = r.NewEndAtUtc.AddHours(7).ToString("HH:mm dd/MM/yyyy");
            var paidAt = r.PaidAtUtc.AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
            var amount = r.Amount.ToString("#,##0", ViCulture) + " ₫";
            var added = FormatDuration(r.NewEndAtUtc - r.OldEndAtUtc, isEn);
            var deepLink = $"/booking-detail?bookingId={r.BookingId}";
            var now = DateTime.UtcNow;

            var titleVi = $"Gia hạn đơn {r.BookingCode} thành công ({marker})";
            var bodyVi = $"Đã nhận {amount} gia hạn thêm {FormatDuration(r.NewEndAtUtc - r.OldEndAtUtc, false)} tại {r.StationName}. " +
                         $"Hạn trả tủ mới: {newEnd} (trước đó {oldEnd}). Mã QR và PIN mở tủ giữ nguyên, có hiệu lực đến hạn mới.";
            var titleEn = $"Booking {r.BookingCode} extended ({marker})";
            var bodyEn = $"We received {amount} to extend your locker at {r.StationName} by {FormatDuration(r.NewEndAtUtc - r.OldEndAtUtc, true)}. " +
                         $"New pick-up deadline: {newEnd} (GMT+7), previously {oldEnd}. Your QR code and PIN stay the same and remain valid until the new deadline.";

            // 1. Thông báo trong ứng dụng (chuông thông báo)
            if (prefs.EnableWebPush)
            {
                AddTracked(pending, new Notification
                {
                    Id = Guid.NewGuid(), UserId = r.UserId, BookingId = r.BookingId,
                    Channel = "PUSH", Status = "SENT", NotificationType = "GENERIC",
                    Title = titleVi, Body = bodyVi, DeepLink = deepLink, SentAt = now, CreatedAt = now
                });
            }

            // 2. Email biên nhận: là biên nhận thanh toán nên chỉ phụ thuộc kênh Email, không phụ thuộc nhóm "xác nhận đặt chỗ"
            var isDeliverableEmail = !string.IsNullOrWhiteSpace(user.Email)
                && !user.Email.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase);
            if (prefs.EnableEmail && isDeliverableEmail)
            {
                string? error = null;
                var sent = false;
                if (!IsSmtpConfigured())
                {
                    error = "SMTP not configured";
                    _logger.LogWarning("SMTP chưa được cấu hình, bỏ qua email biên nhận gia hạn tới {Email}", user.Email);
                }
                else
                {
                    try
                    {
                        var msg = CreateMessage(user.Email!, $"[SmartLocker] {titleEn}");
                        msg.Body = BuildExtensionReceiptBody(r, user.FullName, isEn, oldEnd, newEnd, paidAt, amount, added, deepLink);
                        await SendMessageAsync(msg, ct);
                        sent = true;
                        _logger.LogInformation("✅ Đã gửi email biên nhận gia hạn {OrderCode} tới {Email}", r.OrderCode, user.Email);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        _logger.LogWarning(ex, "⚠️ Không gửi được email biên nhận gia hạn tới {Email}", user.Email);
                    }
                }

                AddTracked(pending, new Notification
                {
                    Id = Guid.NewGuid(), UserId = r.UserId, BookingId = r.BookingId,
                    Channel = "EMAIL", Status = sent ? "SENT" : "FAILED", NotificationType = "GENERIC",
                    Title = titleEn.Length > 200 ? titleEn[..200] : titleEn, Body = bodyEn, DeepLink = deepLink,
                    SentAt = sent ? now : null, FailedReason = error, CreatedAt = now
                });
            }

            await _db.SaveChangesAsync(ct);

            if (_notifications != null && prefs.EnableWebPush)
            {
                try { await _notifications.NotifyUserNotificationsChangedAsync(r.UserId, ct); }
                catch { /* SignalR push is best-effort; polling recovers */ }
            }
        }
        catch (Exception ex)
        {
            DetachUnsaved(pending);
            _logger.LogError(ex, "Lỗi gửi biên nhận gia hạn cho đơn {BookingId} ({OrderCode})", r.BookingId, r.OrderCode);
        }
        finally
        {
            ExtensionReceiptsInFlight.TryRemove(r.PaymentId, out _);
        }
    }

    private static string FormatDuration(TimeSpan span, bool isEn)
    {
        var totalMinutes = Math.Max(0, (int)Math.Round(span.TotalMinutes));
        var h = totalMinutes / 60;
        var m = totalMinutes % 60;
        if (isEn)
            return m == 0 ? $"{h} hour{(h == 1 ? "" : "s")}" : h == 0 ? $"{m} minutes" : $"{h}h {m}m";
        return m == 0 ? $"{h} giờ" : h == 0 ? $"{m} phút" : $"{h} giờ {m} phút";
    }

    private static MimeEntity BuildExtensionReceiptBody(ExtensionReceipt r, string? fullName, bool isEn,
        string oldEnd, string newEnd, string paidAt, string amount, string added, string deepLink)
    {
        static string E(string? v) => WebUtility.HtmlEncode(v ?? "");
        var url = $"https://www.smartlocker.id.vn{deepLink}";
        var name = string.IsNullOrWhiteSpace(fullName) ? (isEn ? "Customer" : "Quý khách") : fullName;
        var locker = string.IsNullOrWhiteSpace(r.LockerCode) ? $"{r.Size}" : $"{r.LockerCode} ({r.Size})";

        var L = isEn
            ? new { Badge = "Extension payment receipt", Heading = "Your locker has been extended", Hello = $"Hello {name},",
                    Intro = "Your extension payment was confirmed by PayOS. Here are the details:",
                    Booking = "Booking code", Station = "Station", Locker = "Locker", Added = "Time added",
                    Old = "Previous deadline", New = "New pick-up deadline", Amount = "Amount paid", Order = "PayOS order code",
                    Paid = "Paid at", Note = "Your QR code and PIN stay the same and are valid until the new deadline. Please pick up your luggage before then to avoid overdue fees.",
                    Button = "View booking", Footer = "This email was sent automatically after your extension payment was confirmed." }
            : new { Badge = "Biên nhận thanh toán gia hạn", Heading = "Gia hạn tủ thành công", Hello = $"Xin chào {name},",
                    Intro = "Giao dịch gia hạn của bạn đã được PayOS xác nhận. Chi tiết như sau:",
                    Booking = "Mã đơn", Station = "Trạm", Locker = "Ngăn tủ", Added = "Thời gian gia hạn",
                    Old = "Hạn trả cũ", New = "Hạn trả tủ mới", Amount = "Số tiền đã thanh toán", Order = "Mã giao dịch PayOS",
                    Paid = "Thời điểm thanh toán", Note = "Mã QR và PIN mở tủ giữ nguyên, có hiệu lực đến hạn mới. Vui lòng lấy đồ trước thời điểm này để tránh phụ phí quá hạn.",
                    Button = "Xem đơn đặt tủ", Footer = "Email này được gửi tự động khi giao dịch gia hạn được xác nhận." };

        string Row(string label, string value, bool strong = false) =>
            $@"<tr><td style=""padding:9px 0;color:#64748b;font-size:13px;border-bottom:1px solid #eef2f7;"">{E(label)}</td>" +
            $@"<td style=""padding:9px 0;text-align:right;font-size:13px;border-bottom:1px solid #eef2f7;color:{(strong ? "#047857" : "#0b1c30")};font-weight:{(strong ? 800 : 600)};"">{E(value)}</td></tr>";

        var stationLine = string.IsNullOrWhiteSpace(r.StationAddress) ? r.StationName : $"{r.StationName} · {r.StationAddress}";
        var html = $@"
<div style=""font-family:'Segoe UI',Arial,sans-serif;max-width:560px;margin:0 auto;background:#f8f9ff;padding:20px;border-radius:16px;"">
  <div style=""background:linear-gradient(135deg,#059669,#047857);padding:26px 24px;text-align:center;border-radius:16px 16px 0 0;"">
    {EmailBrandHelper.LogoImgHtml}
    <h1 style=""color:#fff;margin:0;font-size:22px;"">SmartLocker</h1>
    <p style=""color:rgba(255,255,255,0.9);margin:6px 0 0;font-size:13px;font-weight:600;"">{E(L.Badge)}</p>
  </div>
  <div style=""background:#fff;border:1px solid #e2e8f0;border-top:none;border-radius:0 0 16px 16px;padding:24px;"">
    <h2 style=""margin:0 0 10px;color:#0b1c30;font-size:19px;"">{E(L.Heading)}</h2>
    <p style=""margin:0 0 6px;color:#334155;font-size:14px;"">{E(L.Hello)}</p>
    <p style=""margin:0 0 14px;color:#334155;font-size:14px;line-height:1.6;"">{E(L.Intro)}</p>
    <div style=""background:#ecfdf5;border:1px solid #a7f3d0;border-radius:12px;padding:14px;text-align:center;margin-bottom:14px;"">
      <div style=""color:#047857;font-size:12px;font-weight:700;text-transform:uppercase;letter-spacing:.4px;"">{E(L.New)}</div>
      <div style=""color:#065f46;font-size:24px;font-weight:800;margin-top:4px;"">{E(newEnd)}</div>
      <div style=""color:#047857;font-size:12px;margin-top:2px;"">GMT+7</div>
    </div>
    <table style=""width:100%;border-collapse:collapse;"">
      {Row(L.Booking, r.BookingCode)}
      {Row(L.Station, stationLine)}
      {Row(L.Locker, locker)}
      {Row(L.Added, "+" + added)}
      {Row(L.Old, oldEnd)}
      {Row(L.New, newEnd)}
      {Row(L.Amount, amount, true)}
      {Row(L.Order, r.OrderCode)}
      {Row(L.Paid, paidAt)}
    </table>
    <p style=""margin:16px 0 18px;color:#1e293b;font-size:13px;line-height:1.6;background:#f8f9ff;border-left:3px solid #059669;padding:12px;border-radius:8px;"">{E(L.Note)}</p>
    <a href=""{E(url)}"" style=""display:inline-block;background:#059669;color:#fff;text-decoration:none;font-weight:700;font-size:13px;padding:11px 20px;border-radius:10px;"">{E(L.Button)}</a>
    <hr style=""border:none;border-top:1px solid #e2e8f0;margin:20px 0 12px;"" />
    <p style=""margin:0;color:#94a3b8;font-size:11px;"">{E(L.Footer)} &copy; 2026 SmartLocker.</p>
  </div>
</div>";

        var text = string.Join("\n", new[]
        {
            L.Hello, "", L.Intro,
            $"{L.Booking}: {r.BookingCode}", $"{L.Station}: {stationLine}", $"{L.Locker}: {locker}",
            $"{L.Added}: +{added}", $"{L.Old}: {oldEnd}", $"{L.New}: {newEnd} (GMT+7)",
            $"{L.Amount}: {amount}", $"{L.Order}: {r.OrderCode}", $"{L.Paid}: {paidAt}", "", L.Note, url
        });

        var builder = new BodyBuilder { HtmlBody = html, TextBody = text };
        EmailBrandHelper.AttachLogo(builder);
        return builder.ToMessageBody();
    }
}
