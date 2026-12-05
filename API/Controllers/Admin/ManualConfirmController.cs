using System.Security.Claims;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace API.Controllers.Admin;

[ApiController]
[Route("api/admin/manual-confirm")]
[Authorize(Roles = "ADMIN,STAFF")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ManualConfirmController(
    ISmartLockerDbContext db,
    ILockerNotificationService? notifications = null,
    IUserAlertService? userAlertService = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List() => Ok(await db.Bookings
        .Where(b => b.ManualConfirmPhotoUrl != null && b.Status == BookingStatus.STORED)
        .Select(b => new { b.Id, b.BookingCode, b.StationId, b.LockerId, b.CheckedOutAt }).ToListAsync());

    [HttpGet("{id:guid}/photo")]
    public async Task<IActionResult> Photo(Guid id)
    {
        var name = await db.Bookings.Where(b => b.Id == id).Select(b => b.ManualConfirmPhotoUrl).FirstOrDefaultAsync();
        if (name == null || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)
            || Path.GetFileName(name) != name || Path.GetExtension(name) != ".jpg") return NotFound();
        var path = Path.Combine(AppContext.BaseDirectory, "App_Data", "manual-confirm", name);
        if (!System.IO.File.Exists(path)) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return File(await System.IO.File.ReadAllBytesAsync(path), "image/jpeg");
    }

    public record ManualConfirmApproveRequest(string Reason);

    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, ManualConfirmApproveRequest request) => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        if (db.Database.IsRelational() && db is DbContext tracked) tracked.ChangeTracker.Clear();
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
        var result = await ApproveCore(id, request);
        if (result is OkObjectResult && transaction != null) await transaction.CommitAsync();
        if (result is OkObjectResult)
        {
            var bookingInfo = await db.Bookings
                .AsNoTracking()
                .Include(b => b.Station)
                .Include(b => b.Locker)
                .FirstOrDefaultAsync(b => b.Id == id);

            if (bookingInfo != null && notifications != null && bookingInfo.LockerId.HasValue)
            {
                try { await notifications.NotifyLockerStatusChangedAsync(bookingInfo.StationId, bookingInfo.LockerId.Value); } catch { /* Polling recovers delivery failure after commit. */ }
            }

            if (bookingInfo != null && userAlertService != null)
            {
                var stationName = bookingInfo.Station?.Name ?? "SmartLocker";
                var lockerCode = bookingInfo.Locker?.LockerCode ?? $"Cỡ {bookingInfo.Size}";
                var checkOutVn = DateTime.SpecifyKind(bookingInfo.CheckedOutAt ?? DateTime.UtcNow, DateTimeKind.Utc)
                    .AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");

                await userAlertService.NotifyUserAsync(
                    bookingInfo.UserId,
                    UserAlertCategory.BookingConfirm,
                    "COMPLETED",
                    $"Trả tủ thành công – Ô tủ {lockerCode} ({bookingInfo.BookingCode})",
                    $"Đơn {bookingInfo.BookingCode} tại {stationName} (Ô tủ {lockerCode}) đã được nhân viên xác nhận hoàn tất trả tủ lúc {checkOutVn} (GMT+7). Cảm ơn bạn đã sử dụng SmartLocker!",
                    $"Locker Returned (Staff Confirmed) – #{bookingInfo.BookingCode}",
                    $"Your booking #{bookingInfo.BookingCode} (Locker {lockerCode} at {stationName}) was confirmed completed at {checkOutVn} (GMT+7). Thank you for using SmartLocker!",
                    bookingId: bookingInfo.Id,
                    deepLink: $"/booking-detail?bookingId={bookingInfo.Id}");
            }
        }
        return result;
    });

    private async Task<IActionResult> ApproveCore(Guid id, ManualConfirmApproveRequest request)
    {
        if (!Guid.TryParse(User.FindFirstValue("uid") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            return BadRequest(new { message = "Cần lý do xác nhận, tối đa 500 ký tự." });
        var booking = await db.Bookings.Include(b => b.Locker).Include(b => b.AccessCredential).FirstOrDefaultAsync(b => b.Id == id);
        if (booking == null || booking.Locker == null || booking.Status != BookingStatus.STORED
            || booking.CheckedOutAt == null || string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl))
            return BadRequest(new { message = "Không có yêu cầu đang chờ duyệt." });
        var name = booking.ManualConfirmPhotoUrl;
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)
            || Path.GetFileName(name) != name || Path.GetExtension(name) != ".jpg"
            || !System.IO.File.Exists(Path.Combine(AppContext.BaseDirectory, "App_Data", "manual-confirm", name)))
            return BadRequest(new { message = "Không đọc được ảnh bằng chứng. Chưa thể xác nhận đóng đơn." });
        if (await db.Bookings.AnyAsync(b => b.Id != id && b.LockerId == booking.LockerId
            && (b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)))
            return Conflict(new { message = "Ô tủ đang liên quan đến đơn khác. Cần kiểm tra thực địa trước khi xử lý." });
        booking.Status = BookingStatus.COMPLETED_MANUAL;
        booking.CheckedOutAt = DateTime.UtcNow;
        booking.Locker.BusinessStatus = LockerBusinessStatus.MAINTENANCE;
        booking.Locker.HealthStatus = LockerHealthStatus.MAINTENANCE;
        if (booking.AccessCredential is { } credential)
        {
            credential.IsActive = false;
            credential.RevokedAt = DateTime.UtcNow;
            credential.RevokeReason = "Staff approved sensor exception";
        }
        db.AuditLogs.Add(new AuditLog { UserId = staffId, Action = "MANUAL_CHECKOUT_APPROVED",
            TargetEntity = "Booking", TargetId = id.ToString(), Details = request.Reason.Trim() });
        // The incident remains open until the physical sensor has been repaired.
        await db.SaveChangesAsync();
        return Ok(new { message = "Đã đóng đơn. Ô tủ cần được bảo trì cảm biến." });
    }
}
