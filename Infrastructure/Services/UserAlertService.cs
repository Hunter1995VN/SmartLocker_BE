using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Application.DTOs.Auth;
using Application.Interfaces;
using Domain.Entities;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Infrastructure.Services;

/// <summary>
/// Dịch vụ gửi thông báo đa kênh (In-App WebPush, Email SMTP, SMS Webhook/Log)
/// dựa trên cấu hình kênh nhận thông báo (UC-T22) của từng người dùng.
/// </summary>
public class UserAlertService : IUserAlertService
{
    private readonly ISmartLockerDbContext _db;
    private readonly SmtpSettings _smtp;
    private readonly IConfiguration _config;
    private readonly HttpClient _http;
    private readonly ILogger<UserAlertService> _logger;

    public UserAlertService(
        ISmartLockerDbContext db,
        IOptionsSnapshot<SmtpSettings> smtp,
        IConfiguration config,
        HttpClient http,
        ILogger<UserAlertService> logger)
    {
        _db = db;
        _smtp = smtp.Value;
        _config = config;
        _http = http;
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
        var user = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct);
        if (user == null) return;

        var prefs = await LoadPreferencesAsync(userId, ct);
        if (!IsCategoryEnabled(prefs, category)) return;

        var isEn = string.Equals(prefs.PreferredLanguage, "en", StringComparison.OrdinalIgnoreCase);
        var localizedTitle = isEn ? titleEn : titleVi;
        var localizedBody = isEn ? bodyEn : bodyVi;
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
                NotificationType = notificationType,
                Title = titleVi,
                Body = bodyVi,
                DeepLink = deepLink,
                SentAt = now,
                CreatedAt = now
            });
        }

        // 2. Email Notification (khi EnableEmail = true)
        if (prefs.EnableEmail && !string.IsNullOrWhiteSpace(user.Email))
        {
            var (emailSent, emailErr) = await TrySendEmailAsync(user.Email, user.FullName, localizedTitle, localizedBody, deepLink, category, isEn, ct);
            _db.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                BookingId = bookingId,
                Channel = "EMAIL",
                Status = emailSent ? "SENT" : "FAILED",
                NotificationType = notificationType,
                Title = localizedTitle,
                Body = localizedBody,
                DeepLink = deepLink,
                SentAt = emailSent ? now : null,
                FailedReason = emailErr,
                CreatedAt = now
            });
        }

        // 3. SMS Notification (khi EnableSms = true và có SĐT)
        if (prefs.EnableSms && !string.IsNullOrWhiteSpace(user.Phone))
        {
            var (smsSent, smsErr) = await TrySendSmsAsync(user.Phone, $"[SmartLocker] {localizedTitle}: {localizedBody}", ct);
            _db.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                BookingId = bookingId,
                Channel = "SMS",
                Status = smsSent ? "SENT" : "FAILED",
                NotificationType = notificationType,
                Title = localizedTitle,
                Body = localizedBody,
                DeepLink = deepLink,
                SentAt = smsSent ? now : null,
                FailedReason = smsErr,
                CreatedAt = now
            });
        }

        await _db.SaveChangesAsync(ct);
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
        _ => true
    };

    private async Task<(bool ok, string? error)> TrySendEmailAsync(
        string toEmail,
        string? fullName,
        string title,
        string body,
        string? deepLink,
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
                ? $"https://www.smartlocker.id.vn{deepLink}"
                : "https://www.smartlocker.id.vn";

            var vnTime = DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy");
            var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(fullName) ? (isEn ? "Customer" : "Quý khách") : fullName);
            var safeTitle = WebUtility.HtmlEncode(title);
            var safeBody = WebUtility.HtmlEncode(body);
            var accent = category == UserAlertCategory.Security || category == UserAlertCategory.OverduePenalty ? "#dc2626" : "#2563eb";
            var greeting = isEn ? $"Hello {safeName}," : $"Xin chào {safeName},";
            var timeLabel = isEn ? $"Time: {vnTime} (GMT+7)" : $"Thời gian: {vnTime} (GMT+7)";
            var btnText = isEn ? "Open SmartLocker" : "Mở SmartLocker";
            var footerNote = category == UserAlertCategory.Security
                ? (isEn
                    ? "If you did not perform this action, please contact our 24/7 hotline 1900 1234 immediately."
                    : "Nếu bạn không thực hiện thay đổi này, vui lòng liên hệ ngay Tổng đài hỗ trợ 24/7: 1900 1234.")
                : (isEn
                    ? "Automated notification from SmartLocker."
                    : "Thông báo từ hệ thống SmartLocker.");

            msg.Body = new BodyBuilder
            {
                TextBody = $"{greeting}\n\n{title}\n{body}\n{timeLabel}\n{targetUrl}\n\n{footerNote}",
                HtmlBody = $@"
<div style=""font-family: 'Segoe UI', Arial, sans-serif; max-width: 560px; margin: 0 auto; background: #f8fafc; padding: 24px; border-radius: 16px;"">
  <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-radius: 14px; padding: 24px;"">
    <div style=""display: inline-block; padding: 4px 10px; border-radius: 999px; background: {accent}15; color: {accent}; font-size: 12px; font-weight: 700; margin-bottom: 12px;"">
      SmartLocker Notification
    </div>
    <h2 style=""margin: 0 0 12px; color: #0f172a; font-size: 20px;"">{safeTitle}</h2>
    <p style=""margin: 0 0 12px; color: #334155; font-size: 14px; line-height: 1.6;"">{greeting}</p>
    <p style=""margin: 0 0 16px; color: #1e293b; font-size: 14px; line-height: 1.6; background: #f1f5f9; padding: 14px; border-radius: 10px;"">{safeBody}</p>
    <p style=""margin: 0 0 18px; color: #64748b; font-size: 12px;"">{timeLabel}</p>
    <a href=""{targetUrl}"" style=""display: inline-block; background: #2563eb; color: #ffffff; text-decoration: none; font-weight: 700; font-size: 13px; padding: 10px 18px; border-radius: 10px;"">{btnText}</a>
    <hr style=""border: none; border-top: 1px solid #e2e8f0; margin: 20px 0 12px;"" />
    <p style=""margin: 0; color: #64748b; font-size: 12px; line-height: 1.5;"">{footerNote}</p>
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

    private async Task<(bool ok, string? error)> TrySendSmsAsync(string phone, string message, CancellationToken ct)
    {
        var webhookUrl = _config["SmsSettings:WebhookUrl"] ?? Environment.GetEnvironmentVariable("SMS_WEBHOOK_URL");
        if (!string.IsNullOrWhiteSpace(webhookUrl))
        {
            try
            {
                var res = await _http.PostAsJsonAsync(webhookUrl, new { to = phone, message }, ct);
                if (res.IsSuccessStatusCode)
                {
                    _logger.LogInformation("✅ Đã gửi SMS tới {Phone}", phone);
                    return (true, null);
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("⚠️ SMS webhook trả mã {Status}: {Body}", res.StatusCode, body);
                return (false, $"SMS webhook HTTP {(int)res.StatusCode}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Lỗi gửi SMS tới {Phone}", phone);
                return (false, ex.Message);
            }
        }

        // Chưa cấu hình nhà cung cấp SMS thực tế: ghi nhận lịch sử gửi SMS ở mức log hệ thống
        _logger.LogInformation("📱 [SMS Alert -> {Phone}] {Message}", phone, message);
        return (true, null);
    }
}
