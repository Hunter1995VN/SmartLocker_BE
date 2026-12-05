using System.Net;
using System.Text;
using Application.Interfaces;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Infrastructure.Services;

/// <summary>
/// Sends structured, branded English emails for SmartLocker lost-item support tickets.
/// Never throws on SMTP misconfiguration or delivery error so support actions remain non-blocking.
/// </summary>
public class EmailLostItemNotifier(
    IOptionsSnapshot<SmtpSettings> options,
    ILogger<EmailLostItemNotifier> logger) : ILostItemEmailNotifier
{
    private const string SupportBaseUrl = "https://www.smartlocker.id.vn";

    public sealed record LostItemEmailContent(string Subject, string TextBody, string HtmlBody);

    public Task<bool> SendReportReceivedAsync(LostItemEmailPayload payload, CancellationToken ct = default)
        => SendRenderedAsync(payload.RecipientEmail, BuildReceivedEmail(payload), payload.ReportId, "RECEIVED", ct);

    public Task<bool> SendReportResolvedAsync(LostItemEmailPayload payload, CancellationToken ct = default)
        => SendRenderedAsync(payload.RecipientEmail, BuildResolvedEmail(payload), payload.ReportId, payload.Status, ct);

    private async Task<bool> SendRenderedAsync(
        string recipientEmail,
        LostItemEmailContent content,
        Guid reportId,
        string stage,
        CancellationToken ct)
    {
        var to = (recipientEmail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(to)
            || to.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase)
            || !MailboxAddress.TryParse(to, out var recipient))
        {
            return false;
        }

        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.Username)
            || string.IsNullOrWhiteSpace(settings.Password)
            || settings.Username == "REPLACE_ME"
            || settings.Password == "your-app-password")
        {
            logger.LogWarning("SMTP is not configured; skipped lost-item {Stage} email for report {ReportId}.", stage, reportId);
            return false;
        }

        try
        {
            var fromEmail = string.IsNullOrWhiteSpace(settings.FromEmail) ? settings.Username.Trim() : settings.FromEmail.Trim();
            var fromName = string.IsNullOrWhiteSpace(settings.FromName) ? "SmartLocker" : settings.FromName.Trim();

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(fromName, fromEmail));
            message.To.Add(recipient);
            message.Subject = content.Subject;
            message.Body = new BodyBuilder
            {
                TextBody = content.TextBody,
                HtmlBody = content.HtmlBody
            }.ToMessageBody();

            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(settings.Host, settings.Port, MailKit.Security.SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(settings.Username.Trim(), settings.Password.Replace(" ", string.Empty), ct);
            await smtp.SendAsync(message, ct);
            await smtp.DisconnectAsync(true, ct);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send lost-item {Stage} email for report {ReportId}.", stage, reportId);
            return false;
        }
    }

    public static LostItemEmailContent BuildReceivedEmail(LostItemEmailPayload p)
    {
        var refCode = FormatRefCode(p.ReportId);
        var bookingCode = DisplayOrFallback(p.BookingCode, "N/A");
        var station = DisplayOrFallback(p.StationName, "SmartLocker Station");
        var timeText = FormatVietnamTime(p.OccurredAtUtc);
        var name = DisplayOrFallback(p.RecipientName, "Valued Customer");
        var actionUrl = BookingTargetUrl(p.BookingId);
        var holdNote = p.LockerHoldApplied
            ? "Temporary inspection hold placed on the locker"
            : "Assigned to station staff for inspection";

        var subject = $"[SmartLocker] Lost Item Report Received – #{bookingCode}";

        var nextSteps = new[]
        {
            $"Our station operations team at {station} has received your report and will inspect the locker compartment and lost-and-found area.",
            "As soon as the inspection is completed, you will receive an official email with the findings and handover instructions (if found).",
            "You can also check live status updates anytime under My Bookings → Support."
        };

        var rows = BuildSummaryRows(refCode, bookingCode, station, p.LockerCode, "Under Station Inspection", "Submitted At", timeText, holdNote);

        var text =
            $"SmartLocker — Lost & Found Confirmation\n\n" +
            $"Hello {name},\n\n" +
            $"We have received your lost-item support report and logged it into our station operations queue for inspection.\n\n" +
            $"Report Summary:\n" +
            $"- Report Reference: {refCode}\n" +
            $"- Booking Code: #{bookingCode}\n" +
            $"- Station: {station}\n" +
            (string.IsNullOrWhiteSpace(p.LockerCode) ? "" : $"- Locker Compartment: {p.LockerCode}\n") +
            $"- Status: Under Station Inspection\n" +
            $"- Locker Inspection: {holdNote}\n" +
            $"- Submitted At: {timeText}\n\n" +
            $"Reported Item Description:\n{p.Description}\n\n" +
            $"What Happens Next:\n" +
            string.Join("\n", nextSteps.Select((s, idx) => $"{idx + 1}. {s}")) + "\n\n" +
            $"Track your request: {actionUrl}\n\n" +
            $"Need urgent assistance? Contact SmartLocker 24/7 Support at support@smartlocker.vn or hotline 1900 1234.";

        var html = BuildBrandedHtml(
            headerSubtitle: "Lost & Found Confirmation",
            badgeLabel: "REPORT RECEIVED · UNDER INSPECTION",
            badgeBg: "#fef3c7",
            badgeColor: "#92400e",
            badgeBorder: "#fcd34d",
            headline: "We Have Received Your Lost Item Report",
            greetingName: name,
            introParagraph: $"Thank you for reaching out to SmartLocker Support. Your report has been registered under reference <strong>{WebUtility.HtmlEncode(refCode)}</strong> and assigned to our operations team at <strong>{WebUtility.HtmlEncode(station)}</strong> for inspection.",
            summaryRows: rows,
            highlightLabel: "Reported Item Description",
            highlightContent: p.Description,
            highlightBg: "#f8fafc",
            highlightBorder: "#2563eb",
            highlightLabelColor: "#1e40af",
            secondaryNoteLabel: null,
            secondaryNoteContent: null,
            nextStepsTitle: "What Happens Next",
            nextSteps: nextSteps,
            ctaLabel: "Track Support Request",
            ctaUrl: actionUrl);

        return new LostItemEmailContent(subject, text, html);
    }

    public static LostItemEmailContent BuildResolvedEmail(LostItemEmailPayload p)
    {
        var refCode = FormatRefCode(p.ReportId);
        var bookingCode = DisplayOrFallback(p.BookingCode, "N/A");
        var station = DisplayOrFallback(p.StationName, "SmartLocker Station");
        var timeText = FormatVietnamTime(p.OccurredAtUtc);
        var name = DisplayOrFallback(p.RecipientName, "Valued Customer");
        var actionUrl = BookingTargetUrl(p.BookingId);
        var staffNote = DisplayOrFallback(p.StaffResponse, "Station inspection has been completed.");
        var normalized = (p.Status ?? string.Empty).Trim().ToUpperInvariant();

        string subject;
        string badgeLabel;
        string badgeBg;
        string badgeColor;
        string badgeBorder;
        string headline;
        string introParagraph;
        string introPlain;
        string outcomeLabel;
        string noteBg;
        string noteBorder;
        string noteTitleColor;
        string[] nextSteps;

        switch (normalized)
        {
            case "FOUND":
                subject = $"[SmartLocker] Good News! Your Lost Item Was Found – #{bookingCode}";
                badgeLabel = "ITEM FOUND · READY FOR PICKUP";
                badgeBg = "#ecfdf5";
                badgeColor = "#065f46";
                badgeBorder = "#6ee7b7";
                headline = "Good News — Your Lost Item Has Been Found";
                introPlain = $"Our station team at {station} has inspected the compartment and located an item matching your report for booking #{bookingCode}.";
                introParagraph = $"Our station team at <strong>{WebUtility.HtmlEncode(station)}</strong> has completed the inspection and located an item matching your report for booking <strong style=\"font-family: monospace;\">#{WebUtility.HtmlEncode(bookingCode)}</strong>.";
                outcomeLabel = "Found at Station";
                noteBg = "#ecfdf5";
                noteBorder = "#10b981";
                noteTitleColor = "#065f46";
                nextSteps =
                [
                    $"Visit {station} or contact our support desk to arrange item collection.",
                    $"Please present your booking code #{bookingCode}, report reference {refCode}, and a valid photo ID for ownership verification.",
                    "Once handed over, our staff will update your request status to Returned."
                ];
                break;

            case "RETURNED":
                subject = $"[SmartLocker] Lost Item Handover Confirmed – #{bookingCode}";
                badgeLabel = "RETURNED · CASE CLOSED";
                badgeBg = "#eff6ff";
                badgeColor = "#1e40af";
                badgeBorder = "#93c5fd";
                headline = "Lost Item Handover Completed";
                introPlain = $"This message confirms that your recovered item from {station} (booking #{bookingCode}) has been handed back to you and this support ticket is now closed.";
                introParagraph = $"This message confirms that your recovered item from <strong>{WebUtility.HtmlEncode(station)}</strong> for booking <strong style=\"font-family: monospace;\">#{WebUtility.HtmlEncode(bookingCode)}</strong> has been successfully returned to you.";
                outcomeLabel = "Returned to Customer";
                noteBg = "#eff6ff";
                noteBorder = "#2563eb";
                noteTitleColor = "#1e3a8a";
                nextSteps =
                [
                    $"Please retain this email as confirmation of your item handover for booking #{bookingCode}.",
                    $"If any follow-up assistance is needed, reply or contact support@smartlocker.vn with reference {refCode}."
                ];
                break;

            default:
                subject = $"[SmartLocker] Lost Item Inspection Update – #{bookingCode}";
                badgeLabel = "INSPECTION COMPLETED · NOT FOUND";
                badgeBg = "#f1f5f9";
                badgeColor = "#334155";
                badgeBorder = "#cbd5e1";
                headline = "Station Inspection Completed — Item Not Located";
                introPlain = $"Our station team has completed a thorough inspection at {station} for booking #{bookingCode}, and unfortunately no matching item was found in the locker or nearby kiosk area.";
                introParagraph = $"Our station team has completed a thorough inspection at <strong>{WebUtility.HtmlEncode(station)}</strong> for booking <strong style=\"font-family: monospace;\">#{WebUtility.HtmlEncode(bookingCode)}</strong>. Unfortunately, no matching item was found inside the locker or immediate kiosk area.";
                outcomeLabel = "Not Found During Inspection";
                noteBg = "#f8fafc";
                noteBorder = "#64748b";
                noteTitleColor = "#334155";
                nextSteps =
                [
                    "Please check other luggage compartments, pockets, or places visited shortly after checkout.",
                    "Review the station staff inspection notes below for exact verification details.",
                    $"If you recall additional details (color, brand, distinguishing marks), contact support@smartlocker.vn with reference {refCode} for further review."
                ];
                break;
        }

        var rows = BuildSummaryRows(refCode, bookingCode, station, p.LockerCode, outcomeLabel, "Updated At", timeText, null);

        var text =
            $"SmartLocker — Lost & Found Update\n\n" +
            $"Hello {name},\n\n" +
            $"{introPlain}\n\n" +
            $"Inspection Summary:\n" +
            $"- Report Reference: {refCode}\n" +
            $"- Booking Code: #{bookingCode}\n" +
            $"- Station: {station}\n" +
            (string.IsNullOrWhiteSpace(p.LockerCode) ? "" : $"- Locker Compartment: {p.LockerCode}\n") +
            $"- Inspection Outcome: {outcomeLabel}\n" +
            $"- Updated At: {timeText}\n\n" +
            $"Official Staff Response:\n{staffNote}\n\n" +
            $"Original Item Description:\n{p.Description}\n\n" +
            $"Next Steps:\n" +
            string.Join("\n", nextSteps.Select((s, idx) => $"{idx + 1}. {s}")) + "\n\n" +
            $"View booking & support details: {actionUrl}\n\n" +
            $"Need assistance? Contact SmartLocker 24/7 Support at support@smartlocker.vn or hotline 1900 1234.";

        var html = BuildBrandedHtml(
            headerSubtitle: "Lost & Found Resolution",
            badgeLabel: badgeLabel,
            badgeBg: badgeBg,
            badgeColor: badgeColor,
            badgeBorder: badgeBorder,
            headline: headline,
            greetingName: name,
            introParagraph: introParagraph,
            summaryRows: rows,
            highlightLabel: "Official Staff Response",
            highlightContent: staffNote,
            highlightBg: noteBg,
            highlightBorder: noteBorder,
            highlightLabelColor: noteTitleColor,
            secondaryNoteLabel: "Your Original Item Report",
            secondaryNoteContent: p.Description,
            nextStepsTitle: "Recommended Next Steps",
            nextSteps: nextSteps,
            ctaLabel: "View Booking & Support Details",
            ctaUrl: actionUrl);

        return new LostItemEmailContent(subject, text, html);
    }

    private static List<(string Label, string Value, bool Mono)> BuildSummaryRows(
        string refCode,
        string bookingCode,
        string station,
        string? lockerCode,
        string statusText,
        string timeFieldLabel,
        string timeText,
        string? lockerHoldNote)
    {
        var rows = new List<(string Label, string Value, bool Mono)>
        {
            ("Report Reference", refCode, true),
            ("Booking Code", $"#{bookingCode}", true),
            ("Station", station, false),
        };
        if (!string.IsNullOrWhiteSpace(lockerCode))
            rows.Add(("Locker Compartment", lockerCode.Trim(), true));
        rows.Add(("Status", statusText, false));
        if (!string.IsNullOrWhiteSpace(lockerHoldNote))
            rows.Add(("Locker Inspection", lockerHoldNote, false));
        rows.Add((timeFieldLabel, timeText, false));
        return rows;
    }

    private static string BuildBrandedHtml(
        string headerSubtitle,
        string badgeLabel,
        string badgeBg,
        string badgeColor,
        string badgeBorder,
        string headline,
        string greetingName,
        string introParagraph,
        List<(string Label, string Value, bool Mono)> summaryRows,
        string highlightLabel,
        string highlightContent,
        string highlightBg,
        string highlightBorder,
        string highlightLabelColor,
        string? secondaryNoteLabel,
        string? secondaryNoteContent,
        string nextStepsTitle,
        string[] nextSteps,
        string ctaLabel,
        string ctaUrl)
    {
        var rowsHtml = new StringBuilder();
        for (var i = 0; i < summaryRows.Count; i++)
        {
            var (label, value, mono) = summaryRows[i];
            var borderBottom = i < summaryRows.Count - 1 ? "border-bottom: 1px solid #e2e8f0;" : string.Empty;
            var fontStyle = mono ? "font-family: 'Courier New', monospace; font-weight: 700;" : "font-weight: 600;";
            rowsHtml.Append($@"
      <tr>
        <td style=""padding: 10px 12px; color: #64748b; font-size: 13px; {borderBottom}"">{WebUtility.HtmlEncode(label)}</td>
        <td style=""padding: 10px 12px; color: #0f172a; font-size: 13px; {fontStyle} text-align: right; {borderBottom}"">{WebUtility.HtmlEncode(value)}</td>
      </tr>");
        }

        var secondaryBlock = !string.IsNullOrWhiteSpace(secondaryNoteLabel) && !string.IsNullOrWhiteSpace(secondaryNoteContent)
            ? $@"
    <div style=""background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 10px; padding: 12px 14px; margin-bottom: 18px;"">
      <div style=""font-size: 11px; font-weight: 700; text-transform: uppercase; letter-spacing: 0.6px; color: #64748b; margin-bottom: 4px;"">{WebUtility.HtmlEncode(secondaryNoteLabel)}</div>
      <div style=""color: #475569; font-size: 13px; line-height: 1.55; white-space: pre-line;"">{WebUtility.HtmlEncode(secondaryNoteContent)}</div>
    </div>"
            : string.Empty;

        var stepsHtml = string.Join("", nextSteps.Select(step =>
            $"<li style=\"margin-bottom: 4px;\">{WebUtility.HtmlEncode(step)}</li>"));

        return $@"
<div style=""font-family: 'Segoe UI', Arial, sans-serif; max-width: 580px; margin: 0 auto; background: #f8f9ff; padding: 20px; border-radius: 16px;"">
  <div style=""background: linear-gradient(135deg, #2563eb, #004ac6); padding: 28px 24px; text-align: center; border-radius: 16px 16px 0 0;"">
    <img src=""https://www.smartlocker.id.vn/logo.png"" alt=""SmartLocker"" width=""48"" height=""48"" style=""display: block; margin: 0 auto 10px; border-radius: 12px; border: 1.5px solid rgba(255,255,255,0.45); box-shadow: 0 4px 12px rgba(15,23,42,0.22);"" />
    <h1 style=""color: #ffffff; margin: 0; font-size: 24px; letter-spacing: -0.3px;"">SmartLocker</h1>
    <p style=""color: rgba(255,255,255,0.9); margin: 6px 0 0; font-size: 13px; font-weight: 600;"">{WebUtility.HtmlEncode(headerSubtitle)}</p>
  </div>
  <div style=""background: #ffffff; border: 1px solid #e2e8f0; border-top: none; border-radius: 0 0 16px 16px; padding: 26px 24px;"">
    <div style=""margin-bottom: 14px;"">
      <span style=""display: inline-block; background: {badgeBg}; color: {badgeColor}; border: 1px solid {badgeBorder}; border-radius: 999px; padding: 4px 12px; font-size: 11px; font-weight: 700; letter-spacing: 0.6px;"">{WebUtility.HtmlEncode(badgeLabel)}</span>
    </div>
    <h2 style=""margin: 0 0 10px; color: #0b1c30; font-size: 19px; line-height: 1.35;"">{WebUtility.HtmlEncode(headline)}</h2>
    <p style=""margin: 0 0 10px; color: #334155; font-size: 14px; line-height: 1.6;"">Hello {WebUtility.HtmlEncode(greetingName)},</p>
    <p style=""margin: 0 0 18px; color: #334155; font-size: 14px; line-height: 1.6;"">{introParagraph}</p>

    <table style=""width: 100%; border-collapse: collapse; margin-bottom: 18px; border: 1px solid #e2e8f0; border-radius: 10px;"">
      {rowsHtml}
    </table>

    <div style=""background: {highlightBg}; border-left: 3px solid {highlightBorder}; border-radius: 8px; padding: 14px 16px; margin-bottom: 16px;"">
      <div style=""font-size: 12px; font-weight: 700; text-transform: uppercase; letter-spacing: 0.6px; color: {highlightLabelColor}; margin-bottom: 6px;"">{WebUtility.HtmlEncode(highlightLabel)}</div>
      <div style=""color: #0f172a; font-size: 13px; line-height: 1.6; white-space: pre-line;"">{WebUtility.HtmlEncode(highlightContent)}</div>
    </div>

    {secondaryBlock}

    <div style=""background: #eff6ff; border-radius: 10px; padding: 14px 16px; margin-bottom: 20px;"">
      <div style=""font-size: 13px; font-weight: 700; color: #1e3a8a; margin-bottom: 6px;"">{WebUtility.HtmlEncode(nextStepsTitle)}</div>
      <ol style=""margin: 0; padding-left: 18px; color: #1e293b; font-size: 13px; line-height: 1.6;"">
        {stepsHtml}
      </ol>
    </div>

    <div style=""margin-bottom: 20px;"">
      <a href=""{WebUtility.HtmlEncode(ctaUrl)}"" style=""display: inline-block; background: #2563eb; color: #ffffff; text-decoration: none; font-weight: 700; font-size: 13px; padding: 11px 20px; border-radius: 10px;"">{WebUtility.HtmlEncode(ctaLabel)}</a>
    </div>

    <p style=""margin: 0; color: #64748b; font-size: 12px; line-height: 1.5;"">
      Need assistance? Contact SmartLocker 24/7 Support at support@smartlocker.vn or call our hotline 1900 1234.
    </p>
    <hr style=""border: none; border-top: 1px solid #e2e8f0; margin: 18px 0 12px;"" />
    <p style=""margin: 0; color: #94a3b8; font-size: 11px; text-align: center;"">&copy; 2026 SmartLocker. Smart Luggage Storage Network.</p>
  </div>
</div>";
    }

    private static string FormatRefCode(Guid reportId)
        => "LF-" + reportId.ToString("N")[..8].ToUpperInvariant();

    private static string DisplayOrFallback(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string BookingTargetUrl(Guid bookingId)
        => bookingId == Guid.Empty
            ? $"{SupportBaseUrl}/my-bookings"
            : $"{SupportBaseUrl}/booking-detail?bookingId={bookingId}";

    private static string FormatVietnamTime(DateTime utcTime)
    {
        var vietnam = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), VietnamTimeZone());
        return $"{vietnam:HH:mm dd/MM/yyyy} (GMT+7)";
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
