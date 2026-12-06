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
            email.Subject = "[SmartLocker] Your OTP Verification Code";

            var bodyBuilder = new BodyBuilder
            {
                TextBody = $"Your SmartLocker OTP verification code is: {code}. This code is valid for 5 minutes. Do not share it with anyone.",
                HtmlBody = BuildHtmlTemplate(code)
            };
            EmailBrandHelper.AttachLogo(bodyBuilder);
            email.Body = bodyBuilder.ToMessageBody();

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
                {EmailBrandHelper.LogoImgHtml}
                <h1 style='color: white; margin: 0;'>SmartLocker</h1>
                <p style='color: rgba(255,255,255,0.85); margin: 8px 0 0;'>OTP Verification Code</p>
            </div>
            <div style='padding: 32px; background: #f8f9ff; border-radius: 0 0 16px 16px; text-align: center;'>
                <p style='color: #0b1c30;'>Your OTP code is:</p>
                <div style='font-size: 36px; font-weight: bold; letter-spacing: 8px; color: #004ac6; margin: 16px 0; padding: 16px; background: white; border-radius: 8px; border: 2px dashed #2563eb;'>{code}</div>
                <p style='color: #434655; font-size: 14px;'>This code is valid for <strong>5 minutes</strong>. Do not share this code with anyone.</p>
            </div>
        </body></html>";
    }
}
