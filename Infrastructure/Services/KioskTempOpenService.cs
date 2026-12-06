namespace Infrastructure.Services;

using System.Globalization;
using System.Security.Cryptography;
using Application.DTOs.Common;
using Application.DTOs.Kiosk;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Mở tạm ô tủ giữa chừng (lấy / bỏ thêm đồ rồi đóng lại, đơn vẫn tiếp tục).
/// Không ghi CheckedOutAt nên khi cửa đóng lại DoorEventHandler giữ nguyên đơn ở trạng thái STORED.
/// Số lần mở được đếm từ AuditLogs (Action = KIOSK_TEMP_OPEN), không thay đổi cấu trúc database.
/// </summary>
public sealed class KioskTempOpenService(
    ISmartLockerDbContext db,
    IMqttPublishService mqtt,
    IOfflineTicketService? offlineTickets = null,
    IUserAlertService? alerts = null,
    ILockerNotificationService? notifications = null,
    ILogger<KioskTempOpenService>? logger = null) : IKioskTempOpenService
{
    public const string AuditAction = "KIOSK_TEMP_OPEN";
    private const string Target = "Booking";
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(15);

    public async Task<ApiResponse<KioskTempOpenResponse>> OpenAsync(KioskTempOpenRequest request, CancellationToken ct = default)
    {
        (Guid UserId, Guid BookingId, string BookingCode, string LockerCode, string StationName, DateTime EndAt, int Used)? notice = null;
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            notice = null;
            if (db.Database.IsRelational() && db is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct) : null;
            var (response, info) = await OpenCoreAsync(request, ct);
            if (response.Success && transaction != null) await transaction.CommitAsync(ct);
            if (response.Success) notice = info;
            return response;
        });
        if (!result.Success || result.Data == null || notice is not { } n) return result;

        if (notifications != null)
        {
            try { await notifications.NotifyLockerUnlockedAsync(request.StationId, result.Data.LockerId, result.Data.LockerCode); }
            catch (Exception ex) { logger?.LogWarning("Temp-open unlock notification failed ({ErrorType}).", ex.GetType().Name); }
        }

        if (alerts != null)
        {
            var timeVn = DateTime.UtcNow.AddHours(7).ToString("HH:mm dd/MM/yyyy", CultureInfo.InvariantCulture);
            var endVn = n.EndAt.AddHours(7).ToString("HH:mm dd/MM/yyyy", CultureInfo.InvariantCulture);
            try
            {
                await alerts.NotifyUserAsync(n.UserId, UserAlertCategory.Security, "GENERIC",
                    $"Tủ {n.LockerCode} vừa được mở tạm (đơn {n.BookingCode})",
                    $"Ô tủ {n.LockerCode} tại {n.StationName} vừa được mở tạm lúc {timeVn} (lần {n.Used}/{IKioskTempOpenService.MaxTempOpens}). "
                    + $"Đơn vẫn đang gửi đồ đến {endVn}. Nếu không phải bạn mở, hãy liên hệ hỗ trợ ngay.",
                    $"Locker {n.LockerCode} was opened temporarily (booking #{n.BookingCode})",
                    $"Locker {n.LockerCode} at {n.StationName} was opened temporarily at {timeVn} (Vietnam time), use {n.Used} of {IKioskTempOpenService.MaxTempOpens}. "
                    + $"Your booking stays active until {endVn}. If this was not you, please contact SmartLocker support immediately.",
                    n.BookingId, $"/booking-detail?bookingId={n.BookingId}", ct);
            }
            catch (Exception ex) { logger?.LogWarning(ex, "Temp-open alert failed for booking {BookingId}", n.BookingId); }
        }
        return result;
    }

    private async Task<(ApiResponse<KioskTempOpenResponse> Response, (Guid, Guid, string, string, string, DateTime, int)? Notice)> OpenCoreAsync(
        KioskTempOpenRequest request, CancellationToken ct)
    {
        static ApiResponse<KioskTempOpenResponse> Error(string message) => ApiResponse<KioskTempOpenResponse>.ErrorResponse(message);

        if (request.StationId == Guid.Empty || string.IsNullOrWhiteSpace(request.Payload))
            return (Error("Dữ liệu xác thực không hợp lệ."), null);

        var (booking, rejection) = await FindOwnerBookingAsync(request.StationId, request.CredentialType, request.Payload.Trim(), ct);
        if (booking == null) return (Error(rejection ?? "Không tìm thấy đơn đang gửi đồ tương ứng với mã này."), null);

        var now = DateTime.UtcNow;
        if (booking.Status != BookingStatus.STORED)
            return (Error("Chỉ mở tạm được khi đơn đang gửi đồ. Nếu chưa gửi đồ, hãy chọn Gửi đồ."), null);
        if (LostItemCaseStore.IsReturnBookingCode(booking.BookingCode))
            return (Error("Đơn trả đồ thất lạc không hỗ trợ mở tạm. Vui lòng chọn Lấy đồ."), null);
        if (!string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl))
            return (Error("Đơn đang chờ nhân viên duyệt ảnh. Không mở lại tủ."), null);
        if (booking.CheckedOutAt != null)
            return (Error("Đơn đang trong quá trình lấy đồ. Không thể mở tạm."), null);
        if (booking.IsOverdue || now >= booking.EndAt)
            return (Error("Đơn đã hết giờ thuê. Vui lòng chọn Lấy đồ để thanh toán phụ phí và lấy hành lý."), null);

        var locker = booking.Locker;
        if (locker == null || locker.StationId != request.StationId || locker.BusinessStatus != LockerBusinessStatus.OCCUPIED)
            return (Error("Ô tủ không khớp trạng thái lưu trữ."), null);
        if (locker.DoorState != "CLOSED")
            return (Error("Cửa tủ đang mở hoặc chưa xác định. Vui lòng đóng cửa trước; nếu cảm biến lỗi hãy liên hệ nhân viên."), null);

        var key = booking.Id.ToString();
        var previous = await db.AuditLogs.Where(a => a.Action == AuditAction && a.TargetEntity == Target && a.TargetId == key)
            .Select(a => a.CreatedAt).ToListAsync(ct);
        if (previous.Count >= IKioskTempOpenService.MaxTempOpens)
            return (Error($"Đơn đã dùng hết {IKioskTempOpenService.MaxTempOpens} lần mở tạm. Bạn vẫn có thể chọn Lấy đồ để kết thúc đơn."), null);
        if (previous.Count > 0 && previous.Max() > now - Cooldown)
            return (Error("Vừa gửi lệnh mở tủ. Vui lòng chờ thiết bị phản hồi."), null);

        var device = await db.IoTDevices.FirstOrDefaultAsync(d => d.Id == locker.IoTDeviceId && d.StationId == request.StationId, ct);
        if (device == null)
            return (Error("Ô tủ chưa được ánh xạ thiết bị tại trạm."), null);
        if (device.ConnectivityStatus != "ONLINE" || device.LastSeenAt == null || device.LastSeenAt < now.AddSeconds(-60))
            return (Error("Thiết bị tại ô tủ chưa kết nối. Vui lòng liên hệ nhân viên."), null);

        var commandId = "temp-" + Guid.NewGuid().ToString("N")[..16];
        if (!await mqtt.PublishUnlockCommandAsync(device.DeviceCode, locker.Id, locker.LockerCode, commandId))
            return (Error("Không gửi được lệnh mở tủ. Vui lòng thử lại hoặc liên hệ nhân viên."), null);

        var used = previous.Count + 1;
        var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        booking.KioskSessionHash = OnlineTicket.HashPin(sessionToken);
        booking.KioskSessionExpiresAt = now.Add(SessionLifetime);
        booking.UpdatedAt = now;
        var stationName = await db.Stations.Where(s => s.Id == booking.StationId).Select(s => s.Name).FirstOrDefaultAsync(ct) ?? "SmartLocker";
        db.AuditLogs.Add(new AuditLog
        {
            UserId = booking.UserId,
            UserRole = "CUSTOMER",
            Action = AuditAction,
            TargetEntity = Target,
            TargetId = key,
            Details = $"Đơn {booking.BookingCode} · Mở tạm lần {used}/{IKioskTempOpenService.MaxTempOpens} · Ô {locker.LockerCode} · {stationName} · Lệnh {commandId}",
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);

        var remaining = IKioskTempOpenService.MaxTempOpens - used;
        return (ApiResponse<KioskTempOpenResponse>.SuccessResponse(new KioskTempOpenResponse
        {
            SessionToken = sessionToken,
            BookingId = booking.Id,
            BookingCode = booking.BookingCode,
            LockerId = locker.Id,
            LockerCode = locker.LockerCode,
            LockerSize = locker.Size.ToString(),
            DoorState = locker.DoorState,
            OpenedAt = now,
            EndAt = booking.EndAt,
            UsedCount = used,
            MaxCount = IKioskTempOpenService.MaxTempOpens,
            Message = $"Đã mở tạm ô {locker.LockerCode}. Lấy hoặc bỏ thêm đồ rồi đóng chặt cửa — đơn vẫn tiếp tục. Còn {remaining} lần mở tạm."
        }, "Mở tạm thành công"), (booking.UserId, booking.Id, booking.BookingCode, locker.LockerCode, stationName, booking.EndAt, used));
    }

    public async Task<ApiResponse<KioskTempOpenStatusResponse>> GetStatusAsync(KioskTempOpenStatusRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(request.SessionToken) || request.SessionToken.Length != 64)
            return ApiResponse<KioskTempOpenStatusResponse>.ErrorResponse("Phiên kiosk không hợp lệ.");
        var hash = OnlineTicket.HashPin(request.SessionToken);
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Locker)
            .FirstOrDefaultAsync(b => b.Id == request.BookingId && b.StationId == request.StationId
                && b.KioskSessionHash == hash && b.KioskSessionExpiresAt > DateTime.UtcNow, ct);
        if (booking?.Locker == null)
            return ApiResponse<KioskTempOpenStatusResponse>.ErrorResponse("Phiên kiosk không hợp lệ hoặc đã hết hạn.");

        var key = booking.Id.ToString();
        var openedAt = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditAction && a.TargetEntity == Target && a.TargetId == key)
            .OrderByDescending(a => a.Id).Select(a => (DateTime?)a.CreatedAt).FirstOrDefaultAsync(ct);
        var locker = booking.Locker;
        return ApiResponse<KioskTempOpenStatusResponse>.SuccessResponse(new KioskTempOpenStatusResponse
        {
            DoorState = locker.DoorState,
            LastDoorEventAt = locker.LastDoorEventAt,
            ClosedAgain = openedAt != null && locker.DoorState == "CLOSED" && locker.LastDoorEventAt > openedAt,
            BookingStatus = booking.Status.ToString(),
            EndAt = booking.EndAt
        });
    }

    public async Task<BookingTempOpenSummaryDto?> GetSummaryAsync(Guid userId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == bookingId && b.UserId == userId)
            .Select(b => new { b.Status, b.EndAt, b.IsOverdue, b.BookingCode, b.CheckedOutAt })
            .FirstOrDefaultAsync(ct);
        if (booking == null) return null;
        var key = bookingId.ToString();
        var opens = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditAction && a.TargetEntity == Target && a.TargetId == key)
            .OrderBy(a => a.Id).Select(a => a.CreatedAt).ToListAsync(ct);
        var remaining = Math.Max(0, IKioskTempOpenService.MaxTempOpens - opens.Count);
        return new BookingTempOpenSummaryDto
        {
            UsedCount = opens.Count,
            MaxCount = IKioskTempOpenService.MaxTempOpens,
            RemainingCount = remaining,
            Eligible = remaining > 0 && booking.Status == BookingStatus.STORED && !booking.IsOverdue
                && booking.CheckedOutAt == null && DateTime.UtcNow < booking.EndAt
                && !LostItemCaseStore.IsReturnBookingCode(booking.BookingCode),
            OpenedAt = opens
        };
    }

    /// <summary>Chỉ mã của chủ đơn (PIN 8 số hoặc QR/vé ngoại tuyến); mã lấy hộ không dùng để mở tạm.</summary>
    private async Task<(Booking? Booking, string? Rejection)> FindOwnerBookingAsync(Guid stationId, string? type, string payload, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var query = db.Bookings.Include(b => b.AccessCredential).Include(b => b.Locker)
            .Where(b => b.StationId == stationId && b.AccessCredential != null
                && b.AccessCredential.IsActive && b.AccessCredential.RevokedAt == null
                && (b.AccessCredential.AuthLockUntil == null || b.AccessCredential.AuthLockUntil <= now));

        if (string.Equals(type, "QR", StringComparison.OrdinalIgnoreCase))
        {
            var matched = await query.FirstOrDefaultAsync(b => (b.AccessCredential!.QrPayload == payload || b.AccessCredential.OfflinePayload == payload)
                && b.AccessCredential.QrExpiresAt > now, ct);
            if (matched != null) return (matched, null);
            if (offlineTickets != null && payload.Contains('.'))
            {
                var (isValid, ticket, _) = offlineTickets.VerifyHmacToken(payload);
                if (isValid && ticket != null && ticket.StationId == stationId)
                    return (await query.FirstOrDefaultAsync(b => b.Id == ticket.BookingId, ct), null);
            }
            return (null, null);
        }

        var pin = new string(payload.Where(char.IsDigit).ToArray());
        if (!string.Equals(type, "ACCESS_CODE", StringComparison.OrdinalIgnoreCase) || pin.Length != 8)
            return (null, null);
        var hash = OnlineTicket.HashPin(pin);
        if (await db.PickupDelegations.AnyAsync(x => x.Booking.StationId == stationId && x.PinHash == hash
                && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > now, ct))
            return (null, "Mã lấy hộ chỉ dùng để lấy đồ và kết thúc đơn, không dùng để mở tạm.");
        var matches = await query.Where(b => b.AccessCredential!.AccessCodeHash == hash
            && (b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)).Take(2).ToListAsync(ct);
        return (matches.Count == 1 ? matches[0] : null, null);
    }
}
