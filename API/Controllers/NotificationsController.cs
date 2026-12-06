namespace API.Controllers;

using Application.DTOs.Auth;
using Application.DTOs.Common;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;

/// <summary>
/// UC-T22: Thiết lập tùy chọn kênh nhận thông báo (SMS, Email, WebPush) cho Traveler
/// </summary>
[ApiController]
[Route("api/notifications")]
[Authorize]
public class NotificationsController : ControllerBase
{
    private readonly ISmartLockerDbContext _db;
    private readonly ILockerNotificationService? _notifications;

    public NotificationsController(ISmartLockerDbContext db, ILockerNotificationService? notifications = null)
    {
        _db = db;
        _notifications = notifications;
    }

    private Guid GetUserId()
    {
        var uid = User.FindFirstValue("uid")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");
        return Guid.TryParse(uid, out var userId) ? userId : Guid.Empty;
    }

    private string? GetUserEmail() => User.FindFirstValue(ClaimTypes.Email) ?? User.FindFirstValue("email");
    private string? GetUserRole() => User.FindFirstValue(ClaimTypes.Role) ?? User.FindFirstValue("role");

    /// <summary>
    /// GET /api/notifications/preferences — Lấy tùy chọn kênh nhận thông báo hiện tại của người dùng (UC-T22)
    /// </summary>
    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences()
    {
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(ApiResponse<NotificationPreferenceDto>.ErrorResponse("Vui lòng đăng nhập"));

        var latestPrefLog = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.Action == "USER_NOTIFICATION_PREFS")
            .OrderByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync();

