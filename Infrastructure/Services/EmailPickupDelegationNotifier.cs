using System.Net;
using Application.Interfaces;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Infrastructure.Services;

/// <summary>
/// UC-T16: gửi mã ủy quyền lấy đồ tới email của người nhận qua cấu hình SmtpSettings sẵn có.
/// Hệ thống chưa tích hợp nhà cung cấp SMS, nên liên hệ là số điện thoại sẽ trả về MANUAL.
/// Mã PIN không được ghi vào log.
/// </summary>
public class EmailPickupDelegationNotifier(IOptionsSnapshot<SmtpSettings> options, ILogger<EmailPickupDelegationNotifier> logger) : IPickupDelegationNotifier
{
    public async Task<DelegationDelivery> SendAsync(string contact, string pin, DateTime expiresAtUtc, string stationName, string bookingCode, CancellationToken ct = default)
    {
        var to = contact.Trim();
        if (!to.Contains('@')) return new("MANUAL", false, "NO_SMS_PROVIDER");

        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Password)
            || settings.Username == "REPLACE_ME" || settings.Password == "your-app-password")
        {
            logger.LogWarning("Chưa cấu hình SMTP nên không gửi mã ủy quyền tới người nhận của đơn {BookingCode}.", bookingCode);
            return new("EMAIL", false, "SMTP_NOT_CONFIGURED");
        }

        try
        {
            if (!MailboxAddress.TryParse(to, out var recipient)) return new("EMAIL", false, "INVALID_ADDRESS");
            var fromEmail = string.IsNullOrWhiteSpace(settings.FromEmail) ? settings.Username.Trim() : settings.FromEmail.Trim();
            var fromName = string.IsNullOrWhiteSpace(settings.FromName) ? "SmartLocker" : settings.FromName.Trim();

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(fromName, fromEmail));
            message.To.Add(recipient);
            message.Subject = $"[SmartLocker] Delegated Pickup PIN – #{bookingCode}";
            var vietnam = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc), VietnamTimeZone());
            var spaced = $"{pin[..4]} {pin[4..]}";
            var safeStation = WebUtility.HtmlEncode(stationName);
            var safeBooking = WebUtility.HtmlEncode(bookingCode);
            var expiresText = $"{vietnam:HH:mm dd/MM/yyyy} (GMT+7)";

            message.Body = new BodyBuilder
            {
                TextBody =
                    $"SmartLocker — Delegated Pickup Authorization\n\n" +
                    $"You have been authorized to pick up luggage at {stationName} (Booking #{bookingCode}).\n\n" +
                    $"One-time 8-digit Pickup PIN: {spaced}\n" +
                    $"Valid until: {expiresText}\n\n" +
                    $"How to collect at the Kiosk:\n" +
                    $"1. Go to the SmartLocker Kiosk at {stationName}.\n" +
                    $"2. Select \"Pick Up\" (Check-out) and choose \"Enter PIN\".\n" +
                    $"3. Enter the 8-digit PIN above, take all items, and close the locker door firmly.\n\n" +
                    $"Security notice: This PIN is valid for single use only at the exact station. Do not share it with anyone else.",
                HtmlBody = $@"
<div style=""font-family: 'Segoe UI', Arial, sans-serif; max-width: 560px; margin: 0 auto; background: #f8f9ff; padding: 20px; border-radius: 16px;"">
  <div style=""background: linear-gradient(135deg, #2563eb, #004ac6); padding: 28px 24px; text-align: center; border-radius: 16px 16px 0 0;"">
    <img src=""https://www.smartlocker.id.vn/logo.png"" alt=""SmartLocker"" width=""48"" height=""48"" style=""display: block; margin: 0 auto 10px; border-radius: 12px; border: 1.5px solid rgba(255,255,255,0.45); box-shadow: 0 4px 12px rgba(15,23,42,0.22);"" />
    <h1 style=""color: #ffffff; margin: 0; font-size: 24px; letter-spacing: -0.3px;"">SmartLocker</h1>
    <p style=""color: rgba(255,255,255,0.88); margin: 6px 0 0; font-size: 13px; font-weight: 600;"">Delegated Pickup Authorization</p>
  </div>
  <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-top: none; border-radius: 0 0 16px 16px; padding: 26px 24px;"">
    <h2 style=""margin: 0 0 10px; color: #0b1c30; font-size: 19px;"">Authorized Luggage Pickup Code</h2>
    <p style=""margin: 0 0 18px; color: #334155; font-size: 14px; line-height: 1.6;"">
      You have been authorized to pick up luggage at <strong>{safeStation}</strong> for booking <strong style=""font-family: monospace;"">#{safeBooking}</strong>.
    </p>

    <div style=""background: #f8fafc; border: 2px dashed #2563eb; border-radius: 12px; padding: 18px 16px; text-align: center; margin-bottom: 20px;"">
      <div style=""font-size: 11px; font-weight: 700; text-transform: uppercase; letter-spacing: 1px; color: #2563eb; margin-bottom: 6px;"">One-time 8-digit Pickup PIN</div>
      <div style=""font-size: 34px; font-weight: 800; letter-spacing: 6px; color: #0b1c30; font-family: 'Courier New', monospace;"">{spaced}</div>
      <div style=""font-size: 12px; color: #64748b; margin-top: 6px;"">Valid until <strong>{expiresText}</strong></div>
    </div>

    <table style=""width: 100%; border-collapse: collapse; margin-bottom: 20px; border: 1px solid #e2e8f0; border-radius: 8px;"">
      <tr>
        <td style=""padding: 10px 12px; color: #64748b; font-size: 13px; border-bottom: 1px solid #e2e8f0;"">Booking Code</td>
        <td style=""padding: 10px 12px; color: #0f172a; font-size: 13px; font-weight: 700; font-family: monospace; text-align: right; border-bottom: 1px solid #e2e8f0;"">#{safeBooking}</td>
      </tr>
      <tr>
        <td style=""padding: 10px 12px; color: #64748b; font-size: 13px; border-bottom: 1px solid #e2e8f0;"">Station</td>
        <td style=""padding: 10px 12px; color: #0f172a; font-size: 13px; font-weight: 600; text-align: right; border-bottom: 1px solid #e2e8f0;"">{safeStation}</td>
      </tr>
      <tr>
        <td style=""padding: 10px 12px; color: #64748b; font-size: 13px; border-bottom: 1px solid #e2e8f0;"">Expires At</td>
        <td style=""padding: 10px 12px; color: #b45309; font-size: 13px; font-weight: 700; text-align: right; border-bottom: 1px solid #e2e8f0;"">{expiresText}</td>
      </tr>
      <tr>
        <td style=""padding: 10px 12px; color: #64748b; font-size: 13px;"">Usage Policy</td>
        <td style=""padding: 10px 12px; color: #0f172a; font-size: 13px; font-weight: 600; text-align: right;"">Single-use at station Kiosk</td>
      </tr>
    </table>

    <div style=""background: #eff6ff; border-left: 3px solid #2563eb; border-radius: 8px; padding: 14px 16px; margin-bottom: 18px;"">
      <div style=""font-size: 13px; font-weight: 700; color: #1e3a8a; margin-bottom: 6px;"">How to collect at the Kiosk:</div>
      <ol style=""margin: 0; padding-left: 18px; color: #1e293b; font-size: 13px; line-height: 1.65;"">
        <li>Go to the SmartLocker Kiosk at <strong>{safeStation}</strong>.</li>
        <li>Select <strong>Pick Up (Check-out)</strong> and choose <strong>Enter PIN</strong>.</li>
        <li>Enter the 8-digit PIN above, collect all luggage, and close the door firmly.</li>
      </ol>
    </div>

    <p style=""margin: 0; color: #64748b; font-size: 12px; line-height: 1.5;"">
      Security notice: Do not share this code with anyone else. Need assistance? Contact our 24/7 Support Hotline at 1900 1234 or support@smartlocker.vn.
    </p>
    <hr style=""border: none; border-top: 1px solid #e2e8f0; margin: 18px 0 12px;"" />
    <p style=""margin: 0; color: #94a3b8; font-size: 11px; text-align: center;"">&copy; 2026 SmartLocker. Smart Luggage Storage Network.</p>
  </div>
</div>"
            }.ToMessageBody();

            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(settings.Host, settings.Port, MailKit.Security.SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(settings.Username.Trim(), settings.Password.Replace(" ", string.Empty), ct);
            await smtp.SendAsync(message, ct);
            await smtp.DisconnectAsync(true, ct);
            return new("EMAIL", true, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Không gửi được mã ủy quyền của đơn {BookingCode}.", bookingCode);
            return new("EMAIL", false, "SEND_FAILED");
        }
    }

    private static TimeZoneInfo VietnamTimeZone()
    {
        foreach (var id in new[] { "SE Asia Standard Time", "Asia/Ho_Chi_Minh" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "ICT", "ICT");
    }
}
