using Application.DTOs.Kiosk;
using Application.DTOs.Admin;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using Xunit;

namespace Hung.UseCases.Tests;

public class KioskTests : IDisposable
{
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IMqttPublishService> mqtt = new();
    private readonly Mock<ILockerNotificationService> notifications = new();
    private readonly Mock<IPricingService> pricing = new();
    private readonly Booking booking;
    private readonly Locker locker;
    private KioskService Service => new(db, mqtt.Object, notifications.Object, pricing.Object, NullLogger<KioskService>.Instance);

    public KioskTests()
    {
        var station = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE };
        var device = new IoTDevice { Id = Guid.NewGuid(), StationId = station.Id, DeviceCode = "TEST-DEVICE", LastSeenAt = DateTime.UtcNow };
        locker = new Locker { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id,
            LockerCode = "S-01", Size = LockerSize.S, DoorState = "CLOSED", BusinessStatus = LockerBusinessStatus.RESERVED };
        booking = new Booking { Id = Guid.NewGuid(), BookingCode = "BK-TEST-CHECKIN", StationId = station.Id,
            Station = station, LockerId = locker.Id, Locker = locker, Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED, StartAt = DateTime.UtcNow, EndAt = DateTime.UtcNow.AddHours(3) };
        booking.AccessCredential = new AccessCredential { Id = Guid.NewGuid(), BookingId = booking.Id,
            IsActive = true, AccessCodeHash = OnlineTicket.HashPin("01234567") };
        OnlineTicket.Rotate(booking.AccessCredential, station.Id, DateTime.UtcNow);
        booking.Payments.Add(new Payment { Id = Guid.NewGuid(), BookingId = booking.Id, Kind = PaymentKind.BASE,
            Status = PaymentStatus.PAID, PaidAt = DateTime.UtcNow });
        db.AddRange(station, device, locker, booking); db.SaveChanges();
        pricing.Setup(p => p.GetActivePolicyAsync(station.Id, LockerSize.S)).ReturnsAsync(new PricingPolicy());
        mqtt.Setup(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>())).ReturnsAsync(true);
    }

    private KioskCheckInRequest Request(string type = "ACCESS_CODE", string payload = "01234567") =>
        new() { StationId = booking.StationId, CredentialType = type, Payload = payload };

    private Locker AddSpare(string code, LockerSize size, Guid? deviceId = null)
    {
        var spare = new Locker
        {
            Id = Guid.NewGuid(), LockerCode = code, Size = size, StationId = booking.StationId,
            IoTDeviceId = deviceId ?? locker.IoTDeviceId, DoorState = "CLOSED"
        };
        db.Lockers.Add(spare);
        return spare;
    }

    private AdminStationLockerService SwapService =>
        new(db, Mock.Of<IAuditLogService>(), new PendingSelfTests(), notifications.Object, mqtt.Object);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignedPickupUsesCurrentLockerAndWaitsForSensor(bool mqttAccepted)
    {
        const string payload = "stored.signed.ticket";
        var oldLockerId = locker.Id;
        var spare = AddSpare("M-01", LockerSize.M);
        spare.BusinessStatus = LockerBusinessStatus.OCCUPIED;
        booking.Status = BookingStatus.STORED;
        booking.Locker = spare;
        booking.AccessCredential!.OfflinePayload = payload;
        await db.SaveChangesAsync();

        var offline = new Mock<IOfflineTicketService>();
        offline.Setup(service => service.VerifyHmacToken(payload)).Returns((true, new ParsedOfflineTicket
        {
            BookingId = booking.Id,
            StationId = booking.StationId,
            LockerId = oldLockerId,
            LockerCode = locker.LockerCode,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        }, null));
        mqtt.Setup(publisher => publisher.PublishUnlockCommandAsync("TEST-DEVICE", spare.Id, spare.LockerCode,
            It.IsAny<string?>(), It.IsAny<int>())).ReturnsAsync(mqttAccepted);
        var service = new KioskService(db, mqtt.Object, notifications.Object, pricing.Object,
            NullLogger<KioskService>.Instance, offlineTicketService: offline.Object);

        var result = await service.OfflineCheckOutAsync(new KioskCheckOutRequest
        {
            StationId = booking.StationId,
            CredentialType = "QR",
            Payload = payload
        });

        Assert.Equal(mqttAccepted, result.Success);
        if (mqttAccepted)
        {
            Assert.Equal(spare.Id, result.Data!.LockerId);
            Assert.Equal("CLOSED", result.Data.DoorState);
            Assert.NotNull(result.Data.SessionToken);
        }
        else
        {
            Assert.Null(booking.CheckedOutAt);
        }
        Assert.Equal(BookingStatus.STORED, booking.Status);
        Assert.Equal(LockerBusinessStatus.OCCUPIED, spare.BusinessStatus);
        mqtt.Verify(publisher => publisher.PublishUnlockCommandAsync("TEST-DEVICE", spare.Id, spare.LockerCode,
            It.IsAny<string?>(), It.IsAny<int>()), Times.Once);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SpareSwapShowsOnlySameSizeWhileOneIsAvailable()
    {
        var same = AddSpare("S-02", LockerSize.S);
        var larger = AddSpare("M-01", LockerSize.M);
        await db.SaveChangesAsync();

        Assert.Equal(same.Id, Assert.Single((await SwapService.GetSpareLockerOptionsAsync(locker.Id)).Data!).LockerId);
        var rejected = await SwapService.SwapSpareLockerAsync(locker.Id,
            new SwapSpareLockerRequest { SpareLockerId = larger.Id }, Guid.NewGuid());
        Assert.False(rejected.Success);
        Assert.Equal(locker.Id, booking.LockerId);
        Assert.Empty(db.MaintenanceTickets);

        var result = await SwapService.SwapSpareLockerAsync(locker.Id,
            new SwapSpareLockerRequest { SpareLockerId = same.Id, OpenNewLocker = false }, Guid.NewGuid());
        Assert.True(result.Success);
        Assert.Equal(same.Id, booking.LockerId);
        Assert.Equal(LockerBusinessStatus.MAINTENANCE, locker.BusinessStatus);
        Assert.Equal(LockerBusinessStatus.RESERVED, same.BusinessStatus);
        Assert.Single(db.MaintenanceTickets);
    }

    [Theory]
    [InlineData(BookingStatus.CONFIRMED)]
    [InlineData(BookingStatus.STORED)]
    public async Task KioskAcceptsLargerSpareWithoutChangingBookedSizeOrPrice(BookingStatus status)
    {
        booking.Status = status;
        booking.BaseAmount = 15000;
        if (status == BookingStatus.STORED)
            booking.CheckedOutAt = DateTime.UtcNow;
        booking.KioskSessionHash = "stale-session";
        AddSpare("S-OPEN", LockerSize.S).DoorState = "OPEN";
        AddSpare("L-01", LockerSize.L);
        var medium = AddSpare("M-01", LockerSize.M);
        await db.SaveChangesAsync();

        var options = await SwapService.GetSpareLockerOptionsAsync(locker.Id);
        Assert.Equal(new[] { "M", "L" }, options.Data!.Select(option => option.Size));
        var swap = await SwapService.SwapSpareLockerAsync(locker.Id, new() { OpenNewLocker = false }, Guid.NewGuid());
        Assert.True(swap.Success);
        Assert.Equal(medium.Id, swap.Data!.NewLockerId);
        Assert.Equal("M", swap.Data.Size);
        Assert.Equal(LockerSize.S, booking.Size);
        Assert.Equal(15000m, booking.BaseAmount);
        Assert.Null(booking.CheckedOutAt);
        Assert.Null(booking.KioskSessionHash);
        if (status == BookingStatus.STORED)
            Assert.Equal(medium.Id, (await Pickup()).Data!.LockerId);
        else
            Assert.Equal(medium.Id, (await Service.CheckInAsync(Request())).Data!.LockerId);
    }

    [Fact]
    public async Task SpareSwapDoesNotUseCapacityPromisedToAnUnassignedBooking()
    {
        var spare = AddSpare("M-01", LockerSize.M);
        db.Bookings.Add(new Booking
        {
            Id = Guid.NewGuid(), StationId = booking.StationId, Size = LockerSize.M,
            Status = BookingStatus.CONFIRMED, StartAt = booking.StartAt, EndAt = booking.EndAt
        });
        await db.SaveChangesAsync();

        Assert.Empty((await SwapService.GetSpareLockerOptionsAsync(locker.Id)).Data!);
        Assert.False((await SwapService.SwapSpareLockerAsync(locker.Id, new(), Guid.NewGuid())).Success);
        Assert.Equal(locker.Id, booking.LockerId);
        Assert.Equal(LockerBusinessStatus.AVAILABLE, spare.BusinessStatus);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SpareUnlockDispatchTargetsTheNewLockersDeviceAndReportsFailure()
    {
        var alternate = new IoTDevice
        {
            Id = Guid.NewGuid(), StationId = booking.StationId, DeviceCode = "SPARE-DEVICE", LastSeenAt = DateTime.UtcNow
        };
        db.IoTDevices.Add(alternate);
        var spare = AddSpare("M-01", LockerSize.M, alternate.Id);
        mqtt.Setup(m => m.PublishUnlockCommandAsync("SPARE-DEVICE", spare.Id, spare.LockerCode, null, 500))
            .ReturnsAsync(false);
        await db.SaveChangesAsync();

        var result = await SwapService.SwapSpareLockerAsync(locker.Id, new(), Guid.NewGuid());

        Assert.True(result.Success);
        Assert.False(result.Data!.UnlockCommandSent);
        Assert.Equal(spare.Id, booking.LockerId);
        mqtt.Verify(m => m.PublishUnlockCommandAsync("SPARE-DEVICE", spare.Id, spare.LockerCode, null, 500), Times.Once);
    }

    [Fact] public async Task NumericPinIsHashedAndCommandDoesNotCompleteCheckIn()
    {
        var result = await Service.CheckInAsync(Request());
        Assert.True(result.Success); Assert.Equal(BookingStatus.CONFIRMED, booking.Status);
        Assert.Equal("CLOSED", result.Data!.DoorState);
        mqtt.Verify(m => m.PublishUnlockCommandAsync("TEST-DEVICE", locker.Id, "S-01", It.Is<string>(id => id.Length == 32), 500), Times.Once);
    }
    [Fact]
    public async Task DynamicAllocationSkipsOfflineDeviceInsteadOfRejectingAnOnlineSlot()
    {
        booking.Locker = null; booking.LockerId = null;
        locker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
        var offline = new IoTDevice { Id = Guid.NewGuid(), StationId = booking.StationId,
            DeviceCode = "UNIT-OFFLINE", ConnectivityStatus = "OFFLINE" };
        db.IoTDevices.Add(offline);
        db.Lockers.Add(new Locker { Id = Guid.NewGuid(), StationId = booking.StationId, Size = LockerSize.S,
            LockerCode = "A-OFFLINE", IoTDeviceId = offline.Id, BusinessStatus = LockerBusinessStatus.AVAILABLE });
        await db.SaveChangesAsync();
        var response = await Service.CheckInAsync(Request());
        Assert.True(response.Success);
        Assert.Equal(locker.Id, response.Data!.LockerId);
        mqtt.Verify(m => m.PublishUnlockCommandAsync("TEST-DEVICE", locker.Id, "S-01", It.IsAny<string?>(), 500), Times.Once);
    }
    [Theory]
    [InlineData("ACCESS_CODE", "BK-TEST-CHECKIN")]
    [InlineData("ACCESS_CODE", "123456")]
    [InlineData("QR", "BK-TEST-CHECKIN")]
    [InlineData("UNKNOWN", "01234567")]
    [InlineData("QR", "{\"bookingCode\":\"BK-TEST-CHECKIN\"}")]
    public async Task IdentifiersAndInvalidCredentialsNeverUnlock(string type, string payload)
    {
        Assert.False((await Service.CheckInAsync(Request(type, payload))).Success); mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task WrongStationNeverUnlocksEvenForTestBooking()
    {
        var request = Request(); request.StationId = Guid.NewGuid();
        Assert.False((await Service.CheckInAsync(request)).Success); mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task UnpaidBookingIsNotAutoConfirmed()
    {
        booking.Status = BookingStatus.PENDING_PAYMENT; await db.SaveChangesAsync();
        Assert.False((await Service.CheckInAsync(Request("QR", booking.AccessCredential!.QrPayload))).Success);
        Assert.Equal(BookingStatus.PENDING_PAYMENT, booking.Status); mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task ExpiredQrIsRejected()
    {
        booking.AccessCredential!.QrExpiresAt = DateTime.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
        Assert.False((await Service.CheckInAsync(Request("QR", booking.AccessCredential.QrPayload))).Success);
        mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task FailedMqttDoesNotReportSuccess()
    {
        mqtt.Setup(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>())).ReturnsAsync(false);
        Assert.False((await Service.CheckInAsync(Request())).Success); Assert.Null(booking.CheckedInAt);
        Assert.Equal(BookingStatus.CONFIRMED, booking.Status);
    }
    [Fact] public async Task RepeatedRequestDoesNotPublishTwice()
    {
        Assert.True((await Service.CheckInAsync(Request())).Success);
        Assert.False((await Service.CheckInAsync(Request())).Success);
        mqtt.Verify(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>()), Times.Once);
    }
    [Fact] public async Task NoFallbackToAnotherStationLocker()
    {
        booking.Locker = null; booking.LockerId = null; locker.StationId = Guid.NewGuid(); await db.SaveChangesAsync();
        Assert.False((await Service.CheckInAsync(Request())).Success); mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task OverdueCalculationDoesNotDependOnStaleFlag()
    {
        booking.Status = BookingStatus.STORED; locker.BusinessStatus = LockerBusinessStatus.OCCUPIED;
        booking.IsOverdue = false; booking.EndAt = DateTime.UtcNow.AddHours(-2); await db.SaveChangesAsync();
        pricing.Setup(p => p.CalculateOverdueFee(booking, It.IsAny<PricingPolicy>())).Returns(30000);
        var result = await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "ACCESS_CODE", Payload = "01234567" });
        Assert.True(result.Data!.IsOverdue); Assert.Equal(30000, result.Data.OverdueFee); mqtt.VerifyNoOtherCalls();
    }
    [Fact] public async Task DoorMustOpenAfterCommandBeforeCloseCompletesBooking()
    {
        var handler = new DoorEventHandler(db, notifications.Object, NullLogger<DoorEventHandler>.Instance);
        booking.CheckedInAt = DateTime.UtcNow.AddSeconds(-5); await db.SaveChangesAsync();
        async Task Event(string state, int seconds) => await handler.HandleAsync("smartlocker/devices/TEST-DEVICE/door",
            JsonSerializer.Serialize(new DoorEvent(1, Guid.NewGuid(), "TEST-DEVICE", locker.Id, state, DateTimeOffset.UtcNow.AddSeconds(seconds)),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), false, default);
        await Event("CLOSED", -3); Assert.Equal(BookingStatus.CONFIRMED, booking.Status);
        await Event("OPEN", -2); await Event("CLOSED", -1);
        Assert.Equal(BookingStatus.STORED, booking.Status); Assert.Equal(LockerBusinessStatus.OCCUPIED, locker.BusinessStatus);
    }
    [Fact] public void RotationChangesTokenAndPreservesPinHash()
    {
        var c = booking.AccessCredential!; var original = c.QrPayload; var hash = c.AccessCodeHash;
        var now = DateTime.UtcNow; OnlineTicket.Rotate(c, booking.StationId, now);
        Assert.NotEqual(original, c.QrPayload); Assert.Equal(now.AddSeconds(120), c.QrExpiresAt); Assert.Equal(hash, c.AccessCodeHash);
    }
    private void PreparePickup()
    {
        booking.Status = BookingStatus.STORED;
        locker.BusinessStatus = LockerBusinessStatus.OCCUPIED;
    }
    private Task<Application.DTOs.Common.ApiResponse<KioskCheckOutResponse>> Pickup(string pin = "01234567") =>
        Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "ACCESS_CODE", Payload = pin });

    [Fact] public async Task PickupCompletesOnlyAfterOpenCloseAndRevokesTicket()
    {
        PreparePickup(); await db.SaveChangesAsync();
        Assert.True((await Pickup()).Success);
        Assert.Equal(BookingStatus.STORED, booking.Status);
        var handler = new DoorEventHandler(db, notifications.Object, NullLogger<DoorEventHandler>.Instance);
        var time = DateTimeOffset.UtcNow;
        async Task Event(string state, int ms) => await handler.HandleAsync("smartlocker/devices/TEST-DEVICE/door",
            JsonSerializer.Serialize(new DoorEvent(1, Guid.NewGuid(), "TEST-DEVICE", locker.Id, state, time.AddMilliseconds(ms)),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)), false, default);
        await Event("CLOSED", 1); Assert.Equal(BookingStatus.STORED, booking.Status);
        await Event("OPEN", 2); await Event("CLOSED", 3);
        Assert.Equal(BookingStatus.COMPLETED, booking.Status);
        Assert.Equal(LockerBusinessStatus.AVAILABLE, locker.BusinessStatus);
        Assert.False(booking.AccessCredential!.IsActive);
        Assert.NotNull(booking.AccessCredential.RevokedAt);
    }

    [Theory] [InlineData("EXPIRED")] [InlineData("REVOKED")] [InlineData("USED")]
    public async Task InvalidDelegationCannotUnlock(string state)
    {
        PreparePickup();
        db.PickupDelegations.Add(new PickupDelegation { Id = Guid.NewGuid(), BookingId = booking.Id,
            PinHash = OnlineTicket.HashPin("76543210"), ExpiresAt = DateTime.UtcNow.AddMinutes(state == "EXPIRED" ? -1 : 30),
            RevokedAt = state == "REVOKED" ? DateTime.UtcNow : null, UsedAt = state == "USED" ? DateTime.UtcNow : null });
        await db.SaveChangesAsync();
        Assert.False((await Pickup("76543210")).Success); mqtt.VerifyNoOtherCalls();
    }

    [Fact] public async Task ValidDelegationIsConsumedOnceAfterUnlock()
    {
        PreparePickup();
        var grant = new PickupDelegation { Id = Guid.NewGuid(), BookingId = booking.Id,
            PinHash = OnlineTicket.HashPin("76543210"), ExpiresAt = DateTime.UtcNow.AddMinutes(30) };
        db.PickupDelegations.Add(grant); await db.SaveChangesAsync();
        Assert.True((await Pickup("76543210")).Success); Assert.NotNull(grant.UsedAt);
        Assert.False((await Pickup("76543210")).Success);
    }

    [Fact] public async Task SensorReportNeedsAuthenticatedSession()
    {
        PreparePickup(); booking.CheckedOutAt = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync();
        Assert.False((await Service.ManualConfirmAsync(new() { StationId = booking.StationId,
            BookingId = booking.Id, LockerId = locker.Id, PhotoBase64 = "data:image/jpeg;base64,/9j/2Q==" })).Success);
        Assert.Equal(BookingStatus.STORED, booking.Status);
    }

    [Fact] public async Task HeartbeatUpdatesActualDeviceFieldsButNeverCompletesDoorWorkflow()
    {
        var device = await db.IoTDevices.SingleAsync();
        device.ConnectivityStatus = "OFFLINE"; device.LastSeenAt = null;
        booking.CheckedInAt = DateTime.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
        var handler = new HeartbeatEventHandler(db, notifications.Object);
        await handler.HandleAsync("smartlocker/devices/TEST-DEVICE/heartbeat",
            "{\"deviceCode\":\"TEST-DEVICE\",\"status\":\"ONLINE\",\"uptime\":120,\"rssi\":-55,\"doorS\":\"CLOSED\"}", false, default);
        Assert.Equal("ONLINE", device.ConnectivityStatus); Assert.NotNull(device.LastSeenAt);
        Assert.Equal<long?>(120, device.UptimeSeconds); Assert.Equal<short?>(-55, device.WifiRssi);
        Assert.Equal(BookingStatus.CONFIRMED, booking.Status);
        notifications.Verify(x => x.NotifyStationStatusChangedAsync(booking.StationId, "ONLINE", It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Theory] [InlineData(true, "TEST-DEVICE")] [InlineData(false, "OTHER-DEVICE")]
    public async Task RetainedOrMismatchedHeartbeatCannotMakeDeviceOnline(bool retained, string topicDevice)
    {
        var device = await db.IoTDevices.SingleAsync();
        device.ConnectivityStatus = "OFFLINE"; device.LastSeenAt = null; await db.SaveChangesAsync();
        await new HeartbeatEventHandler(db, notifications.Object).HandleAsync($"smartlocker/devices/{topicDevice}/heartbeat",
            "{\"deviceCode\":\"TEST-DEVICE\",\"status\":\"ONLINE\",\"uptime\":120,\"rssi\":-55}", retained, default);
        Assert.Equal("OFFLINE", device.ConnectivityStatus); Assert.Null(device.LastSeenAt);
        notifications.VerifyNoOtherCalls();
    }

    [Fact] public async Task OfflineDeviceNeverReceivesUnlockCommand()
    {
        var device = await db.IoTDevices.SingleAsync(); device.ConnectivityStatus = "OFFLINE";
        await db.SaveChangesAsync();
        Assert.False((await Service.CheckInAsync(Request())).Success);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact] public async Task FeeSessionIsNotAnUnlockSessionAndCannotBeChangedToAnotherCredentialMode()
    {
        PreparePickup(); await db.SaveChangesAsync();
        pricing.Setup(x => x.CalculateOverdueFee(booking, It.IsAny<PricingPolicy>())).Returns(30000);
        var result = await Pickup();
        Assert.True(result.Data!.IsOverdue); Assert.Equal(64, result.Data.SessionToken!.Length);
        Assert.False((await Service.GetOperationStatusAsync(new() { StationId = booking.StationId,
            BookingId = booking.Id, SessionToken = result.Data.SessionToken })).Success);
        Assert.False((await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "QR",
            Payload = "01234567", SessionToken = result.Data.SessionToken })).Success);
        Assert.Null(booking.CheckedOutAt); mqtt.VerifyNoOtherCalls();
    }

    [Fact] public async Task EstablishedQrFeeSessionSurvivesQrExpiryButNotCredentialRevocation()
    {
        PreparePickup(); await db.SaveChangesAsync();
        var qr = booking.AccessCredential!.QrPayload;
        pricing.Setup(x => x.CalculateOverdueFee(booking, It.IsAny<PricingPolicy>())).Returns(30000);
        var first = await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "QR", Payload = qr });
        booking.AccessCredential.QrExpiresAt = DateTime.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
        var continued = await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "QR", Payload = qr, SessionToken = first.Data!.SessionToken });
        Assert.True(continued.Success); Assert.True(continued.Data!.IsOverdue);
        booking.AccessCredential.IsActive = false; await db.SaveChangesAsync();
        Assert.False((await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "QR", Payload = qr, SessionToken = continued.Data.SessionToken })).Success);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact] public async Task SignalRFailureAfterUnlockCannotDiscardPendingPhysicalOperation()
    {
        notifications.Setup(x => x.NotifyLockerUnlockedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("Hub unavailable"));
        var result = await Service.CheckInAsync(Request());
        Assert.True(result.Success); Assert.NotNull(booking.CheckedInAt);
        var status = await Service.GetOperationStatusAsync(new() { StationId = booking.StationId, BookingId = booking.Id, SessionToken = result.Data!.SessionToken! });
        Assert.True(status.Success); Assert.False(status.Data!.Complete); Assert.Equal("CHECK_IN", status.Data.Operation);
    }

    [Fact] public async Task CheckInBeforeScheduledStartAtIsRejectedWithoutUnlock()
    {
        booking.StartAt = DateTime.UtcNow.AddMinutes(20);
        booking.EndAt = booking.StartAt.AddHours(2);
        await db.SaveChangesAsync();

        var result = await Service.CheckInAsync(Request());
        Assert.False(result.Success);
        Assert.Contains("Chưa đến giờ mở tủ", result.Message);
        Assert.Null(booking.CheckedInAt);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact] public async Task EarlyCheckOutBeforeEndAtIsAllowed()
    {
        PreparePickup();
        booking.EndAt = DateTime.UtcNow.AddHours(2);
        await db.SaveChangesAsync();

        var result = await Service.CheckOutAsync(new() { StationId = booking.StationId, CredentialType = "QR", Payload = booking.AccessCredential!.QrPayload });
        Assert.True(result.Success);
        Assert.NotNull(booking.CheckedOutAt);
        mqtt.Verify(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), locker.Id, locker.LockerCode, It.IsAny<string?>(), It.IsAny<int>()), Times.Once);
    }

    public void Dispose() => db.Dispose();
}