        if (latestPrefLog != null && !string.IsNullOrWhiteSpace(latestPrefLog.Details))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<NotificationPreferenceDto>(latestPrefLog.Details);
                if (saved != null)
                {
                    saved.UpdatedAt = latestPrefLog.CreatedAt;
                    return Ok(ApiResponse<NotificationPreferenceDto>.SuccessResponse(saved));
                }
            }
            catch
            {
                // Fallback về mặc định nếu JSON cũ lỗi
            }
        }

        var defaultPrefs = new NotificationPreferenceDto
        {
            EnableEmail = true,
            EnableSms = false,
            EnableWebPush = true,
            BookingConfirmAlert = true,
            CheckInReminderAlert = true,
            ExpiryWarningAlert = true,
            OverduePenaltyAlert = true,
            PromotionalAlert = false,
            PreferredLanguage = "vi",
            UpdatedAt = DateTime.UtcNow
        };

        return Ok(ApiResponse<NotificationPreferenceDto>.SuccessResponse(defaultPrefs));
    }

    /// <summary>
    /// PUT /api/notifications/preferences — Cập nhật tùy chọn kênh nhận thông báo (SMS, Email, WebPush - UC-T22)
    /// </summary>
    [HttpPut("preferences")]
    public async Task<IActionResult> UpdatePreferences([FromBody] NotificationPreferenceDto request)
    {
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(ApiResponse<NotificationPreferenceDto>.ErrorResponse("Vui lòng đăng nhập"));

        // SMS channel is disabled; keep Email/WebPush only
        request.EnableSms = false;
        request.OverduePenaltyAlert = true;
        request.UpdatedAt = DateTime.UtcNow;

        var json = JsonSerializer.Serialize(request);

        var prefLog = new AuditLog
        {
            UserId = userId,
            UserEmail = GetUserEmail(),
            UserRole = GetUserRole() ?? "TRAVELER",
            Action = "USER_NOTIFICATION_PREFS",
            TargetEntity = "UserPreference",
            TargetId = userId.ToString(),
            Details = json,
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
            CreatedAt = DateTime.UtcNow
        };

        _db.AuditLogs.Add(prefLog);
        await _db.SaveChangesAsync();

        return Ok(ApiResponse<NotificationPreferenceDto>.SuccessResponse(
            request,
            "Đã lưu tùy chọn kênh nhận thông báo (SMS, Email, WebPush) thành công"));
    }

    public class NotificationItemDto
    {
        public Guid Id { get; set; }
        public Guid? BookingId { get; set; }
        public string NotificationType { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string? DeepLink { get; set; }
        public bool IsRead { get; set; }
        public DateTime? ReadAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class NotificationFeedResponse
    {
        public List<NotificationItemDto> Items { get; set; } = new();
        public int UnreadCount { get; set; }
    }

    /// <summary>
    /// GET /api/notifications — Lấy danh sách thông báo cho người dùng hiện tại, tự đồng bộ từ các đơn đặt tủ thực tế
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetNotifications([FromQuery] string? lang = "vi")
    {
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(ApiResponse<NotificationFeedResponse>.ErrorResponse("Vui lòng đăng nhập"));

        var isEn = string.Equals(lang?.Trim(), "en", StringComparison.OrdinalIgnoreCase);

        var roleName = GetUserRole();
        if (string.IsNullOrWhiteSpace(roleName))
        {
            roleName = await _db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => u.Role.ToString())
                .FirstOrDefaultAsync();
        }
        var isAdmin = string.Equals(roleName, "ADMIN", StringComparison.OrdinalIgnoreCase) || User.IsInRole("ADMIN");
        var isStaff = string.Equals(roleName, "STAFF", StringComparison.OrdinalIgnoreCase) || User.IsInRole("STAFF");

        var newlyAdded = false;
        if (isAdmin || isStaff)
        {
            newlyAdded = await AdminNotificationSyncService.SyncAsync(_db, userId, isAdmin);
        }
        else
        {
            // Đồng bộ thông báo từ các đơn gần đây nếu chưa có bản ghi Notification tương ứng (Traveler)
            var recentBookings = await _db.Bookings.AsNoTracking()
                .Include(b => b.Station)
                .Where(b => b.UserId == userId && b.Status != BookingStatus.PENDING_PAYMENT)
                .OrderByDescending(b => b.UpdatedAt)
                .Take(12)
                .ToListAsync();

            var existingKeys = await _db.Notifications.AsNoTracking()
                .Where(n => n.UserId == userId && n.Channel == "PUSH" && n.BookingId != null)
                .Select(n => new { n.BookingId, n.NotificationType })
                .ToListAsync();

            var keySet = existingKeys.Select(x => $"{x.BookingId}|{x.NotificationType}").ToHashSet();

            foreach (var b in recentBookings)
            {
                var displayType = b.IsOverdue
                    ? "OVERDUE_ALERT"
                    : b.Status switch
                    {
                        BookingStatus.CONFIRMED => "BOOKING_CONFIRMED",
                        BookingStatus.STORED => "CHECK_IN_STORED",
                        BookingStatus.COMPLETED or BookingStatus.COMPLETED_MANUAL => "BOOKING_COMPLETED",
                        BookingStatus.CANCELLED => "BOOKING_CANCELLED",
                        BookingStatus.NO_SHOW or BookingStatus.EXPIRED => "BOOKING_EXPIRED",
                        _ => "BOOKING_UPDATE"
                    };

                var dbType = displayType switch
                {
                    "BOOKING_CONFIRMED" => "BOOKING_CONFIRMED",
                    "CHECK_IN_STORED" => "STORED_CONFIRM",
                    "OVERDUE_ALERT" => "OVERDUE_START",
                    "BOOKING_COMPLETED" => "COMPLETED",
                    _ => "GENERIC"
                };

                var key = $"{b.Id}|{dbType}";
                if (keySet.Contains(key)) continue;

                var stationName = b.Station?.Name ?? "SmartLocker";
                var (title, body, deepLink) = BuildBookingNotificationCopy(b, displayType, stationName);
                _db.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    BookingId = b.Id,
                    Channel = "PUSH",
                    Status = "SENT",
                    NotificationType = dbType,
                    Title = title,
                    Body = body,
                    DeepLink = deepLink,
                    SentAt = DateTime.UtcNow,
                    CreatedAt = b.UpdatedAt != default ? b.UpdatedAt : b.CreatedAt
                });
                keySet.Add(key);
                newlyAdded = true;
            }

            // Nếu tài khoản chưa từng có thông báo nào, thêm thông báo chào mừng / kích hoạt kênh thông báo
            var hasAnyNotification = newlyAdded || await _db.Notifications.AsNoTracking().AnyAsync(n => n.UserId == userId && n.Channel == "PUSH");
            if (!hasAnyNotification)
            {
                _db.Notifications.Add(new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Channel = "PUSH",
                    Status = "SENT",
                    NotificationType = "GENERIC",
                    Title = "Chào mừng đến với SmartLocker!",
                    Body = "Hệ thống thông báo đã sẵn sàng. Bạn sẽ nhận được cập nhật tức thì khi đặt tủ, gửi đồ, sắp hết giờ hoặc hoàn tiền.",
                    DeepLink = "/find-station",
                    SentAt = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow
                });
                newlyAdded = true;
            }
        }

        if (newlyAdded)
        {
            await _db.SaveChangesAsync();
        }

        var rows = await _db.Notifications.AsNoTracking()
            .Where(n => n.UserId == userId && n.Channel == "PUSH")
            .OrderByDescending(n => n.CreatedAt)
            .Take(30)
            .ToListAsync();

        var items = rows.Select(n =>
        {
            var displayType = ResolveDisplayNotificationType(n);
            var (title, body) = isEn ? LocalizeNotificationToEnglish(n, displayType) : (n.Title, n.Body);
            return new NotificationItemDto
            {
                Id = n.Id,
                BookingId = n.BookingId,
                NotificationType = displayType,
                Title = title,
                Body = body,
                DeepLink = n.DeepLink,
                IsRead = n.ReadAt != null,
                ReadAt = n.ReadAt,
                CreatedAt = n.CreatedAt
            };
        }).ToList();

        var feed = new NotificationFeedResponse
        {
            Items = items,
            UnreadCount = items.Count(i => !i.IsRead)
        };

        return Ok(ApiResponse<NotificationFeedResponse>.SuccessResponse(feed));
    }

    /// <summary>
    /// PATCH /api/notifications/{id}/read — Đánh dấu một thông báo đã đọc
    /// </summary>
    [HttpPatch("{id:guid}/read")]
    public async Task<IActionResult> MarkAsRead(Guid id)
    {
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(ApiResponse<object>.ErrorResponse("Vui lòng đăng nhập"));

        var notif = await _db.Notifications.FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId);
        if (notif == null)
            return NotFound(ApiResponse<object>.ErrorResponse("Không tìm thấy thông báo"));

        if (notif.ReadAt == null)
        {
            notif.ReadAt = DateTime.UtcNow;
            notif.Status = "READ";
            await _db.SaveChangesAsync();
            if (_notifications != null)
            {
                try { await _notifications.NotifyUserNotificationsChangedAsync(userId); } catch { }
            }
        }

        return Ok(ApiResponse<object>.SuccessResponse(new { id = notif.Id, readAt = notif.ReadAt }));
    }

    /// <summary>
    /// PATCH /api/notifications/read-all — Đánh dấu toàn bộ thông báo của người dùng đã đọc
    /// </summary>
    [HttpPatch("read-all")]
    public async Task<IActionResult> MarkAllAsRead()
    {
        var userId = GetUserId();
        if (userId == Guid.Empty)
            return Unauthorized(ApiResponse<object>.ErrorResponse("Vui lòng đăng nhập"));

        var now = DateTime.UtcNow;
        var unread = await _db.Notifications
            .Where(n => n.UserId == userId && n.Channel == "PUSH" && n.ReadAt == null)
            .ToListAsync();

        foreach (var n in unread)
        {
            n.ReadAt = now;
            n.Status = "READ";
        }

        if (unread.Count > 0)
        {
            await _db.SaveChangesAsync();
            if (_notifications != null)
            {
                try { await _notifications.NotifyUserNotificationsChangedAsync(userId); } catch { }
            }
        }

        return Ok(ApiResponse<object>.SuccessResponse(new { markedCount = unread.Count }));
    }

    private static (string title, string body, string deepLink) BuildBookingNotificationCopy(Booking b, string type, string stationName)
    {
        var link = $"/booking-detail?bookingId={b.Id}";
        return type switch
        {
            "OVERDUE_ALERT" => (
                $"Đơn {b.BookingCode} đang quá hạn",
                $"Tủ cỡ {b.Size} tại {stationName} đã quá giờ thuê. Vui lòng thanh toán phụ phí và đến nhận đồ sớm.",
                "/overdue-debt"
            ),
            "BOOKING_CONFIRMED" => (
                $"Đặt tủ {b.BookingCode} thành công",
                $"Đã xác nhận tủ cỡ {b.Size} tại {stationName}. Vé QR & mã PIN đã sẵn sàng để mở tủ.",
                link
            ),
            "CHECK_IN_STORED" => (
                $"Đơn {b.BookingCode} đang gửi đồ",
                $"Bạn đã gửi hành lý tại {stationName}. Hạn lấy đồ: {b.EndAt.ToLocalTime():HH:mm dd/MM}.",
                link
            ),
            "BOOKING_COMPLETED" => (
                $"Hoàn tất đơn {b.BookingCode}",
                $"Bạn đã nhận lại hành lý thành công tại {stationName}. Cảm ơn bạn đã sử dụng SmartLocker!",
                "/my-bookings"
            ),
            "BOOKING_CANCELLED" => (
                $"Đã hủy đơn {b.BookingCode}",
                $"Đơn tại {stationName} đã được hủy. Hệ thống đang đối soát hoàn tiền theo chính sách.",
                "/my-bookings"
            ),
            "BOOKING_EXPIRED" => (
                $"Đơn {b.BookingCode} đã hết hạn giữ chỗ",
                $"Đơn đặt tủ tại {stationName} đã quá thời gian giữ chỗ.",
                "/my-bookings"
            ),
            _ => (
                $"Cập nhật đơn {b.BookingCode}",
                $"Trạng thái đơn tại {stationName} đã được cập nhật.",
                link
            )
        };
    }

    public static string ResolveDisplayNotificationType(Notification n)
    {
        var adminType = AdminNotificationSyncService.ResolveDisplayType(n);
        if (adminType != null) return adminType;

        if (string.Equals(n.DeepLink, "/profile", StringComparison.OrdinalIgnoreCase))
        {
            if (n.Title.Contains("đặt lại", StringComparison.OrdinalIgnoreCase))
                return "SECURITY_PASSWORD_RESET";
            if (n.Title.Contains("Mật khẩu", StringComparison.OrdinalIgnoreCase))
                return "SECURITY_PASSWORD_CHANGED";
            return "SECURITY_PROFILE_UPDATED";
        }

        if (n.NotificationType == "STORED_CONFIRM") return "CHECK_IN_STORED";
        if (n.NotificationType == "OVERDUE_START") return "OVERDUE_ALERT";
        if (n.NotificationType == "COMPLETED") return "BOOKING_COMPLETED";
        if (n.NotificationType == "LOST_ITEM_RESOLVED" || n.Title.Contains("yêu cầu tìm đồ", StringComparison.OrdinalIgnoreCase))
            return "LOST_ITEM_RESOLVED";
        if (n.NotificationType == "GENERIC")
        {
            if (string.Equals(n.DeepLink, "/find-station", StringComparison.OrdinalIgnoreCase))
            {
                if (n.Title.Contains("voucher", StringComparison.OrdinalIgnoreCase)
                    || n.Title.Contains("Ưu đãi", StringComparison.OrdinalIgnoreCase)
                    || n.Title.Contains("mã giảm", StringComparison.OrdinalIgnoreCase))
                    return "PROMO_VOUCHER_NEW";
                return "WELCOME_SYSTEM";
            }
            if (n.Title.Contains("Giữ chỗ tủ 15 phút", StringComparison.OrdinalIgnoreCase))
                return "BOOKING_HOLD_15M";
            if (n.Title.Contains("Gia hạn", StringComparison.OrdinalIgnoreCase))
                return "BOOKING_EXTENDED";
            if (n.Title.Contains("phụ phí quá hạn", StringComparison.OrdinalIgnoreCase))
                return "OVERDUE_SETTLED";
            if (n.Title.Contains("hủy", StringComparison.OrdinalIgnoreCase))
                return "BOOKING_CANCELLED";
            if (n.Title.Contains("hết hạn", StringComparison.OrdinalIgnoreCase))
                return "BOOKING_EXPIRED";
        }

        return n.NotificationType;
    }

    private static (string title, string body) LocalizeNotificationToEnglish(Notification n, string displayType)
    {
        var adminLocalized = AdminNotificationSyncService.TryLocalizeToEnglish(n, displayType);
        if (adminLocalized.HasValue) return adminLocalized.Value;

        return displayType switch
        {
            "WELCOME_SYSTEM" => (
                "Welcome to SmartLocker!",
                "Notifications are active. You will receive instant updates for bookings, check-in, expiry alerts, and refunds."
            ),
            "OVERDUE_ALERT" => (
                "Overdue locker alert",
                "Your locker booking is overdue. Please settle any surcharge and retrieve your luggage soon."
            ),
            "OVERDUE_6H" => (
                "Overdue reminder (6h)",
                "Your locker booking has been overdue for 6 hours. Please settle the surcharge and retrieve your luggage soon."
            ),
            "OVERDUE_24H" => (
                "Overdue reminder (24h)",
                "Your locker booking has been overdue for 24 hours and continues to accrue surcharges. Please pick up your luggage soon."
            ),
            "OVERDUE_48H" => (
                "Overdue reminder (48h)",
                "Your locker booking has been overdue for 48 hours. Please settle the overdue balance and retrieve your luggage."
            ),
            "OVERDUE_72H_WARNING" => (
                "Urgent 72h overdue warning",
                "Your locker has been overdue for over 72 hours. Per policy, staff may unseal and inventory unclaimed items. Please settle the fee immediately."
            ),
            "ABANDON_NOTICE" => (
                "72h unclaimed luggage notice",
                "Your overdue luggage has been sealed/processed under our 72-hour policy. Please view your booking details and contact support."
            ),
            "LOST_ITEM_RESOLVED" => (
                "Lost item report update",
                n.Body
            ),
            "OVERDUE_SETTLED" => (
                "Overdue surcharge settled",
                "Your overdue surcharge has been paid. Please retrieve your luggage within the 15-minute grace window."
            ),
            "BOOKING_CONFIRMED" => (
                "Booking confirmed",
                "Your locker reservation is confirmed. Your QR code & PIN are ready to unlock."
            ),
            "BOOKING_HOLD_15M" => (
                "15-minute locker hold",
                "Your locker is held for 15 minutes. Complete the payment to confirm your booking."
            ),
            "BOOKING_EXTENDED" => (
                "Booking extended",
                "Your locker rental has been extended successfully. Your QR code and offline ticket are updated."
            ),
            "CHECK_IN_STORED" => (
                "Luggage stored in locker",
                "Your luggage is safely stored. You can pick it up early anytime before expiration."
            ),
            "BOOKING_COMPLETED" => (
                "Booking completed",
                "You have picked up your luggage. Thank you for using SmartLocker!"
            ),
            "BOOKING_CANCELLED" => (
                "Booking cancelled",
                "Your booking has been cancelled and is queued for refund reconciliation per policy."
            ),
            "BOOKING_EXPIRED" => (
                "Hold expired",
                "Your reservation hold window has expired."
            ),
            "SECURITY_PASSWORD_CHANGED" => (
                "Password changed",
                "Your SmartLocker account password was just changed. If this wasn't you, contact Hotline 1900 1234 immediately."
            ),
            "SECURITY_PASSWORD_RESET" => (
                "Password reset completed",
                "Your SmartLocker password was just reset via OTP verification."
            ),
            "SECURITY_PROFILE_UPDATED" => (
                "Account profile updated",
                "Your account name or phone number was recently updated."
            ),
            "CHECKIN_REMINDER" => (
                "Check-in reminder",
                "Your 30-minute locker hold window is about to expire. Please check in at the kiosk soon."
            ),
            "EXPIRY_WARNING" => (
                "Rental ending soon",
                "Your locker rental period is ending soon. Extend your booking or pick up your luggage."
            ),
            "PROMO_VOUCHER_NEW" => (
                n.Title.Replace("Ưu đãi mới: Mã ", "New Promo Code: ", StringComparison.OrdinalIgnoreCase),
                n.Body
            ),
            _ => (n.Title, n.Body)
        };
    }
}
