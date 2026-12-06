using System.Security.Claims;
using Domain.Entities;
using Domain.Enums;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace API.Controllers.Admin;

[ApiController, Authorize(Roles = "ADMIN,STAFF"), Route("api/admin/traveler-support")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class TravelerSupportAdminController(
    ISmartLockerDbContext db,
    ILostItemEmailNotifier? lostItemEmailNotifier = null,
    ILockerNotificationService? lockerNotifications = null) : ControllerBase
{
    private sealed record ResolveOutcome(string Status, Guid OwnerUserId, LostItemEmailPayload? EmailPayload);
    [HttpGet("lost-items")]
    public async Task<IActionResult> LostItems() => Ok(await db.LostItemReports.OrderByDescending(x => x.CreatedAt).Take(100)
        .Select(x => new
        {
            x.Id,
            x.BookingId,
            x.Booking.BookingCode,
            x.Booking.StationId,
            stationName = x.Booking.Station != null ? x.Booking.Station.Name : null,
            x.Booking.LockerId,
            lockerCode = x.Booking.Locker != null ? x.Booking.Locker.LockerCode : null,
            x.Description,
            x.Photo,
            x.Status,
            x.StaffResponse,
            x.CreatedAt
        }).ToListAsync());
    public record ResolveRequest(string Status, string Response);
    [HttpPost("lost-items/{id:guid}")]
    public async Task<IActionResult> Resolve(Guid id, ResolveRequest request)
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (db.Database.IsRelational() && db is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            var outcome = await ResolveCore(id, request);
            if (outcome is OkObjectResult && transaction != null) await transaction.CommitAsync();
            return outcome;
        });

        if (result is not OkObjectResult { Value: ResolveOutcome resolved }) return result;

        if (lostItemEmailNotifier != null && resolved.EmailPayload != null)
        {
            try { await lostItemEmailNotifier.SendReportResolvedAsync(resolved.EmailPayload, HttpContext?.RequestAborted ?? default); } catch { }
        }
        if (lockerNotifications != null && resolved.OwnerUserId != Guid.Empty)
        {
            try { await lockerNotifications.NotifyUserNotificationsChangedAsync(resolved.OwnerUserId, HttpContext?.RequestAborted ?? default); } catch { }
            try { await lockerNotifications.NotifyOpsNotificationsChangedAsync(HttpContext?.RequestAborted ?? default); } catch { }
        }

        return Ok(new { resolved.Status });
    }

    private async Task<IActionResult> ResolveCore(Guid id, ResolveRequest request)
    {
        if (!Guid.TryParse(User.FindFirstValue("uid") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        if (request.Status is not ("FOUND" or "NOT_FOUND" or "RETURNED") || string.IsNullOrWhiteSpace(request.Response) || request.Response.Length > 2000)
            return BadRequest(new { message = "Cần kết quả kiểm tra và phản hồi tối đa 2000 ký tự." });
        var report = await db.LostItemReports.Include(x => x.Booking).ThenInclude(b => b.Locker).FirstOrDefaultAsync(x => x.Id == id);
        if (report == null) return NotFound();
        var trimmedResponse = request.Response.Trim();
        if (report.Status == request.Status && report.StaffResponse == trimmedResponse) return Ok(new ResolveOutcome(report.Status, Guid.Empty, null));
        if (report.Status == "RETURNED") return Conflict(new { message = "Yêu cầu đã hoàn tất bàn giao đồ cho khách." });
        if (request.Status == "RETURNED" && report.Status != "FOUND") return Conflict(new { message = "Cần xác nhận đã tìm thấy trước khi bàn giao đồ." });
        report.Status = request.Status; report.StaffResponse = trimmedResponse;
        var locker = report.Booking.Locker;
        if (locker?.BusinessStatus == LockerBusinessStatus.BLOCKED && locker.Notes == "Lost item inspection: " + id
            && locker.HealthStatus == LockerHealthStatus.HEALTHY
            && !await db.Bookings.AnyAsync(b => b.Id != report.BookingId && b.LockerId == locker.Id
                && (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)))
        { locker.BusinessStatus = LockerBusinessStatus.AVAILABLE; locker.Notes = null; }
        db.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            UserId = report.Booking.UserId,
            BookingId = report.BookingId,
            Channel = "PUSH",
            NotificationType = "LOST_ITEM_RESOLVED",
            Title = "Phản hồi yêu cầu tìm đồ",
            Body = request.Status + ": " + trimmedResponse,
            DeepLink = $"/booking-detail?bookingId={report.BookingId}",
            CreatedAt = DateTime.UtcNow
        });
        var incidentCode = "LF-" + report.Id.ToString("N")[..20];
        var incident = await db.SecurityIncidents.FirstOrDefaultAsync(x => x.BookingId == report.BookingId && x.IncidentCode == incidentCode);
        if (incident != null)
        {
            incident.Status = IncidentStatus.RESOLVED;
            incident.ResolvedByUserId = userId;
            incident.ResolvedAt = DateTime.UtcNow;
            incident.ResolutionNote = trimmedResponse[..Math.Min(trimmedResponse.Length, 1000)];
        }
        db.AuditLogs.Add(new AuditLog { UserId = userId, Action = "LOST_ITEM_RESPONSE", TargetEntity = "LostItemReport", TargetId = id.ToString(), Details = request.Status + ": " + request.Response });
        await db.SaveChangesAsync();

        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == report.Booking.UserId && u.DeletedAt == null)
            .Select(u => new { u.Email, u.FullName })
            .FirstOrDefaultAsync();
        LostItemEmailPayload? emailPayload = null;
        if (owner != null && !string.IsNullOrWhiteSpace(owner.Email))
        {
            var stationName = await db.Stations.AsNoTracking()
                .Where(s => s.Id == report.Booking.StationId)
                .Select(s => s.Name)
                .FirstOrDefaultAsync() ?? "SmartLocker Station";
            emailPayload = new LostItemEmailPayload(
                ReportId: report.Id,
                BookingId: report.BookingId,
                BookingCode: report.Booking.BookingCode,
                RecipientEmail: owner.Email,
                RecipientName: owner.FullName,
                StationName: stationName,
                LockerCode: locker?.LockerCode,
                Description: report.Description,
                Status: report.Status,
                StaffResponse: report.StaffResponse,
                LockerHoldApplied: false,
                OccurredAtUtc: DateTime.UtcNow);
        }

        return Ok(new ResolveOutcome(report.Status, report.Booking.UserId, emailPayload));
    }
    [HttpGet("ratings")]
    public async Task<IActionResult> Ratings() => Ok(await db.StationReviews
        .GroupBy(x => new { x.Booking.StationId, StationName = x.Booking.Station.Name })
        .Select(g => new { stationId = g.Key.StationId, stationName = g.Key.StationName,
            count = g.Count(), average = g.Average(x => x.Stars) }).ToListAsync());
}
