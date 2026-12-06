using System.Net.Mail;
using System.Security.Cryptography;
using Application.DTOs.Booking;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace API.Controllers;

[Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("kiosk")]
[ApiController, Route("api/kiosk/walk-in")]
public class WalkInController(ISmartLockerDbContext db, IBookingService bookings) : ControllerBase
{
    public record CreateRequest(Guid StationId, string Size, int Hours, string? Email = null, string? Phone = null);
    public record SessionRequest(string Secret);
    public record CancelRequest(string Secret, string? Reason);

    private static bool TryNormalizeEmail(string? raw, out string email)
    {
        email = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length is < 5 or > 254 || !trimmed.Contains('@') || !trimmed.Contains('.'))
            return false;
        if (trimmed.EndsWith("@guest.invalid", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!MailAddress.TryCreate(trimmed, out var parsed) || !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
            return false;
        email = trimmed;
        return true;
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateRequest request)
    {
        var rawContact = !string.IsNullOrWhiteSpace(request.Email) ? request.Email : request.Phone;
        if (request.StationId == Guid.Empty || request.Size is not ("S" or "M" or "L") || request.Hours is < 1 or > 72
            || !TryNormalizeEmail(rawContact, out var contactEmail))
            return BadRequest(new { message = "Chọn kích cỡ, 1–72 giờ và địa chỉ email hợp lệ để nhận mã PIN mở tủ." });
        if (!await db.Stations.AnyAsync(s => s.Id == request.StationId && s.Status == StationStatus.ACTIVE))
            return BadRequest(new { message = "Trạm không tồn tại hoặc hiện không hoạt động." });
        var size = Enum.Parse<LockerSize>(request.Size);
        var start = DateTime.UtcNow;
        var end = start.AddHours(request.Hours);
        if (await LockerAvailability.CountAsync(db, request.StationId, size, start, end, start) <= 0)
            return BadRequest(new { message = "Chưa có ô tủ phù hợp hoặc toàn bộ ô cỡ này đã được đặt trước. Vui lòng chọn cỡ khác hoặc liên hệ nhân viên." });
        // A guest is a distinct principal. Keep synthetic unique email on Users to avoid unique-index collisions,
        // and store the verified delivery email in AuditLogs for UserAlertService.
        var guestId = Guid.NewGuid();
        var guest = new User { Id = guestId, FullName = "Khách tại kiosk", Email = guestId.ToString("N") + "@guest.invalid",
            Phone = "G" + guestId.ToString("N")[..18], PasswordHash = BCrypt.Net.BCrypt.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))),
            Role = UserRole.TRAVELER, Status = UserStatus.ACTIVE };
        db.Users.Add(guest);
        db.AuditLogs.Add(new AuditLog
        {
            UserId = guestId,
            UserEmail = contactEmail,
            UserRole = "TRAVELER",
            Action = "WALKIN_CONTACT_EMAIL",
            TargetEntity = "User",
            TargetId = guestId.ToString(),
            Details = $"Walk-in delivery email for station {request.StationId}",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var result = await bookings.CreateBookingAsync(guestId, new CreateBookingRequest {
            StationId = request.StationId, Size = request.Size, StartAt = start, EndAt = end,
             });
        if (!result.Success || result.Data == null)
        {
            // Compensate only the newly-created guest if the booking transaction rolled back.
            if (db.Database.IsRelational())
            {
                await db.AuditLogs.Where(a => a.UserId == guestId && a.Action == "WALKIN_CONTACT_EMAIL").ExecuteDeleteAsync();
                await db.Users.Where(u => u.Id == guestId && !db.Bookings.Any(b => b.UserId == guestId)).ExecuteDeleteAsync();
            }
            return BadRequest(new { message = result.Message });
        }
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var storedContact = contactEmail.Length > 30 ? contactEmail[..30] : contactEmail;
        var session = new WalkInSession { Id = Guid.NewGuid(), BookingId = result.Data.BookingId,
            SecretHash = OnlineTicket.HashPin(secret), ContactPhone = storedContact, ExpiresAt = start.AddMinutes(45) };
        try
        {
            db.WalkInSessions.Add(session);
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Compensate the just-committed booking so a failed WalkInSession never locks a compartment for 15 minutes.
            try
            {
                await bookings.CancelBookingAsync(guestId, result.Data.BookingId,
                    new CancelBookingRequest { Reason = "Rollback tự động do lỗi khởi tạo phiên Walk-in" });
            }
            catch { /* Best-effort release; background expiry job handles any remaining hold. */ }
            return StatusCode(500, new
            {
                message = "Không thể khởi tạo phiên thanh toán tại Kiosk. Đơn giữ chỗ đã được hủy tự động, vui lòng thử lại.",
                errors = new[] { ex.InnerException?.Message ?? ex.Message }
            });
        }
        Response.Headers.CacheControl = "no-store";
        return Ok(new { session.Id, secret, session.ExpiresAt, payment = result.Data });
    }

    [HttpPost("{id:guid}/status")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("kiosk-read")]
    public async Task<IActionResult> Status(Guid id, SessionRequest request)
    {
        if (string.IsNullOrEmpty(request.Secret) || request.Secret.Length != 64) return NotFound();
        var hash = OnlineTicket.HashPin(request.Secret);
        var session = await db.WalkInSessions.Include(x => x.Booking)
            .FirstOrDefaultAsync(x => x.Id == id && x.SecretHash == hash && x.ExpiresAt > DateTime.UtcNow);
        if (session == null) return NotFound();
        // Provider reconciliation is delegated to the existing verified payment service.
        var result = await bookings.GetBookingByIdAsync(session.Booking.UserId, session.BookingId);
        if (!result.Success || result.Data == null) return BadRequest(new { message = result.Message });
        Response.Headers.CacheControl = "no-store";
        return Ok(new { result.Data.Id, result.Data.BookingCode, result.Data.Status, result.Data.AccessCode, result.Data.QrPayload });
    }

    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, CancelRequest request)
    {
        if (string.IsNullOrEmpty(request.Secret) || request.Secret.Length != 64 || request.Reason?.Length > 500) return BadRequest();
        var hash = OnlineTicket.HashPin(request.Secret);
        var session = await db.WalkInSessions.Include(x => x.Booking)
            .FirstOrDefaultAsync(x => x.Id == id && x.SecretHash == hash && x.ExpiresAt > DateTime.UtcNow);
        if (session == null) return NotFound();
        var current = await bookings.GetBookingByIdAsync(session.Booking.UserId, session.BookingId);
        if (!current.Success || current.Data == null) return BadRequest(new { message = current.Message });
        if (current.Data.Status != "PENDING_PAYMENT" || await db.Payments.AnyAsync(p => p.BookingId == session.BookingId && p.Status == PaymentStatus.PAID))
            return Conflict(new { message = "Chỉ hủy tại đây khi đơn chưa thanh toán. Vui lòng liên hệ nhân viên nếu đã chuyển tiền." });
        var result = await bookings.CancelBookingAsync(session.Booking.UserId, session.BookingId,
            new CancelBookingRequest { Reason = request.Reason?.Trim() ?? "Khách hủy đơn Walk-in chưa thanh toán tại Kiosk" });
        if (!result.Success) return BadRequest(new { message = result.Message });
        session.ExpiresAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return Ok(new { status = result.Data?.Status });
    }
}
