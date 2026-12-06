using System.Security.Claims;
using API.Controllers;
using API.Controllers.Admin;
using Application.DTOs.Support;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.BackgroundJobs;
using Infrastructure.Data;
using Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

/// <summary>
/// Tìm đồ thất lạc giai đoạn 1: nhận việc → tìm thấy (ảnh + nơi cất) → khách xác nhận →
/// trả qua tủ (PIN một lần, tự hoàn tất khi đơn trả đồ COMPLETED) hoặc tại quầy (mã 6 số) → quá hạn chuyển biên bản bỏ quên.
/// </summary>
public class LostItemWorkflowTests : IDisposable
{
    private const string ValidPng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IAccessPinProtector> protector = new();
    private readonly Mock<IMqttPublishService> mqtt = new();
    private readonly Mock<ILostItemEmailNotifier> mail = new();
    private readonly LostItemWorkflowService service;
    private readonly Guid stationId = Guid.NewGuid();
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid staff = Guid.NewGuid();
    private readonly Guid originalLockerId = Guid.NewGuid();
    private readonly Guid returnLockerId = Guid.NewGuid();
    private readonly Guid bookingId = Guid.NewGuid();
    private readonly Guid reportId = Guid.NewGuid();

    public LostItemWorkflowTests()
    {
        protector.Setup(p => p.Protect(It.IsAny<Guid>(), It.IsAny<string>())).Returns((Guid _, string pin) => "P:" + pin);
        protector.Setup(p => p.Unprotect(It.IsAny<Guid>(), It.IsAny<string>())).Returns((Guid _, string value) => value.StartsWith("P:") ? value[2..] : null);
        mqtt.Setup(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>())).ReturnsAsync(true);
        mail.Setup(m => m.SendReportResolvedAsync(It.IsAny<LostItemEmailPayload>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var deviceId = Guid.NewGuid();
        db.Stations.Add(new Station { Id = stationId, Name = "Trạm Bến Thành", Address = "Quận 1", Status = StationStatus.ACTIVE });
        db.Users.Add(new User { Id = owner, FullName = "Khách A", Email = "khach@gmail.com", Status = UserStatus.ACTIVE });
        db.Users.Add(new User { Id = staff, FullName = "Nhân viên B", Email = "staff@smartlocker.vn", Role = UserRole.STAFF, Status = UserStatus.ACTIVE });
        db.IoTDevices.Add(new IoTDevice { Id = deviceId, StationId = stationId, DeviceCode = "ESP-01", ConnectivityStatus = "ONLINE", LastSeenAt = DateTime.UtcNow });
        db.Lockers.Add(new Locker { Id = originalLockerId, StationId = stationId, IoTDeviceId = deviceId, LockerCode = "A01", Size = LockerSize.M,
            BusinessStatus = LockerBusinessStatus.BLOCKED, Notes = "Lost item inspection: " + reportId, DoorState = "CLOSED" });
        db.Lockers.Add(new Locker { Id = returnLockerId, StationId = stationId, IoTDeviceId = deviceId, LockerCode = "B02", Size = LockerSize.S,
            BusinessStatus = LockerBusinessStatus.AVAILABLE, DoorState = "CLOSED" });
        db.Lockers.Add(new Locker { Id = Guid.NewGuid(), StationId = stationId, LockerCode = "C03", Size = LockerSize.S,
            BusinessStatus = LockerBusinessStatus.AVAILABLE, DoorState = "OPEN" });
        db.Bookings.Add(new Booking { Id = bookingId, BookingCode = "BK-LOST-01", UserId = owner, StationId = stationId, LockerId = originalLockerId,
            Size = LockerSize.M, Status = BookingStatus.COMPLETED, StartAt = DateTime.UtcNow.AddHours(-5), EndAt = DateTime.UtcNow.AddHours(-1),
            CheckedOutAt = DateTime.UtcNow.AddHours(-1), CreatedAt = DateTime.UtcNow.AddHours(-5), UpdatedAt = DateTime.UtcNow });
        db.LostItemReports.Add(new LostItemReport { Id = reportId, BookingId = bookingId, Description = "Tai nghe trắng", Status = "OPEN", CreatedAt = DateTime.UtcNow });
        db.SaveChanges();
        service = new LostItemWorkflowService(db, protector.Object, null, mqtt.Object, mail.Object);
    }

    public void Dispose() => db.Dispose();

    private LostItemReport Report() => db.LostItemReports.AsNoTracking().Single(r => r.Id == reportId);

    private async Task<LostItemCaseDto> OwnerCase() =>
        Assert.Single((await service.GetCustomerCasesAsync(owner, bookingId))!);

    private async Task FoundAndConfirm(string method)
    {
        Assert.True((await service.ClaimAsync(reportId, staff)).IsOk);
        Assert.True((await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Tủ đồ thất lạc quầy lễ tân", "Hộp màu trắng"))).IsOk);
        Assert.True((await service.CustomerDecideAsync(owner, bookingId, reportId, new(true, method, null))).IsOk);
    }

    [Fact]
    public async Task ClaimAndFound_MoveReportToCustomerConfirmationWithPhotoAndReleaseInspectionLocker()
    {
        var claim = await service.ClaimAsync(reportId, staff);
        Assert.True(claim.IsOk);
        Assert.Equal(LostItemStages.Searching, (await OwnerCase()).Stage);
        Assert.Equal("Nhân viên B", (await OwnerCase()).AssignedStaffName);

        Assert.Equal(LostItemOpStatus.BadRequest, (await service.RecordFoundAsync(reportId, staff, new("data:image/png;base64,AAAA", "Kho", null))).Status);
        Assert.Equal(LostItemOpStatus.BadRequest, (await service.RecordFoundAsync(reportId, staff, new(ValidPng, " ", null))).Status);

        Assert.True((await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Tủ đồ thất lạc quầy lễ tân", null))).IsOk);
        Assert.Equal("FOUND", Report().Status);
        var dto = await OwnerCase();
        Assert.Equal(LostItemStages.AwaitingCustomer, dto.Stage);
        Assert.Equal(ValidPng, dto.FoundPhoto);
        Assert.Equal("Tủ đồ thất lạc quầy lễ tân", dto.StorageLocation);
        Assert.Equal(LockerBusinessStatus.AVAILABLE, db.Lockers.AsNoTracking().Single(l => l.Id == originalLockerId).BusinessStatus);
        Assert.True(db.Notifications.Count(n => n.UserId == owner && n.Title == LostItemWorkflowService.CustomerNoticeTitle) >= 2);
        mail.Verify(m => m.SendReportResolvedAsync(It.Is<LostItemEmailPayload>(p => p.Status == "FOUND" && p.ReportId == reportId), It.IsAny<CancellationToken>()), Times.Once);
        // Ảnh và hồ sơ JSON không hiện trên màn hình nhật ký.
        Assert.True(db.AuditLogs.Any(a => a.Action == LostItemCaseStore.PhotoAction));
        Assert.True(db.AuditLogs.Any(a => a.Action == "LOST_ITEM_FOUND"));
    }

    [Fact]
    public async Task CustomerReject_SendsReportBackToSearching()
    {
        await service.ClaimAsync(reportId, staff);
        await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Kho quầy", null));
        var reject = await service.CustomerDecideAsync(owner, bookingId, reportId, new(false, null, "Tai nghe của tôi màu đen"));
        Assert.True(reject.IsOk);
        Assert.Equal("OPEN", Report().Status);
        var dto = await OwnerCase();
        Assert.Equal(LostItemStages.Searching, dto.Stage);
        Assert.Equal(1, dto.RejectCount);
        Assert.Equal("REJECTED", dto.CustomerDecision);
        // Nhân viên có thể ghi nhận lại kết quả tìm thấy món khác.
        Assert.True((await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Kho quầy", "Món thứ hai"))).IsOk);
        Assert.Equal(LostItemStages.AwaitingCustomer, (await OwnerCase()).Stage);
    }

    [Fact]
    public async Task OnlyOwnerCanDecideAndOnlyWhileAwaitingConfirmation()
    {
        await service.ClaimAsync(reportId, staff);
        Assert.Equal(LostItemOpStatus.Conflict, (await service.CustomerDecideAsync(owner, bookingId, reportId, new(true, "LOCKER", null))).Status);
        await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Kho quầy", null));
        Assert.Equal(LostItemOpStatus.NotFound, (await service.CustomerDecideAsync(Guid.NewGuid(), bookingId, reportId, new(true, "LOCKER", null))).Status);
        Assert.Equal(LostItemOpStatus.BadRequest, (await service.CustomerDecideAsync(owner, bookingId, reportId, new(true, "DRONE", null))).Status);
        Assert.Null(await service.GetCustomerCasesAsync(Guid.NewGuid(), bookingId));
    }

    [Fact]
    public async Task LockerReturn_IssuesOneTimePinAndCompletesWhenReturnBookingIsPickedUp()
    {
        await FoundAndConfirm("LOCKER");
        Assert.Equal(LostItemStages.AwaitingLockerStow, (await OwnerCase()).Stage);

        var lockers = await service.GetReturnLockersAsync(reportId);
        Assert.NotNull(lockers);
        Assert.Contains(lockers!, l => l.Id == returnLockerId);
        Assert.Contains(lockers!, l => l.Id == originalLockerId && l.IsInspectionLocker);
        Assert.DoesNotContain(lockers!, l => l.LockerCode == "C03"); // cửa đang mở

        var stow = await service.StowInLockerAsync(reportId, staff, new(returnLockerId));
        Assert.True(stow.IsOk, stow.Message);
        mqtt.Verify(m => m.PublishUnlockCommandAsync("ESP-01", returnLockerId, "B02", It.IsAny<string?>(), It.IsAny<int>()), Times.Once);

        var returnBooking = db.Bookings.AsNoTracking().Include(b => b.AccessCredential).Single(b => b.BookingCode.StartsWith("LFR-"));
        Assert.Equal(BookingStatus.STORED, returnBooking.Status);
        Assert.Equal(owner, returnBooking.UserId);
        Assert.Equal(0m, returnBooking.BaseAmount);
        Assert.Equal(LockerSize.S, returnBooking.Size);
        Assert.Equal(LockerBusinessStatus.OCCUPIED, db.Lockers.AsNoTracking().Single(l => l.Id == returnLockerId).BusinessStatus);

        var dto = await OwnerCase();
        Assert.Equal(LostItemStages.AwaitingPickupLocker, dto.Stage);
        Assert.Equal("B02", dto.ReturnLockerCode);
        Assert.Matches("^[0-9]{8}$", dto.PickupPin!);
        Assert.Equal(OnlineTicket.HashPin(dto.PickupPin!), returnBooking.AccessCredential!.AccessCodeHash);
        // Nhân viên không thấy mã PIN.
        Assert.Null((await service.GetStaffCasesAsync()).Single().PickupPin);
        // Không cất đồ hai lần.
        Assert.Equal(LostItemOpStatus.Conflict, (await service.StowInLockerAsync(reportId, staff, new(originalLockerId))).Status);

        // Kiosk mở tủ, cửa đóng lại → DoorEventHandler chuyển đơn trả đồ sang COMPLETED.
        var tracked = db.Bookings.Single(b => b.Id == returnBooking.Id);
        tracked.Status = BookingStatus.COMPLETED;
        await db.SaveChangesAsync();

        Assert.Equal(1, await service.SyncAsync());
        Assert.Equal("RETURNED", Report().Status);
        Assert.Equal(LostItemStages.Returned, (await OwnerCase()).Stage);
        mail.Verify(m => m.SendReportResolvedAsync(It.Is<LostItemEmailPayload>(p => p.Status == "RETURNED"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, await service.SyncAsync());
    }

    [Fact]
    public async Task CounterReturn_RequiresCorrectSixDigitHandoverCode()
    {
        await service.ClaimAsync(reportId, staff);
        await service.RecordFoundAsync(reportId, staff, new(ValidPng, "Kho quầy", null));
        var decision = await service.CustomerDecideAsync(owner, bookingId, reportId, new(true, "COUNTER", null));
        Assert.True(decision.IsOk);
        var code = decision.Case!.HandoverCode;
        Assert.Matches("^[0-9]{6}$", code!);
        Assert.Equal(code, (await OwnerCase()).HandoverCode);
        Assert.Null((await service.GetStaffCasesAsync()).Single().HandoverCode);
        Assert.True((await service.GetStaffCasesAsync()).Single().HandoverCodeIssued);

        var wrong = code == "000000" ? "111111" : "000000";
        Assert.Equal(LostItemOpStatus.BadRequest, (await service.ConfirmCounterHandoverAsync(reportId, staff, new(wrong))).Status);
        Assert.Equal("FOUND", Report().Status);
        Assert.True((await service.ConfirmCounterHandoverAsync(reportId, staff, new(code!))).IsOk);
        Assert.Equal("RETURNED", Report().Status);
        Assert.Equal(LostItemStages.Returned, (await OwnerCase()).Stage);
    }

    [Fact]
    public async Task ExpiredLockerPickup_MovesToAbandonedRecordAndRevokesPin()
    {
        await FoundAndConfirm("LOCKER");
        Assert.True((await service.StowInLockerAsync(reportId, staff, new(returnLockerId))).IsOk);

        // Giả lập đã quá 72 giờ: lùi hạn nhận trong hồ sơ.
        var record = (await LostItemCaseStore.LoadAsync(db, reportId))!;
        record.PickupDeadline = DateTime.UtcNow.AddMinutes(-1);
        LostItemCaseStore.Append(db, record, null, "TEST");
        await db.SaveChangesAsync();

        Assert.Equal(1, await service.SyncAsync());
        var dto = await OwnerCase();
        Assert.Equal(LostItemStages.MovedToAbandoned, dto.Stage);
        var abandoned = Assert.Single(db.AbandonedPropertyRecords.AsNoTracking());
        Assert.Equal(AbandonedPropertyStatus.PENDING_APPROVAL, abandoned.Status);
        Assert.Equal(returnLockerId, abandoned.LockerId);
        Assert.Equal(staff, abandoned.StaffWitnessId);
        Assert.Equal(dto.AbandonedRecordCode, abandoned.RecordCode);
        Assert.False(db.AccessCredentials.AsNoTracking().Single(c => c.BookingId == abandoned.BookingId).IsActive);
        Assert.Null(dto.PickupPin);
        Assert.Equal(0, await service.SyncAsync()); // không lập biên bản trùng

        // Biên bản 4 mắt bàn giao lại cho khách → đơn trả đồ COMPLETED_MANUAL → yêu cầu hoàn tất.
        db.Bookings.Single(b => b.Id == abandoned.BookingId).Status = BookingStatus.COMPLETED_MANUAL;
        await db.SaveChangesAsync();
        Assert.Equal(1, await service.SyncAsync());
        Assert.Equal("RETURNED", Report().Status);
    }

    [Fact]
    public async Task ReturnJob_RunsSyncThroughScopedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILostItemWorkflowService>(service);
        using var provider = services.BuildServiceProvider();
        var job = new LostItemReturnJob(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LostItemReturnJob>.Instance);
        Assert.Equal(0, await job.RunOnceAsync());
    }

    [Fact]
    public async Task Controllers_MapResultsAndProtectOtherCustomers()
    {
        static ControllerContext Context(Guid user, string role) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("uid", user.ToString()), new Claim(ClaimTypes.Role, role)], "Test"))
            }
        };
        var admin = new LostItemWorkflowAdminController(service) { ControllerContext = Context(staff, "STAFF") };
        Assert.IsType<OkObjectResult>(await admin.Claim(reportId));
        Assert.IsType<ConflictObjectResult>(await admin.Stow(reportId, new(returnLockerId)));
        Assert.IsType<NotFoundObjectResult>(await admin.Claim(Guid.NewGuid()));

        var customer = new LostItemWorkflowController(service) { ControllerContext = Context(owner, "TRAVELER") };
        Assert.IsType<OkObjectResult>(await customer.Cases(bookingId));
        var stranger = new LostItemWorkflowController(service) { ControllerContext = Context(Guid.NewGuid(), "TRAVELER") };
        Assert.IsType<NotFoundResult>(await stranger.Cases(bookingId));
    }

    [Fact]
    public void ReturnBookingCodePrefixIsRecognised()
    {
        Assert.True(LostItemCaseStore.IsReturnBookingCode("LFR-1A2B3C4D"));
        Assert.False(LostItemCaseStore.IsReturnBookingCode("BK-0001"));
        Assert.Equal(LostItemStages.Returned, LostItemCaseStore.ResolveStage("RETURNED", new LostItemCaseRecord { Stage = LostItemStages.AwaitingPickupLocker }));
        Assert.Equal(LostItemStages.AwaitingCustomer, LostItemCaseStore.ResolveStage("FOUND", null));
    }
}
