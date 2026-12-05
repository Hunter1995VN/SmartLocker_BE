namespace Infrastructure.Services;

using System.Text.Json;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Đồng bộ thông báo vận hành thời gian thực cho tài khoản Admin và Staff từ các sự kiện thực tế:
/// sự cố an ninh, thiết bị IoT offline, ô tủ bảo trì/lỗi, hành lý bỏ quên 72h, yêu cầu hoàn tiền chờ duyệt,
/// đồ thất lạc, báo cáo đánh giá và đơn quá hạn.
/// </summary>
public static class AdminNotificationSyncService
{
    private sealed class ManualRefundBrief
    {
        public string? Id { get; set; }
        public string? RefundCode { get; set; }
        public string? BookingCode { get; set; }
        public string? CustomerName { get; set; }
        public decimal RequestedAmount { get; set; }
        public string? Status { get; set; }
        public DateTime RequestedAt { get; set; }
    }

    public static async Task<bool> SyncAsync(ISmartLockerDbContext db, Guid userId, bool isAdmin)
    {
        var now = DateTime.UtcNow;
        var existingLinks = await db.Notifications.AsNoTracking()
            .Where(n => n.UserId == userId && n.Channel == "PUSH" && n.DeepLink != null)
            .Select(n => n.DeepLink!)
            .ToListAsync();

        var seenLinks = existingLinks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = false;

        void TryAdd(string deepLink, string notifType, string title, string body, DateTime createdAt, Guid? bookingId = null)
        {
            var safeLink = Truncate(deepLink, 480);
            if (!seenLinks.Add(safeLink)) return;

            db.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                BookingId = bookingId,
                Channel = "PUSH",
                Status = "SENT",
                NotificationType = notifType,
                Title = Truncate(title, 190),
                Body = Truncate(body, 1000),
                DeepLink = safeLink,
                SentAt = now,
                CreatedAt = createdAt == default ? now : createdAt
            });
            added = true;
        }

        // 1. Sự cố an ninh đang mở / đang xử lý
        var incidents = await db.SecurityIncidents.AsNoTracking()
            .Include(i => i.Station)
            .Include(i => i.Locker)
            .Where(i => i.Status == IncidentStatus.OPEN || i.Status == IncidentStatus.IN_PROGRESS)
            .OrderByDescending(i => i.CreatedAt)
            .Take(8)
            .ToListAsync();

        foreach (var inc in incidents)
        {
            var stationName = inc.Station?.Name ?? "SmartLocker";
            var lockerCode = inc.Locker?.LockerCode ?? "Tủ";
            TryAdd(
                $"/admin?menu=incidents&ref={inc.Id}",
                "INCIDENT_ALERT",
                $"Sự cố {inc.IncidentCode} ({inc.Severity})",
                $"[{stationName} · {lockerCode}] {inc.Description}",
                inc.CreatedAt,
                inc.BookingId);
        }

        // 2. Thiết bị IoT mất kết nối / heartbeat quá 2 phút
        var heartbeatCutoff = now.AddMinutes(-2);
        var offlineDevices = await db.IoTDevices.AsNoTracking()
            .Include(d => d.Station)
            .Where(d => d.ConnectivityStatus == "OFFLINE"
                || d.ConnectivityStatus == "DEGRADED"
                || d.LastSeenAt == null
                || d.LastSeenAt < heartbeatCutoff)
            .OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt)
            .Take(6)
            .ToListAsync();

        foreach (var dev in offlineDevices)
        {
            var seenTag = (dev.LastSeenAt ?? dev.CreatedAt).ToString("yyyyMMddHHmm");
            var stationLabel = FormatStationLabel(dev.Station?.Name);
            var statusNote = dev.ConnectivityStatus == "DEGRADED"
                ? "kết nối không ổn định (DEGRADED)"
                : dev.LastSeenAt == null
                    ? "chưa ghi nhận heartbeat"
                    : "quá hạn heartbeat / OFFLINE";
            TryAdd(
                $"/admin?menu=devices&ref={dev.Id}&at={seenTag}",
                "INCIDENT_ALERT",
                $"Thiết bị IoT {dev.DeviceCode} mất kết nối",
                $"{stationLabel} đang {statusNote}. Kiểm tra nguồn điện hoặc Wi-Fi.",
                dev.LastSeenAt ?? dev.UpdatedAt);
        }

        // 3. Ngăn tủ ở trạng thái Bảo trì / Vô hiệu hóa / Lỗi sức khỏe
        var alertLockers = await db.Lockers.AsNoTracking()
            .Include(l => l.Station)
            .Where(l => l.BusinessStatus == LockerBusinessStatus.MAINTENANCE
                || l.BusinessStatus == LockerBusinessStatus.DISABLED
                || l.HealthStatus != LockerHealthStatus.HEALTHY)
            .OrderByDescending(l => l.UpdatedAt)
            .Take(6)
            .ToListAsync();

        foreach (var locker in alertLockers)
        {
            var stationLabel = FormatStationLabel(locker.Station?.Name);
            var note = string.IsNullOrWhiteSpace(locker.Notes) ? "" : $" Lý do: {locker.Notes}";
            TryAdd(
                $"/admin?menu=lockers&ref={locker.Id}&upd={locker.UpdatedAt:yyyyMMddHHmmss}",
                "GENERIC",
                $"Ngăn tủ {locker.LockerCode} ({locker.BusinessStatus})",
                $"{stationLabel} · Sức khỏe: {locker.HealthStatus}.{note}",
                locker.UpdatedAt);
        }

        // 4. Hành lý bỏ quên >72h cần lập hồ sơ / duyệt 4 mắt
        var abandonedRecords = await db.AbandonedPropertyRecords.AsNoTracking()
            .Include(a => a.Station)
            .Include(a => a.Locker)
            .Where(a => a.Status == AbandonedPropertyStatus.REPORTED || a.Status == AbandonedPropertyStatus.PENDING_APPROVAL)
            .OrderByDescending(a => a.ReportedAt)
            .Take(6)
            .ToListAsync();

        foreach (var rec in abandonedRecords)
        {
            var stationLabel = FormatStationLabel(rec.Station?.Name);
            var lockerCode = rec.Locker?.LockerCode ?? "—";
            var title = isAdmin && rec.Status == AbandonedPropertyStatus.PENDING_APPROVAL
                ? $"Chờ Admin duyệt 4 mắt: {rec.RecordCode}"
                : $"Hồ sơ hành lý quá hạn 72h: {rec.RecordCode}";
            TryAdd(
                $"/admin?menu=abandoned&ref={rec.Id}&st={rec.Status}",
                "ABANDON_NOTICE",
                title,
                $"{stationLabel} · Ngăn {lockerCode} (quá hạn {rec.OverdueHours}h).",
                rec.ReportedAt,
                rec.BookingId);
        }

        // 5. Yêu cầu hoàn tiền thủ công đang chờ duyệt
        var refundSnapshots = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == "MANUAL_REFUND_META" && a.TargetEntity == "ManualRefundOrder" && a.TargetId != null && a.Details != null)
            .OrderByDescending(a => a.CreatedAt)
            .Take(40)
            .ToListAsync();

        foreach (var grp in refundSnapshots.GroupBy(a => a.TargetId!).Take(6))
        {
            var latest = grp.First();
            try
            {
                var item = JsonSerializer.Deserialize<ManualRefundBrief>(latest.Details!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (item == null || !string.Equals(item.Status, "PENDING_APPROVAL", StringComparison.OrdinalIgnoreCase))
                    continue;

                var titlePrefix = isAdmin ? "Chờ Admin duyệt hoàn tiền" : "Phiếu hoàn tiền chờ duyệt";
                TryAdd(
                    $"/admin?menu=refunds&ref={latest.TargetId}",
                    "GENERIC",
                    $"{titlePrefix}: {item.RefundCode}",
                    $"Đơn {item.BookingCode} · Khách {item.CustomerName} · Số tiền {item.RequestedAmount:N0}đ.",
                    item.RequestedAt == default ? latest.CreatedAt : item.RequestedAt);
            }
            catch
            {
                // Ignore malformed snapshot JSON
            }
        }

        // 5b. Yêu cầu hoàn tiền tự động phát sinh từ khách hủy đơn (PaymentKind.REFUND + PENDING)
        var pendingCancelRefunds = await db.Payments.AsNoTracking()
            .Include(p => p.Booking)
                .ThenInclude(b => b.User)
            .Where(p => p.Kind == PaymentKind.REFUND && p.Status == PaymentStatus.PENDING)
            .OrderByDescending(p => p.CreatedAt)
            .Take(6)
            .ToListAsync();

        foreach (var pr in pendingCancelRefunds)
        {
            var bkCode = pr.Booking?.BookingCode ?? "";
            var cusName = pr.Booking?.User?.FullName ?? "Khách hàng";
            TryAdd(
                $"/admin?menu=refund-requests&ref={pr.Id}",
                "GENERIC",
                $"Yêu cầu hoàn tiền đơn hủy: #{bkCode}",
                $"Mã hoàn {pr.OrderCode} · Khách {cusName} · Số tiền {pr.Amount:N0}đ đang chờ Admin duyệt.",
                pr.CreatedAt,
                pr.BookingId);
        }

        // 6. Yêu cầu tìm đồ thất lạc đang mở
        var lostItems = await db.LostItemReports.AsNoTracking()
            .Include(x => x.Booking)
            .Where(x => x.Status == "OPEN")
            .OrderByDescending(x => x.CreatedAt)
            .Take(5)
            .ToListAsync();

        foreach (var lost in lostItems)
        {
            var code = lost.Booking?.BookingCode ?? "";
            TryAdd(
                $"/admin?menu=incidents&ref=lost-{lost.Id}",
                "INCIDENT_ALERT",
                $"Yêu cầu tìm đồ thất lạc · Đơn {code}",
                lost.Description,
                lost.CreatedAt,
                lost.BookingId);
        }

        // 7. Báo cáo đánh giá trạm chờ kiểm duyệt (chỉ dành cho Admin)
        if (isAdmin)
        {
            var reviewReports = await db.StationReviewReports.AsNoTracking()
                .Where(r => r.ResolvedAt == null)
                .OrderByDescending(r => r.CreatedAt)
                .Take(5)
                .ToListAsync();

            foreach (var rep in reviewReports)
            {
                TryAdd(
                    $"/admin?menu=reviews&ref={rep.Id}",
                    "GENERIC",
                    "Báo cáo đánh giá trạm chờ xử lý",
                    $"Lý do: {rep.Reason}",
                    rep.CreatedAt);
            }
        }

        // 8. Đơn đang quá hạn chưa lấy đồ
        var overdueBookings = await db.Bookings.AsNoTracking()
            .Include(b => b.Station)
            .Where(b => b.IsOverdue && (b.Status == BookingStatus.STORED || b.Status == BookingStatus.CONFIRMED))
            .OrderByDescending(b => b.UpdatedAt)
            .Take(5)
            .ToListAsync();

        foreach (var b in overdueBookings)
        {
            var stationLabel = FormatStationLabel(b.Station?.Name);
            TryAdd(
                $"/admin?menu=bookings&ref={b.Id}&ov=1",
                "OVERDUE_72H_WARNING",
                $"Đơn {b.BookingCode} đang quá hạn",
                $"{stationLabel} · Tủ cỡ {b.Size}. Cần theo dõi thu phụ phí hoặc niêm phong.",
                b.OverdueSince ?? b.UpdatedAt,
                b.Id);
        }

        // 9. Phiếu bảo trì thiết bị / ngăn tủ (ưu tiên ticket gán cho Staff đang đăng nhập)
        var maintenanceQuery = db.MaintenanceTickets.AsNoTracking()
            .Include(t => t.Station)
            .Include(t => t.Locker)
            .Include(t => t.IoTDevice)
            .Where(t => t.Status == MaintenanceStatus.OPEN
                || t.Status == MaintenanceStatus.ASSIGNED
                || t.Status == MaintenanceStatus.IN_PROGRESS);

        if (!isAdmin)
        {
            maintenanceQuery = maintenanceQuery.Where(t => t.AssignedStaffId == userId || t.AssignedStaffId == null);
        }

        var maintenanceTickets = await maintenanceQuery
            .OrderByDescending(t => t.AssignedStaffId == userId)
            .ThenByDescending(t => t.CreatedAt)
            .Take(6)
            .ToListAsync();

        foreach (var ticket in maintenanceTickets)
        {
            var stationLabel = FormatStationLabel(ticket.Station?.Name);
            var targetLabel = ticket.Locker != null
                ? $"Ngăn {ticket.Locker.LockerCode}"
                : ticket.IoTDevice != null
                    ? $"Thiết bị {ticket.IoTDevice.DeviceCode}"
                    : "Trạm";
            var isAssignedToMe = !isAdmin && ticket.AssignedStaffId == userId;
            var title = isAssignedToMe
                ? $"Phiếu bảo trì được giao: {ticket.TicketCode} ({ticket.Priority})"
                : $"Phiếu bảo trì {ticket.TicketCode} ({ticket.Priority})";
            var targetMenu = ticket.IoTDeviceId != null ? "devices" : "lockers";
            TryAdd(
                $"/admin?menu={targetMenu}&ref=mt-{ticket.Id}&st={ticket.Status}",
                "GENERIC",
                title,
                $"{stationLabel} · {targetLabel}: {ticket.IssueDescription}",
                ticket.CreatedAt);
        }

        // 10. Khách hàng có dư nợ quá hạn cần theo dõi thu hồi
        var debtors = await db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.TRAVELER && u.OverdueDebt > 0 && u.DeletedAt == null)
            .OrderByDescending(u => u.UpdatedAt)
            .Take(5)
            .ToListAsync();

        foreach (var debtor in debtors)
        {
            TryAdd(
                $"/admin?menu=debt&ref={debtor.Id}&amt={(long)debtor.OverdueDebt}",
                "OVERDUE_72H_WARNING",
                $"Khách hàng có dư nợ quá hạn: {debtor.FullName}",
                $"Số dư nợ: {debtor.OverdueDebt:N0}đ · Email: {debtor.Email}. Cần theo dõi thu hồi trước khi mở khóa lại.",
                debtor.UpdatedAt == default ? now : debtor.UpdatedAt);
        }

        // 11. Thông báo sẵn sàng nếu chưa có thông báo nào
        var hasAny = added || await db.Notifications.AsNoTracking().AnyAsync(n => n.UserId == userId && n.Channel == "PUSH");
        if (!hasAny)
        {
            TryAdd(
                "/admin?menu=dashboard",
                "GENERIC",
                isAdmin ? "Trung tâm thông báo Quản trị viên đã sẵn sàng" : "Trung tâm thông báo Nhân viên vận hành đã sẵn sàng",
                "Cảnh báo sự cố, thiết bị IoT offline, tủ bảo trì, hành lý quá hạn 72h và yêu cầu duyệt sẽ hiển thị tại đây.",
                now);
        }

        return added;
    }

    public static string? ResolveDisplayType(Notification n)
    {
        var link = n.DeepLink;
        if (string.IsNullOrWhiteSpace(link) || !link.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(n.NotificationType, "INCIDENT_ALERT", StringComparison.OrdinalIgnoreCase)
                && n.Title.Contains("Thiết bị IoT", StringComparison.OrdinalIgnoreCase))
            {
                return "ADMIN_DEVICE_OFFLINE";
            }
            return null;
        }

        if (link.Contains("ref=mt-", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_MAINTENANCE";
        if (link.Contains("menu=incidents", StringComparison.OrdinalIgnoreCase))
            return link.Contains("ref=lost-", StringComparison.OrdinalIgnoreCase) ? "ADMIN_LOST_ITEM" : "ADMIN_INCIDENT";
        if (link.Contains("menu=devices", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_DEVICE_OFFLINE";
        if (link.Contains("menu=lockers", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_LOCKER_ALERT";
        if (link.Contains("menu=abandoned", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_ABANDONED";
        if (link.Contains("menu=refund-requests", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_REFUND_REQUEST";
        if (link.Contains("menu=refunds", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_MANUAL_REFUND";
        if (link.Contains("menu=reviews", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_REVIEW_REPORT";
        if (link.Contains("menu=debt", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_OVERDUE_DEBT";
        if (link.Contains("menu=bookings", StringComparison.OrdinalIgnoreCase))
            return "ADMIN_OVERDUE_BOOKING";

        return "ADMIN_SYSTEM";
    }

    public static (string Title, string Body)? TryLocalizeToEnglish(Notification n, string displayType)
    {
        return displayType switch
        {
            "ADMIN_INCIDENT" => (n.Title.Replace("Sự cố ", "Incident "), n.Body),
            "ADMIN_LOST_ITEM" => (n.Title.Replace("Yêu cầu tìm đồ thất lạc · Đơn ", "Lost item report · Booking "), n.Body),
            "ADMIN_DEVICE_OFFLINE" => (n.Title.Replace("Thiết bị IoT ", "IoT Device ").Replace(" mất kết nối", " offline"), n.Body),
            "ADMIN_LOCKER_ALERT" => (n.Title.Replace("Ngăn tủ ", "Locker "), n.Body),
            "ADMIN_ABANDONED" => (n.Title.Replace("Chờ Admin duyệt 4 mắt: ", "Pending 4-eyes approval: ").Replace("Hồ sơ hành lý quá hạn 72h: ", "72h abandoned luggage: "), n.Body),
            "ADMIN_REFUND_REQUEST" => (
                n.Title.Replace("Yêu cầu hoàn tiền đơn hủy: ", "Pending cancellation refund: "),
                n.Body
                    .Replace("Mã hoàn ", "Refund code ")
                    .Replace(" · Khách ", " · Customer ")
                    .Replace(" · Số tiền ", " · Amount ")
                    .Replace(" đang chờ Admin duyệt.", " is pending Admin approval.")
            ),
            "ADMIN_MANUAL_REFUND" => (n.Title.Replace("Chờ Admin duyệt hoàn tiền: ", "Pending refund approval: ").Replace("Phiếu hoàn tiền chờ duyệt: ", "Pending refund request: "), n.Body),
            "ADMIN_REVIEW_REPORT" => ("Station review report pending moderation", n.Body),
            "ADMIN_MAINTENANCE" => (n.Title.Replace("Phiếu bảo trì được giao: ", "Assigned maintenance ticket: ").Replace("Phiếu bảo trì ", "Maintenance ticket "), n.Body),
            "ADMIN_OVERDUE_DEBT" => (n.Title.Replace("Khách hàng có dư nợ quá hạn: ", "Customer overdue debt: "), n.Body),
            "ADMIN_OVERDUE_BOOKING" => (n.Title.Replace("Đơn ", "Booking ").Replace(" đang quá hạn", " is overdue"), n.Body),
            "ADMIN_SYSTEM" => (
                "Operations Notification Center is active",
                "Security incidents, offline IoT controllers, locker alerts, 72h abandoned luggage, and approval requests will appear here."
            ),
            _ => null
        };
    }

    private static string FormatStationLabel(string? stationName)
    {
        var name = string.IsNullOrWhiteSpace(stationName) ? "SmartLocker" : stationName.Trim();
        return name.StartsWith("Trạm", StringComparison.OrdinalIgnoreCase) ? name : $"Trạm {name}";
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength) return value;
        return value[..(maxLength - 1)] + "…";
    }
}
