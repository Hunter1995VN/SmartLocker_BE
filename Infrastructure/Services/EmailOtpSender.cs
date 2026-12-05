using System.Security.Cryptography;
using System.Text;
using MailKit.Net.Smtp;
using MimeKit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Domain.Interfaces;

namespace Infrastructure.Services;

/// <summary>
/// Cấu hình SMTP & Email để gửi OTP qua Gmail.
/// Cấu hình trong appsettings.json: SmtpSettings.{Host, Port, Username, Password, FromEmail, FromName}.
/// </summary>
public class SmtpSettings
{
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromEmail { get; set; } = "no-reply@smartlocker.vn";
    public string FromName { get; set; } = "SmartLocker";
}

/// <summary>
/// Gửi OTP qua email (SMTP MailKit). Có thể thêm SMS Twilio sau bằng cách implement IOtpSender khác.
/// </summary>
public class EmailOtpSender : IOtpSender
{
    private readonly SmtpSettings _settings;
    private readonly ILogger<EmailOtpSender> _logger;
    private readonly IOtpGenerator _generator;

    public EmailOtpSender(
        IOptionsSnapshot<SmtpSettings> settings,
        ILogger<EmailOtpSender> logger,
        IOtpGenerator generator)
    {
        _settings = settings.Value;
        _logger = logger;
        _generator = generator;
    }

    public async Task SendAsync(string destination, string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_settings.Username) ||
            string.IsNullOrWhiteSpace(_settings.Password) ||
            _settings.Username == "REPLACE_ME" ||
            _settings.Password == "your-app-password")
        {
            _logger.LogError("❌ Chưa cấu hình SmtpSettings.Username hoặc SmtpSettings.Password trong appsettings.json nên không thể gửi OTP tới {Destination}.", destination);
            throw new InvalidOperationException("Chưa cấu hình tài khoản Gmail SMTP (Username/Password) trên Backend.");
        }

        try
        {
            var fromEmail = !string.IsNullOrWhiteSpace(_settings.FromEmail)
                ? _settings.FromEmail.Trim()
                : _settings.Username.Trim();

            var fromName = !string.IsNullOrWhiteSpace(_settings.FromName)
                ? _settings.FromName.Trim()
                : "SmartLocker";

            var appPassword = _settings.Password.Replace(" ", "");

            var email = new MimeMessage();
            email.From.Add(new MailboxAddress(fromName, fromEmail));
            email.To.Add(MailboxAddress.Parse(destination));
            email.Subject = "[SmartLocker] Mã xác thực OTP của bạn";

            email.Body = new BodyBuilder
            {
                TextBody = $"Mã xác thực OTP của bạn là: {code}. Mã có hiệu lực trong 5 phút.",
                HtmlBody = BuildHtmlTemplate(code)
            }.ToMessageBody();

            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(_settings.Host, _settings.Port, MailKit.Security.SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(_settings.Username.Trim(), appPassword, ct);
            await smtp.SendAsync(email, ct);
            await smtp.DisconnectAsync(true, ct);

            _logger.LogInformation("✅ Đã gửi OTP thành công tới {Destination}", destination);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ Lỗi khi gửi OTP tới {Destination}", destination);
            throw;
        }
    }

    public async Task SendWelcomeAsync(string email, string fullName, CancellationToken ct = default)
    {
        // Có thể mở rộng sau, hiện tại chỉ log
        _logger.LogInformation("🎉 User mới đăng ký: {Email} - {FullName}", email, fullName);
        await Task.CompletedTask;
    }

    private static string BuildHtmlTemplate(string code)
    {
        return $@"
        <html><body style='font-family: Arial; max-width: 480px; margin: 0 auto; padding: 20px;'>
            <div style='background: linear-gradient(135deg, #2563eb, #004ac6); padding: 32px; text-align: center; border-radius: 16px 16px 0 0;'>
                <img src='https://www.smartlocker.id.vn/logo.png' alt='SmartLocker' width='48' height='48' style='display: block; margin: 0 auto 10px; border-radius: 12px; border: 1.5px solid rgba(255,255,255,0.45); box-shadow: 0 4px 12px rgba(15,23,42,0.22);' />
                <h1 style='color: white; margin: 0;'>SmartLocker</h1>
                <p style='color: rgba(255,255,255,0.85); margin: 8px 0 0;'>Mã xác thực OTP</p>
            </div>
            <div style='padding: 32px; background: #f8f9ff; border-radius: 0 0 16px 16px; text-align: center;'>
                <p style='color: #0b1c30;'>Mã OTP của bạn là:</p>
                <div style='font-size: 36px; font-weight: bold; letter-spacing: 8px; color: #004ac6; margin: 16px 0; padding: 16px; background: white; border-radius: 8px; border: 2px dashed #2563eb;'>{code}</div>
                <p style='color: #434655; font-size: 14px;'>Mã có hiệu lực trong <strong>5 phút</strong>. Không chia sẻ mã này với bất kỳ ai.</p>
            </div>
        </body></html>";
    }
}
