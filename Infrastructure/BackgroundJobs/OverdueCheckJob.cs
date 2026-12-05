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
            .Where(b => b.Status == BookingStatus.STORED && b.IsOverdue == false)
            .ToListAsync(stoppingToken);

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
