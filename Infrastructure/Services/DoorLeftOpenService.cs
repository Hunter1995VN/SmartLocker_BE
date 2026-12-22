namespace Infrastructure.Services;

using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Cửa ô tủ để mở quá lâu:
/// - Lấy đồ xong không đóng cửa: hoàn tất đơn (ngừng tính phí, hủy mã), khóa ô (BLOCKED), báo nhân viên và khách.
/// - Đang gửi đồ / mở tạm chưa đóng: giữ nguyên đơn, báo nhân viên và khách quay lại đóng cửa.
/// - Ô trống đang mở: chỉ báo nhân viên.
/// Khi cửa được đóng lại (sự kiện cửa hoặc heartbeat), ô bị khóa vì lý do này tự mở lại cho thuê và sự cố được đóng.
/// Không đổi cấu trúc DB: sự cố dùng loại OTHER với mã "DLO-", lý do khóa ghi ở Locker.Notes.
/// </summary>
public sealed class DoorLeftOpenService(
    ISmartLockerDbContext db,
    ILockerNotificationService notifications,
    ILogger<DoorLeftOpenService> logger,
    IUserAlertService? alerts = null) : IDoorLeftOpenService
{
    public const string IncidentPrefix = "DLO-";
    public const string LockerNotePrefix = "Door left open: ";
    public const string AuditAction = "DOOR_LEFT_OPEN";
    public const string AuditReleaseAction = "DOOR_LEFT_OPEN_RELEASED";
    public static readonly TimeSpan DefaultThreshold = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromSeconds(30);

    private enum Kind { Pickup, Deposit, TempOpen, Idle }

    /// <summary>Ô tủ đang bị khóa vì cửa bị để mở sau khi lấy đồ.</summary>
    public static bool IsLeftOpenBlock(Locker locker) =>
        locker.BusinessStatus == LockerBusinessStatus.BLOCKED
        && locker.Notes != null && locker.Notes.StartsWith(LockerNotePrefix, StringComparison.Ordinal);

    /// <summary>Đơn đã quét lấy đồ, cửa được mở sau thời điểm đó và hiện vẫn đang mở.</summary>
    public static bool IsPickedUpWithDoorOpen(Booking booking) =>
        booking.Status == BookingStatus.STORED
        && booking.CheckedOutAt != null
        && string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl)
        && booking.Locker != null
        && booking.Locker.DoorState == "OPEN"
        && booking.Locker.LastDoorEventAt != null
        && booking.Locker.LastDoorEventAt >= booking.CheckedOutAt.Value.Add(-ClockSkewTolerance);

    public async Task<int> ScanAsync(DateTime nowUtc, TimeSpan threshold, CancellationToken ct = default)
    {
        if (threshold < TimeSpan.FromSeconds(5)) threshold = TimeSpan.FromSeconds(5);
        var cutoff = nowUtc - threshold;
        var durationVi = FormatDurationVi(threshold);
        var durationEn = FormatDurationEn(threshold);

        var openLockers = await db.Lockers
            .Include(l => l.Station)
            .Include(l => l.Bookings).ThenInclude(b => b.AccessCredential)
            .Where(l => l.DoorState == "OPEN")
            .ToListAsync(ct);
        if (openLockers.Count == 0) return 0;

        var onlineCutoff = nowUtc.AddMinutes(-2);
        var onlineDevices = (await db.IoTDevices
            .Where(d => d.ConnectivityStatus == "ONLINE" && d.LastSeenAt != null && d.LastSeenAt >= onlineCutoff)
            .Select(d => d.Id)
            .ToListAsync(ct)).ToHashSet();

        var lockerIds = openLockers.Select(l => l.Id).ToList();
        var reported = await db.SecurityIncidents
            .Where(i => lockerIds.Contains(i.LockerId) && i.IncidentCode.StartsWith(IncidentPrefix))
            .Select(i => new { i.LockerId, i.CreatedAt })
            .ToListAsync(ct);

        Guid? systemReporter = null;
        var systemReporterLoaded = false;
        var count = 0;

        foreach (var locker in openLockers)
        {
            // Thiết bị mất kết nối thì trạng thái cửa không còn tin cậy (đã có cảnh báo thiết bị offline riêng).
            if (locker.IoTDeviceId == null || !onlineDevices.Contains(locker.IoTDeviceId.Value)) continue;

            var openSince = locker.LastDoorEventAt ?? locker.UpdatedAt;
            if (openSince > cutoff) continue;
            // Mỗi lần mở cửa chỉ báo một sự cố.
            if (reported.Any(r => r.LockerId == locker.Id && r.CreatedAt >= openSince)) continue;

            var active = locker.Bookings
                .OrderByDescending(b => b.CreatedAt)
                .FirstOrDefault(b => b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED);

            Kind kind;
            if (active != null)
            {
                // Đã có yêu cầu báo lỗi cảm biến kèm ảnh, nhân viên đang xử lý.
                if (!string.IsNullOrEmpty(active.ManualConfirmPhotoUrl)) continue;
                active.Locker ??= locker;
                if (IsPickedUpWithDoorOpen(active)) kind = Kind.Pickup;
                else if (active.Status == BookingStatus.CONFIRMED) kind = active.CheckedInAt != null ? Kind.Deposit : Kind.Idle;
                else kind = Kind.TempOpen;
            }
            else
            {
                // Ô đang bảo trì / bị khóa để kiểm tra: nhân viên đang thao tác, không báo.
                if (locker.BusinessStatus != LockerBusinessStatus.AVAILABLE) continue;
                kind = Kind.Idle;
            }

            Guid reporter;
            if (active != null) reporter = active.UserId;
            else
            {
                if (!systemReporterLoaded)
                {
                    systemReporter = await db.Users
                        .Where(u => u.Role == UserRole.ADMIN && u.DeletedAt == null)
                        .OrderBy(u => u.CreatedAt)
                        .Select(u => (Guid?)u.Id)
                        .FirstOrDefaultAsync(ct);
                    systemReporterLoaded = true;
                }
                if (systemReporter == null)
                {
                    logger.LogWarning("Door of locker {LockerCode} left open but no admin account exists to file the incident.", locker.LockerCode);
                    continue;
                }
                reporter = systemReporter.Value;
            }

            var stationName = locker.Station?.Name ?? "SmartLocker";
            var incidentCode = IncidentPrefix + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
            var bookingCode = active?.BookingCode ?? "";

            if (kind == Kind.Pickup)
            {
                var booking = active!;
                booking.Status = BookingStatus.COMPLETED;
                booking.UpdatedAt = nowUtc;
                if (booking.AccessCredential is { } credential && credential.IsActive)
                {
                    credential.IsActive = false;
                    credential.RevokedAt = nowUtc;
                    credential.RevokeReason = "Checkout completed";
                }
                var grants = await db.PickupDelegations
                    .Where(x => x.BookingId == booking.Id && x.UsedAt == null && x.RevokedAt == null)
                    .ToListAsync(ct);
                foreach (var grant in grants) grant.RevokedAt = nowUtc;

                locker.BusinessStatus = LockerBusinessStatus.BLOCKED;
                locker.Notes = LockerNotePrefix + incidentCode;
                locker.UpdatedAt = nowUtc;
            }

            db.SecurityIncidents.Add(new SecurityIncident
            {
                Id = Guid.NewGuid(),
                IncidentCode = incidentCode,
                BookingId = active?.Id,
                LockerId = locker.Id,
                StationId = locker.StationId,
                ReportedByUserId = reporter,
                Type = IncidentType.OTHER,
                Severity = kind is Kind.Deposit or Kind.TempOpen ? "HIGH" : "MEDIUM",
                Status = IncidentStatus.OPEN,
                Description = Describe(kind, locker.LockerCode, bookingCode, durationVi),
                CreatedAt = nowUtc
            });
            db.AuditLogs.Add(new AuditLog
            {
                UserRole = "SYSTEM",
                Action = AuditAction,
                TargetEntity = "Locker",
                TargetId = locker.Id.ToString(),
                Details = $"{incidentCode} · Ô {locker.LockerCode} · {kind}"
                    + (active != null ? $" · Đơn {bookingCode}" : "")
                    + (kind == Kind.Pickup ? " · Đã hoàn tất đơn và khóa ô" : ""),
                CreatedAt = nowUtc
            });

            await db.SaveChangesAsync(ct);
            count++;
            logger.LogWarning("Door of locker {LockerCode} left open since {OpenSince}; incident {IncidentCode} ({Kind}).",
                locker.LockerCode, openSince, incidentCode, kind);

            if (alerts != null && active != null && kind != Kind.Idle)
            {
                try { await NotifyCustomerAsync(kind, active, locker.LockerCode, stationName, durationVi, durationEn, ct); }
                catch (Exception ex) { logger.LogWarning(ex, "Failed to notify customer about door left open for {BookingCode}.", bookingCode); }
            }

            try
            {
                await notifications.NotifyLockerStatusChangedAsync(locker.StationId, locker.Id);
                await notifications.NotifyOpsNotificationsChangedAsync(ct);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Failed to broadcast door-left-open alert for {LockerCode}.", locker.LockerCode); }
        }

        return count;
    }

    /// <summary>
    /// Gọi khi cửa ô tủ được xác nhận đã đóng: đóng các sự cố "cửa để mở" của ô và,
    /// nếu ô đang bị khóa vì lý do này mà không còn đơn nào giữ, mở lại ô cho thuê.
    /// Trả về true nếu có thay đổi (người gọi tự SaveChanges).
    /// </summary>
    public static async Task<bool> ReleaseOnDoorClosedAsync(ISmartLockerDbContext db, Locker locker,
        bool hasActiveBooking, DateTime nowUtc, string source, CancellationToken ct)
    {
        var incidents = await db.SecurityIncidents
            .Where(i => i.LockerId == locker.Id && i.IncidentCode.StartsWith(IncidentPrefix)
                && (i.Status == IncidentStatus.OPEN || i.Status == IncidentStatus.IN_PROGRESS))
            .ToListAsync(ct);

        var released = false;
        if (!hasActiveBooking && IsLeftOpenBlock(locker))
        {
            locker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
            locker.Notes = null;
            locker.UpdatedAt = nowUtc;
            released = true;
        }
        if (!released && incidents.Count == 0) return false;

        var closedAtVn = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).AddHours(7).ToString("HH:mm dd/MM/yyyy");
        foreach (var incident in incidents)
        {
            incident.Status = IncidentStatus.RESOLVED;
            incident.ResolvedAt = nowUtc;
            incident.ResolutionNote = $"Cửa ô {locker.LockerCode} đã được đóng lúc {closedAtVn} (GMT+7), hệ thống tự đóng sự cố"
                + (released ? " và mở lại ô cho thuê." : ".");
        }
        db.AuditLogs.Add(new AuditLog
        {
            UserRole = "SYSTEM",
            Action = AuditReleaseAction,
            TargetEntity = "Locker",
            TargetId = locker.Id.ToString(),
            Details = $"Ô {locker.LockerCode} đã đóng cửa ({source})"
                + (released ? " · Mở lại cho thuê" : "")
                + (incidents.Count > 0 ? $" · Đóng {incidents.Count} sự cố" : ""),
            CreatedAt = nowUtc
        });
        return true;
    }

    private static string FormatDurationVi(TimeSpan threshold)
    {
        var totalSeconds = Math.Max(1, (int)Math.Round(threshold.TotalSeconds));
        return totalSeconds >= 60 && totalSeconds % 60 == 0
            ? $"{totalSeconds / 60} phút"
            : $"{totalSeconds} giây";
    }

    private static string FormatDurationEn(TimeSpan threshold)
    {
        var totalSeconds = Math.Max(1, (int)Math.Round(threshold.TotalSeconds));
        return totalSeconds >= 60 && totalSeconds % 60 == 0
            ? $"{totalSeconds / 60} minutes"
            : $"{totalSeconds} seconds";
    }

    private static string Describe(Kind kind, string lockerCode, string bookingCode, string durationVi) => kind switch
    {
        Kind.Pickup => $"Cửa ô {lockerCode} để mở hơn {durationVi} sau khi khách lấy đồ (đơn {bookingCode}). "
            + "Hệ thống đã hoàn tất đơn, ngừng tính phí và khóa ô. Nhân viên kiểm tra tủ trống rồi đóng cửa; ô sẽ tự mở lại cho thuê.",
        Kind.Deposit => $"Cửa ô {lockerCode} để mở hơn {durationVi} khi khách đang gửi đồ (đơn {bookingCode}). "
            + "Đơn giữ nguyên. Nhân viên kiểm tra hành lý trong tủ và đóng cửa.",
        Kind.TempOpen => $"Cửa ô {lockerCode} để mở hơn {durationVi} sau khi khách mở tạm (đơn {bookingCode}). "
            + "Hành lý vẫn trong tủ, nhân viên cần đóng cửa.",
        _ => $"Ô tủ {lockerCode} đang để mở cửa hơn {durationVi}. Nhân viên kiểm tra và đóng cửa."
    };

    private Task NotifyCustomerAsync(Kind kind, Booking booking, string lockerCode, string stationName, string durationVi, string durationEn, CancellationToken ct)
    {
        string titleVi, bodyVi, titleEn, bodyEn;
        if (kind == Kind.Pickup)
        {
            titleVi = $"Cửa ô tủ {lockerCode} chưa được đóng – đơn {booking.BookingCode} đã hoàn tất";
            bodyVi = $"Bạn đã lấy hành lý tại {stationName} nhưng cửa ô tủ {lockerCode} vẫn mở sau {durationVi}. "
                + $"Hệ thống đã hoàn tất đơn {booking.BookingCode}, bạn không bị tính thêm phí. Nhân viên sẽ đến đóng cửa. "
                + "Nếu còn quên đồ trong tủ, hãy gửi yêu cầu tìm đồ thất lạc trong trang chi tiết đơn.";
            titleEn = $"Locker {lockerCode} was left open – booking #{booking.BookingCode} completed";
            bodyEn = $"You collected your luggage at {stationName} but locker {lockerCode} was still open after {durationEn}. "
                + $"Booking #{booking.BookingCode} is now completed and no extra fee applies. Our staff will close the door. "
                + "If you left something inside, please submit a lost item request from your booking details.";
        }
        else
        {
            titleVi = $"Vui lòng đóng cửa ô tủ {lockerCode}";
            bodyVi = $"Cửa ô tủ {lockerCode} tại {stationName} đang mở hơn {durationVi}, hành lý của bạn chưa được bảo vệ. "
                + "Hãy quay lại đóng chặt cửa. Nhân viên đã được thông báo.";
            titleEn = $"Please close locker {lockerCode}";
            bodyEn = $"Locker {lockerCode} at {stationName} has been open for more than {durationEn} and your luggage is not secured. "
                + "Please go back and close the door firmly. Our staff have been notified.";
        }
        return alerts!.NotifyUserAsync(booking.UserId, UserAlertCategory.Security, "INCIDENT_ALERT",
            titleVi, bodyVi, titleEn, bodyEn, bookingId: booking.Id,
            deepLink: $"/booking-detail?bookingId={booking.Id}", ct: ct);
    }
}
