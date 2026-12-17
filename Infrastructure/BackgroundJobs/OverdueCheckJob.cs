namespace Infrastructure.BackgroundJobs;

using Application.Interfaces;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public class OverdueCheckJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OverdueCheckJob> _logger;
    private readonly HashSet<Guid> _notifiedOfflineDevices = new();

    public OverdueCheckJob(IServiceScopeFactory scopeFactory, ILogger<OverdueCheckJob> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task RunOnceAsync(CancellationToken stoppingToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ISmartLockerDbContext>();
        var alertService = scope.ServiceProvider.GetService<IUserAlertService>();
        var lockerNotifications = scope.ServiceProvider.GetService<ILockerNotificationService>();

        var storedBookings = await context.Bookings
            .Include(b => b.PricingPolicy)
            .Include(b => b.Station)
            .Include(b => b.Locker)
            .Include(b => b.Extensions)
            .Where(b => b.Status == BookingStatus.STORED && b.IsOverdue == false
                // Đơn trả đồ thất lạc (LFR-) có hạn nhận riêng, không tính quá hạn/nhắc gia hạn.
                && !b.BookingCode.StartsWith("LFR-"))
            .ToListAsync(stoppingToken);
        // Khách đã quét lấy đồ và cửa đang mở: đồ đã được lấy, không tính quá hạn / không nhắc hết giờ
        // (DoorLeftOpenJob sẽ hoàn tất đơn và báo nhân viên).
        storedBookings = storedBookings.Where(b => !Infrastructure.Services.DoorLeftOpenService.IsPickedUpWithDoorOpen(b)).ToList();

                var now = DateTime.UtcNow;
                var newlyOverdue = new List<Domain.Entities.Booking>();

                foreach (var booking in storedBookings)
                {
                    var policy = booking.PricingPolicy;
                    if (policy == null && booking.PricingPolicyId != null)
                    {
                        policy = await context.PricingPolicies.FindAsync(new object[] { booking.PricingPolicyId }, stoppingToken);
                    }

                    if (policy == null)
                    {
                        policy = await context.PricingPolicies
                            .Where(p => p.StationId == booking.StationId && p.Size == booking.Size && p.EffectiveTo == null)
                            .OrderByDescending(p => p.EffectiveFrom)
                            .FirstOrDefaultAsync(stoppingToken);
                    }

                    var graceMinutes = policy?.GracePeriodMinutes ?? 15;
                    var overdueLimit = booking.EndAt.AddMinutes(graceMinutes);
                    if (now > overdueLimit)
                    {
                        booking.IsOverdue = true;
                        booking.OverdueSince = overdueLimit;
                        newlyOverdue.Add(booking);
                    }
                }

                if (newlyOverdue.Count > 0)
                {
                    await context.SaveChangesAsync(stoppingToken);
                    _logger.LogInformation($"Marked {newlyOverdue.Count} bookings as Overdue.");
                    if (lockerNotifications != null)
                    {
                        try { await lockerNotifications.NotifyOpsNotificationsChangedAsync(stoppingToken); } catch { }
                    }
                }

                // Phát hiện thiết bị IoT mới mất kết nối (> 2 phút không heartbeat) để đẩy thông báo real-time tới Admin/Staff
                var heartbeatCutoff = now.AddMinutes(-2);
                var offlineDeviceIds = await context.IoTDevices.AsNoTracking()
                    .Where(d => d.ConnectivityStatus == "OFFLINE"
                        || d.ConnectivityStatus == "DEGRADED"
                        || d.LastSeenAt == null
                        || d.LastSeenAt < heartbeatCutoff)
                    .Select(d => d.Id)
                    .ToListAsync(stoppingToken);

                var offlineSet = offlineDeviceIds.ToHashSet();
                var hasNewOffline = offlineDeviceIds.Any(id => !_notifiedOfflineDevices.Contains(id));
                _notifiedOfflineDevices.IntersectWith(offlineSet);
                foreach (var id in offlineDeviceIds) _notifiedOfflineDevices.Add(id);

                if (hasNewOffline && lockerNotifications != null)
                {
                    try { await lockerNotifications.NotifyOpsNotificationsChangedAsync(stoppingToken); } catch { }
                }

                if (alertService != null)
                {
                    // 1. Overdue started alerts
                    foreach (var b in newlyOverdue)
                    {
                        var sent = await context.Notifications.AsNoTracking()
                            .AnyAsync(n => n.BookingId == b.Id && n.NotificationType == "OVERDUE_START", stoppingToken);
                        if (sent) continue;

                        var stationName = b.Station?.Name ?? "SmartLocker";
                        await alertService.NotifyUserAsync(
                            b.UserId,
                            UserAlertCategory.OverduePenalty,
                            "OVERDUE_START",
                            $"Đơn {b.BookingCode} đang quá hạn",
                            $"Tủ cỡ {b.Size} tại {stationName} đã quá giờ thuê. Vui lòng thanh toán phụ phí và đến nhận đồ sớm.",
                            $"Overdue Locker Alert: #{b.BookingCode}",
                            $"Your size {b.Size} locker at {stationName} is now overdue. Please settle any surcharge and retrieve your luggage soon.",
                            bookingId: b.Id,
                            deepLink: "/overdue-debt",
                            ct: stoppingToken);
                    }

                    // 1b. Escalating overdue reminders at 6h, 24h, 48h, and 72h past OverdueSince
                    var activeOverdueBookings = await context.Bookings.AsNoTracking()
                        .Include(b => b.Station)
                        .Where(b => b.Status == BookingStatus.STORED && b.IsOverdue && b.OverdueSince != null)
                        .ToListAsync(stoppingToken);

                    if (activeOverdueBookings.Count > 0)
                    {
                        var overdueIds = activeOverdueBookings.Select(b => b.Id).ToList();
                        var existingMilestoneTypes = await context.Notifications.AsNoTracking()
                            .Where(n => n.BookingId != null
                                && overdueIds.Contains(n.BookingId.Value)
                                && (n.NotificationType == "OVERDUE_6H"
                                    || n.NotificationType == "OVERDUE_24H"
                                    || n.NotificationType == "OVERDUE_48H"
                                    || n.NotificationType == "OVERDUE_72H_WARNING"))
                            .Select(n => new { BookingId = n.BookingId!.Value, n.NotificationType })
                            .ToListAsync(stoppingToken);

                        var sentByBooking = existingMilestoneTypes
                            .GroupBy(x => x.BookingId)
                            .ToDictionary(g => g.Key, g => g.Select(x => x.NotificationType).ToHashSet());

                        var milestones = new (int Hours, string Type)[]
                        {
                            (72, "OVERDUE_72H_WARNING"),
                            (48, "OVERDUE_48H"),
                            (24, "OVERDUE_24H"),
                            (6, "OVERDUE_6H")
                        };

                        var any72hTriggered = false;
                        foreach (var b in activeOverdueBookings)
                        {
                            var elapsedHours = (now - b.OverdueSince!.Value).TotalHours;
                            if (elapsedHours < 6) continue;

                            sentByBooking.TryGetValue(b.Id, out var alreadySent);

                            // Pick the highest reached milestone; skip if it or a higher milestone was already sent
                            string? targetType = null;
                            int targetHours = 0;
                            foreach (var (hours, type) in milestones)
                            {
                                if (elapsedHours >= hours)
                                {
                                    targetType = type;
                                    targetHours = hours;
                                    break;
                                }
                                if (alreadySent != null && alreadySent.Contains(type))
                                {
                                    break;
                                }
                            }

                            if (targetType == null || (alreadySent != null && alreadySent.Contains(targetType)))
                                continue;

                            var stationName = b.Station?.Name ?? "SmartLocker";
                            var is72h = targetType == "OVERDUE_72H_WARNING";
                            if (is72h) any72hTriggered = true;

                            var titleVi = is72h
                                ? $"Cảnh báo 72h: Đơn {b.BookingCode} sắp niêm phong"
                                : $"Nhắc quá hạn {targetHours}h – Đơn {b.BookingCode}";
                            var bodyVi = is72h
                                ? $"Tủ cỡ {b.Size} tại {stationName} đã quá hạn hơn 72 giờ. Theo quy định, nhân viên có thể mở tủ kiểm kê & niêm phong hành lý. Vui lòng thanh toán phụ phí và nhận đồ ngay."
                                : $"Tủ cỡ {b.Size} tại {stationName} đã quá hạn {targetHours} giờ và đang tiếp tục tính phụ phí. Vui lòng thanh toán và đến nhận đồ sớm.";
                            var titleEn = is72h
                                ? $"Urgent 72h Overdue Warning: #{b.BookingCode}"
                                : $"Overdue Reminder ({targetHours}h): #{b.BookingCode}";
                            var bodyEn = is72h
                                ? $"Your size {b.Size} locker at {stationName} has been overdue for over 72 hours. Per policy, staff may unseal and inventory unclaimed items. Please settle the surcharge and retrieve your luggage immediately."
                                : $"Your size {b.Size} locker at {stationName} has been overdue for {targetHours} hours and continues to accrue surcharges. Please settle the fee and pick up your luggage soon.";

                            await alertService.NotifyUserAsync(
                                b.UserId,
                                UserAlertCategory.OverduePenalty,
                                targetType,
                                titleVi,
                                bodyVi,
                                titleEn,
                                bodyEn,
                                bookingId: b.Id,
                                deepLink: "/overdue-debt",
                                ct: stoppingToken);
                        }

                        if (any72hTriggered && lockerNotifications != null)
                        {
                            try { await lockerNotifications.NotifyOpsNotificationsChangedAsync(stoppingToken); } catch { }
                        }
                    }

                    // 2. Rental ending soon (15p - 10p before EndAt; re-alerts after each extension)
                    foreach (var b in storedBookings.Where(x => !x.IsOverdue))
                    {
                        var remaining = b.EndAt - now;
                        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(15))
                            continue;

                        var lastCycleStart = b.Extensions
                            .OrderByDescending(e => e.ExtendedAt)
                            .Select(e => (DateTime?)e.ExtendedAt)
                            .FirstOrDefault() ?? b.CheckedInAt ?? b.CreatedAt;

                        var sent = await context.Notifications.AsNoTracking()
                            .AnyAsync(n => n.BookingId == b.Id
                                && n.NotificationType == "EXPIRY_WARNING"
                                && n.CreatedAt >= lastCycleStart, stoppingToken);
                        if (sent) continue;

                        var minsLeft = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
                        var stationName = b.Station?.Name ?? "SmartLocker";
                        var lockerLabel = b.Locker != null ? $"Ô tủ {b.Locker.LockerCode}" : $"Tủ cỡ {b.Size}";
                        var endVn = DateTime.SpecifyKind(b.EndAt, DateTimeKind.Utc).AddHours(7).ToString("HH:mm dd/MM/yyyy");
                        await alertService.NotifyUserAsync(
                            b.UserId,
                            UserAlertCategory.ExpiryWarning,
                            "EXPIRY_WARNING",
                            $"Sắp hết hạn thuê {lockerLabel} (còn ~{minsLeft} phút) – Đơn {b.BookingCode}",
                            $"{lockerLabel} tại {stationName} (Đơn {b.BookingCode}) sẽ hết thời gian thuê sau khoảng {minsLeft} phút (lúc {endVn} GMT+7). Vui lòng đến trả tủ đúng thời gian quy định để tránh phụ phí quá hạn, hoặc bấm gia hạn thêm nếu bạn vẫn có nhu cầu gửi đồ.",
                            $"Rental Ending Soon ({minsLeft}m left) – #{b.BookingCode}",
                            $"Your locker ({lockerLabel} at {stationName}) will expire in about {minsLeft} minute(s) at {endVn} (GMT+7). Please return the locker on time to avoid overdue fees, or extend your rental now.",
                            bookingId: b.Id,
                            deepLink: $"/booking-detail?bookingId={b.Id}",
                            ct: stoppingToken);
                    }

                    // 3. 30-minute hold check-in reminder (within 10 minutes before no-show window expires)
                    var confirmedBookings = await context.Bookings.AsNoTracking()
                        .Include(b => b.PricingPolicy)
                        .Include(b => b.Payments)
                        .Include(b => b.Station)
                        .Where(b => b.Status == BookingStatus.CONFIRMED && b.CheckedInAt == null)
                        .ToListAsync(stoppingToken);

                    foreach (var b in confirmedBookings)
                    {
                        var confirmedAt = b.Payments.FirstOrDefault(p => p.Kind == PaymentKind.BASE
                            && p.Status == PaymentStatus.PAID)?.PaidAt ?? b.CreatedAt;
                        var holdStart = b.StartAt > confirmedAt ? b.StartAt : confirmedAt;
                        var noShowMinutes = b.PricingPolicy?.NoShowWindowMinutes > 0
                            ? b.PricingPolicy.NoShowWindowMinutes
                            : 30;
                        var holdEnd = holdStart.AddMinutes(noShowMinutes);
                        var remaining = holdEnd - now;

                        if (now < holdStart || remaining <= TimeSpan.Zero || remaining > TimeSpan.FromMinutes(10))
                            continue;

                        var sent = await context.Notifications.AsNoTracking()
                            .AnyAsync(n => n.BookingId == b.Id && n.NotificationType == "CHECKIN_REMINDER", stoppingToken);
                        if (sent) continue;

                        var minsLeft = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
                        var stationName = b.Station?.Name ?? "SmartLocker";
                        await alertService.NotifyUserAsync(
                            b.UserId,
                            UserAlertCategory.CheckInReminder,
                            "CHECKIN_REMINDER",
                            $"Nhắc check-in đơn {b.BookingCode}",
                            $"Thời gian giữ chỗ 30 phút tại {stationName} chỉ còn khoảng {minsLeft} phút. Hãy quét QR/PIN tại Kiosk để gửi đồ.",
                            $"Check-in Reminder: #{b.BookingCode}",
                            $"Your 30-minute hold window at {stationName} expires in about {minsLeft} minute(s). Please scan your QR or enter your PIN at the kiosk.",
                            bookingId: b.Id,
                            deepLink: $"/booking-detail?bookingId={b.Id}",
                            ct: stoppingToken);
                    }
                }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OverdueCheckJob");
            }

            // Kiểm tra mỗi 60 giây để đảm bảo cập nhật trạng thái quá hạn nhanh chóng và chính xác nhất
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
        }
    }
}
