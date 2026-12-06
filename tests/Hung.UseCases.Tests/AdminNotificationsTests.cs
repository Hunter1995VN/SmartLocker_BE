using System.Security.Claims;
using System.Text.Json;
using API.Controllers;
using Application.DTOs.Common;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class AdminNotificationsTests : IDisposable
{
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => db.Dispose();

    private NotificationsController ControllerFor(User user, ILockerNotificationService? notifications = null)
    {
        var claims = new[]
        {
            new Claim("uid", user.Id.ToString()),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
        };
        return new NotificationsController(db, notifications)
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Unit"))
                }
            }
        };
    }

    private static NotificationsController.NotificationFeedResponse FeedOf(IActionResult actionResult)
    {
        var ok = Assert.IsType<OkObjectResult>(actionResult);
        var resp = Assert.IsType<ApiResponse<NotificationsController.NotificationFeedResponse>>(ok.Value);
        Assert.True(resp.Success);
        return resp.Data!;
    }

    private (User admin, User staff, User traveler) SeedOperationalEvents()
    {
        var admin = new User { Id = Guid.NewGuid(), FullName = "Admin One", Email = "admin@sl.vn", Phone = "0900000001", Role = UserRole.ADMIN, Status = UserStatus.ACTIVE };
        var staff = new User { Id = Guid.NewGuid(), FullName = "Staff One", Email = "staff@sl.vn", Phone = "0900000002", Role = UserRole.STAFF, Status = UserStatus.ACTIVE };
        var traveler = new User { Id = Guid.NewGuid(), FullName = "Traveler One", Email = "tv@sl.vn", Phone = "0900000003", Role = UserRole.TRAVELER, Status = UserStatus.ACTIVE };

        var station = new Station { Id = Guid.NewGuid(), Name = "FPT Da Nang", Address = "FPT City", Status = StationStatus.ACTIVE };
        var offlineDevice = new IoTDevice
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            DeviceCode = "ESP-OFF-01",
            ConnectivityStatus = "OFFLINE",
            LastSeenAt = DateTime.UtcNow.AddMinutes(-10),
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-10),
        };
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            IoTDeviceId = offlineDevice.Id,
            LockerCode = "S-05",
            Size = LockerSize.S,
            BusinessStatus = LockerBusinessStatus.MAINTENANCE,
            HealthStatus = LockerHealthStatus.WARNING,
            Notes = "Kẹt chốt cơ học",
            UpdatedAt = DateTime.UtcNow,
        };
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-OVD-01",
            UserId = traveler.Id,
            StationId = station.Id,
            LockerId = locker.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            IsOverdue = true,
            OverdueSince = DateTime.UtcNow.AddHours(-2),
            StartAt = DateTime.UtcNow.AddHours(-5),
            EndAt = DateTime.UtcNow.AddHours(-2),
            CreatedAt = DateTime.UtcNow.AddHours(-5),
            UpdatedAt = DateTime.UtcNow,
        };
        var incident = new SecurityIncident
        {
            Id = Guid.NewGuid(),
            IncidentCode = "INC-001",
            StationId = station.Id,
            LockerId = locker.Id,
            BookingId = booking.Id,
            ReportedByUserId = staff.Id,
            Type = IncidentType.DOOR_JAMMED,
            Status = IncidentStatus.OPEN,
            Severity = "HIGH",
            Description = "Cửa tủ không bật chốt",
            CreatedAt = DateTime.UtcNow,
        };
        var abandoned = new AbandonedPropertyRecord
        {
            Id = Guid.NewGuid(),
            RecordCode = "ABN-72H-01",
            BookingId = booking.Id,
            LockerId = locker.Id,
            StationId = station.Id,
            OverdueHours = 76,
            ItemDescription = "Vali đen",
            StaffWitnessId = staff.Id,
            Status = AbandonedPropertyStatus.PENDING_APPROVAL,
            ReportedAt = DateTime.UtcNow,
        };
        var lostItem = new LostItemReport
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Description = "Quên tai nghe trong ngăn tủ",
            Status = "OPEN",
            CreatedAt = DateTime.UtcNow,
        };
        var reviewReport = new StationReviewReport
        {
            Id = Guid.NewGuid(),
            ReviewId = Guid.NewGuid(),
            ReporterId = traveler.Id,
            Reason = "Ngôn từ không phù hợp",
            CreatedAt = DateTime.UtcNow,
        };
        var refundAudit = new AuditLog
        {
            Action = "MANUAL_REFUND_META",
            TargetEntity = "ManualRefundOrder",
            TargetId = "MR-001",
            Details = JsonSerializer.Serialize(new
            {
                Id = "MR-001",
                RefundCode = "RF-2026-001",
                BookingCode = "BK-OVD-01",
                CustomerName = "Traveler One",
                RequestedAmount = 50000m,
                Status = "PENDING_APPROVAL",
                RequestedAt = DateTime.UtcNow,
            }),
            CreatedAt = DateTime.UtcNow,
        };

        db.AddRange(admin, staff, traveler, station, offlineDevice, locker, booking, incident, abandoned, lostItem, reviewReport, refundAudit);
        db.SaveChanges();
        return (admin, staff, traveler);
    }

    [Fact]
    public async Task AdminReceivesAllOperationalAlertsWithoutDuplicates()
    {
        var (admin, _, _) = SeedOperationalEvents();
        var controller = ControllerFor(admin);

        var first = FeedOf(await controller.GetNotifications());
        Assert.Equal(8, first.Items.Count);
        Assert.Equal(8, first.UnreadCount);

        var types = first.Items.Select(i => i.NotificationType).ToHashSet();
        Assert.Contains("ADMIN_INCIDENT", types);
        Assert.Contains("ADMIN_DEVICE_OFFLINE", types);
        Assert.Contains("ADMIN_LOCKER_ALERT", types);
        Assert.Contains("ADMIN_ABANDONED", types);
        Assert.Contains("ADMIN_MANUAL_REFUND", types);
        Assert.Contains("ADMIN_LOST_ITEM", types);
        Assert.Contains("ADMIN_REVIEW_REPORT", types);
        Assert.Contains("ADMIN_OVERDUE_BOOKING", types);

        // Second poll does not duplicate any alerts
        var second = FeedOf(await controller.GetNotifications());
        Assert.Equal(8, second.Items.Count);
    }

    [Fact]
    public async Task StaffReceivesOperationalAlertsExceptAdminReviewModeration_AndReadStateIsPerUser()
    {
        var (admin, staff, _) = SeedOperationalEvents();
        var adminCtrl = ControllerFor(admin);
        var staffCtrl = ControllerFor(staff);

        var staffFeed = FeedOf(await staffCtrl.GetNotifications());
        Assert.Equal(7, staffFeed.Items.Count);
        Assert.DoesNotContain(staffFeed.Items, i => i.NotificationType == "ADMIN_REVIEW_REPORT");

        var adminFeed = FeedOf(await adminCtrl.GetNotifications());
        Assert.Equal(8, adminFeed.Items.Count);

        // Staff marks one item read; Admin's unread count stays intact
        var firstStaffItem = staffFeed.Items[0];
        Assert.IsType<OkObjectResult>(await staffCtrl.MarkAsRead(firstStaffItem.Id));

        var staffAfterOne = FeedOf(await staffCtrl.GetNotifications());
        Assert.Equal(6, staffAfterOne.UnreadCount);

        var adminStillUnread = FeedOf(await adminCtrl.GetNotifications());
        Assert.Equal(8, adminStillUnread.UnreadCount);

        // Staff marks all read
        Assert.IsType<OkObjectResult>(await staffCtrl.MarkAllAsRead());
        var staffAllRead = FeedOf(await staffCtrl.GetNotifications());
        Assert.Equal(0, staffAllRead.UnreadCount);
        Assert.Equal(8, FeedOf(await adminCtrl.GetNotifications()).UnreadCount);
    }

    [Fact]
    public async Task EmptyOperationalStateProducesWelcomeNotificationForAdminOrStaff()
    {
        var staff = new User { Id = Guid.NewGuid(), FullName = "Staff Two", Email = "staff2@sl.vn", Phone = "0900000009", Role = UserRole.STAFF, Status = UserStatus.ACTIVE };
        db.Users.Add(staff);
        db.SaveChanges();

        var feed = FeedOf(await ControllerFor(staff).GetNotifications("en"));
        var item = Assert.Single(feed.Items);
        Assert.Equal("ADMIN_SYSTEM", item.NotificationType);
        Assert.Equal("Operations Notification Center is active", item.Title);
    }

    [Fact]
    public async Task StaffReceivesAssignedMaintenanceAndOverdueDebtAlerts_WhileFilteringOtherStaffTickets()
    {
        var (_, staff, traveler) = SeedOperationalEvents();
        var otherStaff = new User { Id = Guid.NewGuid(), FullName = "Staff Other", Email = "other@sl.vn", Phone = "0900000010", Role = UserRole.STAFF, Status = UserStatus.ACTIVE };
        traveler.OverdueDebt = 85000m;
        traveler.UpdatedAt = DateTime.UtcNow;

        var stationId = await db.Stations.Select(s => s.Id).FirstAsync();
        var myTicket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            TicketCode = "MT-101",
            StationId = stationId,
            ReportedByUserId = staff.Id,
            AssignedStaffId = staff.Id,
            IssueDescription = "Thay khóa điện tử ngăn S-05",
            Status = MaintenanceStatus.ASSIGNED,
            Priority = "HIGH",
            CreatedAt = DateTime.UtcNow,
        };
        var othersTicket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            TicketCode = "MT-102",
            StationId = stationId,
            ReportedByUserId = staff.Id,
            AssignedStaffId = otherStaff.Id,
            IssueDescription = "Ticket của nhân viên khác",
            Status = MaintenanceStatus.ASSIGNED,
            Priority = "LOW",
            CreatedAt = DateTime.UtcNow,
        };

        db.AddRange(otherStaff, myTicket, othersTicket);
        db.SaveChanges();

        var feed = FeedOf(await ControllerFor(staff).GetNotifications());
        var maintenanceItems = feed.Items.Where(i => i.NotificationType == "ADMIN_MAINTENANCE").ToList();
        Assert.Single(maintenanceItems);
        Assert.Contains("MT-101", maintenanceItems[0].Title);
        Assert.Contains("được giao", maintenanceItems[0].Title);

        Assert.Contains(feed.Items, i => i.NotificationType == "ADMIN_OVERDUE_DEBT" && i.Title.Contains("Traveler One"));
    }

    [Fact]
    public async Task MarkReadAndUserAlert_PushRealtimeSignalRNotifications()
    {
        var (_, staff, traveler) = SeedOperationalEvents();
        var mockNotif = new Mock<ILockerNotificationService>();
        var ctrl = ControllerFor(staff, mockNotif.Object);

        var feed = FeedOf(await ctrl.GetNotifications());
        Assert.True(feed.UnreadCount > 1);

        Assert.IsType<OkObjectResult>(await ctrl.MarkAsRead(feed.Items[0].Id));
        mockNotif.Verify(n => n.NotifyUserNotificationsChangedAsync(staff.Id, It.IsAny<CancellationToken>()), Times.Once);

        Assert.IsType<OkObjectResult>(await ctrl.MarkAllAsRead());
        mockNotif.Verify(n => n.NotifyUserNotificationsChangedAsync(staff.Id, It.IsAny<CancellationToken>()), Times.Exactly(2));

        var afterAll = FeedOf(await ctrl.GetNotifications());
        Assert.Equal(0, afterAll.UnreadCount);

        var smtpMock = new Mock<IOptionsSnapshot<SmtpSettings>>();
        smtpMock.Setup(s => s.Value).Returns(new SmtpSettings());
        var alertSvc = new UserAlertService(db, smtpMock.Object, NullLogger<UserAlertService>.Instance, mockNotif.Object);
        await alertSvc.NotifyUserAsync(
            traveler.Id,
            UserAlertCategory.BookingConfirm,
            "BOOKING_CONFIRMED",
            "Đặt tủ thành công",
            "Vé QR sẵn sàng",
            "Booking confirmed",
            "QR ready");

        mockNotif.Verify(n => n.NotifyUserNotificationsChangedAsync(traveler.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void LegacyIoTIncidentNotificationWithoutAdminDeepLink_ResolvesAsDeviceOffline()
    {
        var n = new Notification
        {
            Id = Guid.NewGuid(),
            NotificationType = "INCIDENT_ALERT",
            Title = "Thiết bị IoT SIM-MQTT-001 mất kết nối",
            DeepLink = null
        };
        Assert.Equal("ADMIN_DEVICE_OFFLINE", AdminNotificationSyncService.ResolveDisplayType(n));
    }

    [Fact]
    public async Task PendingCancellationRefund_AppearsInAdminFeedAndApprovingNotifiesTraveler()
    {
        var (admin, _, traveler) = SeedOperationalEvents();
        var station = new Station { Id = Guid.NewGuid(), Name = "Dragon Bridge Station", Address = "Da Nang", Status = StationStatus.ACTIVE };
        var locker = new Locker { Id = Guid.NewGuid(), StationId = station.Id, LockerCode = "C-01", Size = LockerSize.M };
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-REF-001",
            UserId = traveler.Id,
            StationId = station.Id,
            LockerId = locker.Id,
            Size = LockerSize.M,
            Status = BookingStatus.CANCELLED,
            BaseAmount = 45000m,
            CancellationReason = "Change of plans",
            CancelPolicyRate = 1.00m
        };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Kind = PaymentKind.REFUND,
            Status = PaymentStatus.PENDING,
            Amount = 45000m,
            OrderCode = "REF-ABC123456789",
            Gateway = "PAYOS",
            CreatedAt = DateTime.UtcNow
        };
        db.AddRange(station, locker, booking, refundPayment);
        await db.SaveChangesAsync();

        var feed = FeedOf(await ControllerFor(admin).GetNotifications());
        var item = Assert.Single(feed.Items, i => i.NotificationType == "ADMIN_REFUND_REQUEST");
        Assert.Contains("BK-REF-001", item.Title);
        Assert.Equal($"/admin?menu=refund-requests&ref={refundPayment.Id}", item.DeepLink);

        var alertMock = new Mock<IUserAlertService>();
        var opsNotifMock = new Mock<ILockerNotificationService>();
        var refundSvc = new AdminRefundService(db, NullLogger<AdminRefundService>.Instance, alertMock.Object, opsNotifMock.Object);

        // Khách khai báo tài khoản nhận tiền, admin duyệt (chưa phải đã hoàn tiền), rồi xác nhận đã chuyển khoản.
        var customerSvc = new CustomerRefundService(db, NullLogger<CustomerRefundService>.Instance);
        Assert.True((await customerSvc.SubmitDestinationAsync(traveler.Id, booking.Id, new Application.DTOs.Refund.RefundDestinationInput
        {
            BankBin = "970436", BankName = "Vietcombank", AccountNumber = "0011223344", AccountHolder = "TRAVELER ONE"
        })).Success);

        var res = await refundSvc.ApproveRefundAsync(refundPayment.Id, admin.Id, new Application.DTOs.Admin.ProcessRefundRequest { Note = "Approved" });
        Assert.True(res.Success);
        Assert.Equal(PaymentStatus.PENDING, refundPayment.Status);

        var transferred = await refundSvc.ConfirmTransferAsync(refundPayment.Id, admin.Id,
            new Application.DTOs.Refund.ConfirmRefundTransferRequest { TransferReference = "FT26340999" });
        Assert.True(transferred.Success);
        Assert.Equal(PaymentStatus.PAID, refundPayment.Status);

        alertMock.Verify(a => a.NotifyUserAsync(
            traveler.Id,
            UserAlertCategory.RefundUpdate,
            "REFUND_APPROVED",
            It.Is<string>(t => t.Contains("BK-REF-001")),
            It.IsAny<string>(),
            It.Is<string>(t => t.Contains("BK-REF-001")),
            It.Is<string>(b => b.Contains("45,000") && b.Contains("REF-ABC123456789") && b.Contains("FT26340999")),
            booking.Id,
            $"/booking-detail?bookingId={booking.Id}",
            It.IsAny<CancellationToken>()), Times.Once);

        // Duyệt và xác nhận chuyển khoản đều làm mới chuông thông báo của bộ phận vận hành.
        opsNotifMock.Verify(n => n.NotifyOpsNotificationsChangedAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RejectingCancellationRefund_NotifiesTravelerWithOperatorNote()
    {
        var (admin, _, traveler) = SeedOperationalEvents();
        var station = new Station { Id = Guid.NewGuid(), Name = "Airport T1", Address = "Da Nang", Status = StationStatus.ACTIVE };
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-REF-002",
            UserId = traveler.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CANCELLED,
            BaseAmount = 20000m
        };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Kind = PaymentKind.REFUND,
            Status = PaymentStatus.PENDING,
            Amount = 10000m,
            OrderCode = "REF-REJECT0001",
            Gateway = "PAYOS",
            CreatedAt = DateTime.UtcNow
        };
        db.AddRange(station, booking, refundPayment);
        await db.SaveChangesAsync();

        var alertMock = new Mock<IUserAlertService>();
        var opsNotifMock = new Mock<ILockerNotificationService>();
        var refundSvc = new AdminRefundService(db, NullLogger<AdminRefundService>.Instance, alertMock.Object, opsNotifMock.Object);

        var res = await refundSvc.RejectRefundAsync(refundPayment.Id, admin.Id, new Application.DTOs.Admin.ProcessRefundRequest { Note = "Exceeded daily limit" });
        Assert.True(res.Success);
        Assert.Equal(PaymentStatus.FAILED, refundPayment.Status);

        alertMock.Verify(a => a.NotifyUserAsync(
            traveler.Id,
            UserAlertCategory.RefundUpdate,
            "REFUND_REJECTED",
            It.Is<string>(t => t.Contains("BK-REF-002")),
            It.Is<string>(b => b.Contains("Exceeded daily limit")),
            It.Is<string>(t => t.Contains("BK-REF-002")),
            It.Is<string>(b => b.Contains("Exceeded daily limit") && b.Contains("REF-REJECT0001")),
            booking.Id,
            $"/booking-detail?bookingId={booking.Id}",
            It.IsAny<CancellationToken>()), Times.Once);

        opsNotifMock.Verify(n => n.NotifyOpsNotificationsChangedAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
