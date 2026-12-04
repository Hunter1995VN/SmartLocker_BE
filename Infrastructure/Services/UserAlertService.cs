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

    public UserAlertService(
        ISmartLockerDbContext db,
        IOptionsSnapshot<SmtpSettings> smtp,
        ILogger<UserAlertService> logger)
    {
        _db = db;
        _smtp = smtp.Value;
        _logger = logger;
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

            // 2. Email Notification (khi EnableEmail = true — luôn gửi bằng tiếng Anh chuyên nghiệp)
            if (prefs.EnableEmail && !string.IsNullOrWhiteSpace(user.Email))
            {
                var (emailSent, emailErr) = await TrySendEmailAsync(user.Email, user.FullName, titleEn, bodyEn, deepLink, notificationType, category, ct);
                _db.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    BookingId = bookingId,
                    Channel = "EMAIL",
                    Status = emailSent ? "SENT" : "FAILED",
                    NotificationType = dbType,
                    Title = titleEn,
                    Body = bodyEn,
                    DeepLink = deepLink,
                    SentAt = emailSent ? now : null,
                    FailedReason = emailErr,
                    CreatedAt = now
                });
            }

            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi gửi thông báo cho user {UserId} ({Type})", userId, notificationType);
        }
    }

    private static string ToDbNotificationType(string notificationType) => notificationType switch
    {
        "BOOKING_CONFIRMED" or "CHECKIN_REMINDER" or "STORED_CONFIRM" or "EXPIRY_WARNING"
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
                ? $"https://www.smartlocker.id.vn{deepLink}"
                : "https://www.smartlocker.id.vn";

            var vnTime = DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy");
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(fullName) ? "Customer" : fullName);
            var safeTitle = WebUtility.HtmlEncode(title);
            var safeBody = WebUtility.HtmlEncode(body);
            var isWelcome = string.Equals(notificationType, "WELCOME_SYSTEM", StringComparison.OrdinalIgnoreCase);
            var isPromo = string.Equals(notificationType, "PROMO_VOUCHER_NEW", StringComparison.OrdinalIgnoreCase);
            var badgeText = isWelcome
                ? "Welcome to SmartLocker"
                : isPromo
                    ? "New Promo Voucher"
                    : category == UserAlertCategory.Security
                        ? "Account Security Alert"
                        : "SmartLocker Notification";
            var greeting = $"Hello {safeName},";
            var timeLabel = $"Timestamp: {vnTime} (GMT+7)";
            var btnText = isWelcome
                ? "Explore SmartLocker Stations"
                : isPromo
                    ? "Book a Locker & Apply Code"
                    : "Open SmartLocker";
            var footerNote = !isWelcome && category == UserAlertCategory.Security
                ? "If you did not authorize this change, please contact our 24/7 Support Hotline at 1900 1234 or support@smartlocker.vn immediately."
                : isPromo
                    ? "You received this offer because promotional alerts are enabled in your SmartLocker notification settings."
                    : "Need assistance? Contact our 24/7 Support Hotline at 1900 1234 or support@smartlocker.vn.";

            msg.Body = new BodyBuilder
            {
                TextBody = $"{greeting}\n\n{title}\n{body}\n{timeLabel}\n{targetUrl}\n\n{footerNote}",
                HtmlBody = $@"
<div style=""font-family: 'Segoe UI', Arial, sans-serif; max-width: 560px; margin: 0 auto; background: #f8f9ff; padding: 20px; border-radius: 16px;"">
  <div style=""background: linear-gradient(135deg, #2563eb, #004ac6); padding: 28px 24px; text-align: center; border-radius: 16px 16px 0 0;"">
    <div style=""display: inline-block; width: 44px; height: 44px; line-height: 44px; border-radius: 12px; background: rgba(255,255,255,0.18); border: 1px solid rgba(255,255,255,0.28); font-size: 22px; margin-bottom: 10px;"">&#128274;</div>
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
            }.ToMessageBody();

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
