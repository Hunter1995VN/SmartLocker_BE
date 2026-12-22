using System.Text.Json;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Mqtt;

public sealed record DoorEvent(int SchemaVersion, Guid EventId, string DeviceCode,
    Guid LockerId, string DoorState, DateTimeOffset OccurredAt);

public sealed class DoorEventHandler(
    ISmartLockerDbContext db, 
    ILockerNotificationService notificationService,
    ILogger<DoorEventHandler> logger,
    IUserAlertService? userAlertService = null)
{
    public static DoorEvent Parse(string topic, string payload, DateTimeOffset now)
    {
        if (payload.Length > 4096) throw new ArgumentException("Payload exceeds 4096 characters.");
        var message = JsonSerializer.Deserialize<DoorEvent>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new ArgumentException("Missing door event.");
        if (message.SchemaVersion != 1 || message.EventId == Guid.Empty || message.LockerId == Guid.Empty
            || string.IsNullOrWhiteSpace(message.DeviceCode) || message.DeviceCode.Length > 100
            || message.DeviceCode.IndexOfAny(['/', '+', '#']) >= 0
            || topic != $"smartlocker/devices/{message.DeviceCode}/door"
            || message.DoorState is not ("OPEN" or "CLOSED")
            || message.OccurredAt == default || message.OccurredAt > now.AddMinutes(2)
            || message.OccurredAt < now.AddHours(-24))
            throw new ArgumentException("Invalid door event identity, topic, state or timestamp.");
        return message;
    }

    public async Task HandleAsync(string topic, string payload, bool retained, CancellationToken ct)
    {
        // Door events are transient: do not replay retained snapshots on reconnect.
        if (retained) { logger.LogWarning("Ignored retained MQTT door event."); return; }
        DoorEvent message;
        try { message = Parse(topic, payload, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            logger.LogWarning("Ignored invalid MQTT door event ({ErrorType}).", ex.GetType().Name);
            return;
        }

        var timestamp = message.OccurredAt.UtcDateTime;
        
        // Find locker to update and notify
        var locker = await db.Lockers
            .Include(l => l.Station)
            .Include(l => l.Bookings).ThenInclude(b => b.AccessCredential)
            .Include(l => l.Bookings).ThenInclude(b => b.Payments)
            .FirstOrDefaultAsync(l => l.Id == message.LockerId
                && db.IoTDevices.Any(d => d.Id == l.IoTDeviceId
                    && d.DeviceCode == message.DeviceCode && d.StationId == l.StationId), ct);

        if (locker == null)
        {
            logger.LogWarning("MQTT door ignored: unknown/mismatched locker or device {DeviceCode}.", message.DeviceCode);
            return;
        }

        if (locker.LastDoorEventAt != null && locker.LastDoorEventAt >= timestamp)
        {
            logger.LogWarning("MQTT door ignored: stale event timestamp {Timestamp} <= {LastSeen}", timestamp, locker.LastDoorEventAt);
            return;
        }

        var activeBooking = locker.Bookings
            .OrderByDescending(b => b.CreatedAt)
            .FirstOrDefault(b => b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED);

        var previousDoorState = locker.DoorState;
        var previousDoorAt = locker.LastDoorEventAt;
        locker.DoorState = message.DoorState;
        locker.LastDoorEventAt = timestamp;
        locker.UpdatedAt = DateTime.UtcNow;

        Booking? storedBooking = null;
        Booking? completedBooking = null;
        var transitionedBookingUserId = default(Guid);
        if (activeBooking != null)
        {
            if (message.DoorState == "CLOSED" && previousDoorState == "OPEN")
            {
                var clockSkewTolerance = TimeSpan.FromSeconds(30);
                if (activeBooking.Status == BookingStatus.CONFIRMED && activeBooking.CheckedInAt != null
                    && previousDoorAt >= activeBooking.CheckedInAt.Value.Add(-clockSkewTolerance))
                {
                    // Luggage deposited and door shut -> Transition to STORED
                    var duration = activeBooking.EndAt - activeBooking.StartAt;
                    if (duration <= TimeSpan.Zero)
                    {
                        logger.LogWarning("Ignored deposit completion with invalid booked duration for {BookingId}", activeBooking.Id);
                    }
                    else
                    {
                        // Start the purchased duration at the actual observed opening, not booking/payment time.
                        activeBooking.CheckedInAt = previousDoorAt!.Value;
                        activeBooking.StartAt = previousDoorAt.Value;
                        activeBooking.EndAt = previousDoorAt.Value.Add(duration);
                        activeBooking.Status = BookingStatus.STORED;
                        activeBooking.UpdatedAt = DateTime.UtcNow;
                        locker.BusinessStatus = LockerBusinessStatus.OCCUPIED;
                        storedBooking = activeBooking;
                        transitionedBookingUserId = activeBooking.UserId;
                        logger.LogInformation("Booking {BookingCode} transitioned to STORED upon door close.", activeBooking.BookingCode);
                    }
                }
                else if (activeBooking.Status == BookingStatus.STORED && activeBooking.CheckedOutAt != null
                    && previousDoorAt >= activeBooking.CheckedOutAt.Value.Add(-clockSkewTolerance)
                    && string.IsNullOrEmpty(activeBooking.ManualConfirmPhotoUrl))
                {
                    // Luggage retrieved and door shut -> Transition to COMPLETED & free locker
                    activeBooking.Status = BookingStatus.COMPLETED;
                    activeBooking.CheckedOutAt = timestamp;
                    activeBooking.UpdatedAt = DateTime.UtcNow;
                    // Keep the short-lived session for read-only completion polling after SignalR loss.
                    locker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
                    completedBooking = activeBooking;
                    transitionedBookingUserId = activeBooking.UserId;
                    if (activeBooking.AccessCredential is { } credential)
                    {
                        credential.IsActive = false;
                        credential.RevokedAt = DateTime.UtcNow;
                        credential.RevokeReason = "Checkout completed";
                    }
                    var grants = await db.PickupDelegations.Where(x => x.BookingId == activeBooking.Id && x.UsedAt == null && x.RevokedAt == null).ToListAsync(ct);
                    foreach (var grant in grants) grant.RevokedAt = DateTime.UtcNow;
                    logger.LogInformation("Booking {BookingCode} transitioned to COMPLETED upon door close.", activeBooking.BookingCode);
                }
            }
        }

        // Cửa đã đóng: đóng sự cố "cửa để mở" của ô và mở lại ô nếu ô bị khóa vì lý do đó.
        var leftOpenChanged = false;
        if (message.DoorState == "CLOSED")
        {
            var stillHeld = activeBooking != null
                && (activeBooking.Status == BookingStatus.CONFIRMED || activeBooking.Status == BookingStatus.STORED);
            leftOpenChanged = await Infrastructure.Services.DoorLeftOpenService.ReleaseOnDoorClosedAsync(
                db, locker, stillHeld, DateTime.UtcNow, "door-event", ct);
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation("MQTT door updated: locker {LockerCode} ({LockerId}) -> {DoorState}; event {EventId}",
            locker.LockerCode, message.LockerId, message.DoorState, message.EventId);

        // Gửi Email (Gmail) & Notification trạng thái tủ theo thời gian thực tế
        if (userAlertService != null)
        {
            var stationName = locker.Station?.Name ?? "SmartLocker";
            if (storedBooking != null)
            {
                var startVn = DateTime.SpecifyKind(storedBooking.CheckedInAt ?? storedBooking.StartAt, DateTimeKind.Utc)
                    .AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
                var endVn = DateTime.SpecifyKind(storedBooking.EndAt, DateTimeKind.Utc)
                    .AddHours(7).ToString("HH:mm dd/MM/yyyy");

                await userAlertService.NotifyUserAsync(
                    storedBooking.UserId,
                    UserAlertCategory.BookingConfirm,
                    "STORED_CONFIRM",
                    $"Gửi tủ thành công – Ô tủ {locker.LockerCode} ({storedBooking.BookingCode})",
                    $"Bạn đã gửi hành lý vào ô tủ {locker.LockerCode} (Cỡ {storedBooking.Size}) tại {stationName} thành công lúc {startVn} (GMT+7). Thời hạn trả tủ dự kiến: {endVn} (GMT+7). Hệ thống sẽ nhắc bạn trước khi hết hạn 15 phút.",
                    $"Luggage Stored – Locker {locker.LockerCode} (#{storedBooking.BookingCode})",
                    $"Your luggage was stored in locker {locker.LockerCode} (Size {storedBooking.Size}) at {stationName} at {startVn} (GMT+7). Rental ends at {endVn} (GMT+7).",
                    bookingId: storedBooking.Id,
                    deepLink: $"/booking-detail?bookingId={storedBooking.Id}",
                    ct: ct);
            }
            else if (completedBooking != null)
            {
                var checkInVn = DateTime.SpecifyKind(completedBooking.CheckedInAt ?? completedBooking.StartAt, DateTimeKind.Utc)
                    .AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
                var checkOutVn = DateTime.SpecifyKind(completedBooking.CheckedOutAt ?? timestamp, DateTimeKind.Utc)
                    .AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
                var totalPaid = completedBooking.Payments
                    .Where(p => p.Status == PaymentStatus.PAID && p.Kind != PaymentKind.REFUND)
                    .Sum(p => p.Amount);
                if (totalPaid <= 0) totalPaid = completedBooking.BaseAmount;

                await userAlertService.NotifyUserAsync(
                    completedBooking.UserId,
                    UserAlertCategory.BookingConfirm,
                    "COMPLETED",
                    $"Trả tủ thành công – Ô tủ {locker.LockerCode} ({completedBooking.BookingCode})",
                    $"Bạn đã lấy hành lý và trả ô tủ {locker.LockerCode} (Cỡ {completedBooking.Size}) tại {stationName} thành công lúc {checkOutVn} (GMT+7). Thời gian gửi: {checkInVn} → {checkOutVn}. Tổng chi phí: {totalPaid:N0} VNĐ. Cảm ơn bạn đã sử dụng SmartLocker!",
                    $"Locker Returned – Locker {locker.LockerCode} (#{completedBooking.BookingCode})",
                    $"You have successfully retrieved your luggage and returned locker {locker.LockerCode} at {stationName} at {checkOutVn} (GMT+7). Total paid: {totalPaid:N0} VND.",
                    bookingId: completedBooking.Id,
                    deepLink: $"/booking-detail?bookingId={completedBooking.Id}",
                    ct: ct);
            }
        }

        // Notify Kiosk and Admin UI via SignalR
        try
        {
            await notificationService.NotifyDoorStatusChangedAsync(
                locker.StationId,
                locker.Id,
                locker.LockerCode,
                message.DoorState,
                message.OccurredAt);
            if (transitionedBookingUserId != Guid.Empty)
            {
                await notificationService.NotifyUserNotificationsChangedAsync(transitionedBookingUserId, ct);
            }
            if (leftOpenChanged)
            {
                await notificationService.NotifyLockerStatusChangedAsync(locker.StationId, locker.Id);
                await notificationService.NotifyOpsNotificationsChangedAsync(ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast door event to SignalR clients.");
        }
    }
}
