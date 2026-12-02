using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class RouterLocationTests : IDisposable
{
    private const string Airport = "AA:BB:CC:DD:EE:01";
    private const string Other = "AA:BB:CC:DD:EE:02";
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ILockerNotificationService> notifications = new();
    private readonly IoTDevice device;

    public RouterLocationTests()
    {
        var station = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE };
        device = new IoTDevice { Id = Guid.NewGuid(), StationId = station.Id, DeviceCode = "TEST-DEVICE", LastSeenAt = DateTime.UtcNow };
        db.Stations.Add(station); db.IoTDevices.Add(device);
        db.WifiAccessPoints.Add(new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = Airport, Name = "Sân bay Đà Nẵng", Latitude = 16.0439m, Longitude = 108.1993m });
        db.SaveChanges();
    }

    private Task Beat(string? bssid, string ssid = "Lab") => new HeartbeatEventHandler(db, notifications.Object).HandleAsync(
        "smartlocker/devices/TEST-DEVICE/heartbeat",
        "{\"deviceCode\":\"TEST-DEVICE\",\"status\":\"ONLINE\",\"uptime\":10,\"rssi\":-50"
        + (bssid == null ? "" : $",\"bssid\":\"{bssid}\",\"ssid\":\"{ssid}\"") + "}", false, default);

    [Fact] public async Task RegisteredRouterSetsLocation()
    {
        await Beat(Airport.ToLowerInvariant());
        Assert.Equal(Airport, device.LastBssid);
        Assert.Equal("Sân bay Đà Nẵng", device.LocationName);
        Assert.Equal(16.0439m, device.LocationLatitude); Assert.Equal(108.1993m, device.LocationLongitude);
        Assert.NotNull(device.LocationUpdatedAt);
    }

    [Fact] public async Task UnregisteredRouterMakesLocationUnknown()
    {
        await Beat(Airport);
        await Beat(Other);
        Assert.Equal(Other, device.LastBssid);
        Assert.Null(device.LocationName); Assert.Null(device.LocationLatitude);
    }

    [Fact] public async Task HeartbeatWithoutBssidKeepsLastKnownLocation()
    {
        await Beat(Airport);
        await Beat(null);
        Assert.Equal("Sân bay Đà Nẵng", device.LocationName); Assert.Equal(Airport, device.LastBssid);
    }

    [Fact] public async Task InvalidBssidIsIgnored()
    {
        await Beat("not-a-mac");
        Assert.Null(device.LastBssid); Assert.Null(device.LocationName);
    }

    [Fact] public async Task ReconnectThroughDifferentRouterFlagsMovedWhileOffline()
    {
        await Beat(Airport);
        device.ConnectivityStatus = "OFFLINE"; device.LastSeenAt = DateTime.UtcNow.AddMinutes(-10); await db.SaveChangesAsync();
        await Beat(Other);
        Assert.True(device.LocationChangedWhileOffline);
    }

    [Fact] public async Task ReconnectThroughSameRouterClearsFlag()
    {
        await Beat(Airport);
        device.LocationChangedWhileOffline = true;
        device.ConnectivityStatus = "OFFLINE"; device.LastSeenAt = DateTime.UtcNow.AddMinutes(-10); await db.SaveChangesAsync();
        await Beat(Airport);
        Assert.False(device.LocationChangedWhileOffline);
    }

    [Fact] public async Task RouterRegisteredAfterFirstHeartbeatStillAppliesLocation()
    {
        await Beat(Other);                                   // unregistered at first
        Assert.Null(device.LocationName);
        db.WifiAccessPoints.Add(new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = Other, Name = "Mới đăng ký", Latitude = 1m, Longitude = 2m });
        await db.SaveChangesAsync();
        await Beat(Other);                                   // same router, now known
        Assert.Equal("Mới đăng ký", device.LocationName); Assert.Equal(1m, device.LocationLatitude);
    }

    private async Task<(Station Dest, Locker Locker)> RegisterDestinationAsync(bool withBooking = false, string? clashCode = null)
    {
        var dest = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE };
        var locker = new Locker { Id = Guid.NewGuid(), StationId = device.StationId, IoTDeviceId = device.Id,
            LockerCode = "M-01", Size = LockerSize.M, DoorState = "CLOSED", BusinessStatus = LockerBusinessStatus.AVAILABLE };
        db.Stations.Add(dest); db.Lockers.Add(locker);
        if (clashCode != null)
            db.Lockers.Add(new Locker { Id = Guid.NewGuid(), StationId = dest.Id, LockerCode = clashCode, Size = LockerSize.M });
        if (withBooking)
            db.Bookings.Add(new Booking { Id = Guid.NewGuid(), BookingCode = "BK-X", StationId = device.StationId,
                LockerId = locker.Id, Size = LockerSize.M, Status = BookingStatus.STORED });
        db.WifiAccessPoints.Add(new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = Other, Name = "Trạm đích",
            Latitude = 10m, Longitude = 106m, StationId = dest.Id });
        await db.SaveChangesAsync();
        return (dest, locker);
    }

    [Fact] public async Task RouterOfAnotherStationMovesDeviceAndItsLockers()
    {
        var oldStation = device.StationId;
        var (dest, locker) = await RegisterDestinationAsync();
        await Beat(Other);
        Assert.Equal(dest.Id, device.StationId);
        Assert.Equal(dest.Id, locker.StationId);
        notifications.Verify(x => x.NotifyStationStatusChangedAsync(oldStation, "ONLINE", It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Fact] public async Task ActiveBookingBlocksMovingToAnotherStation()
    {
        var oldStation = device.StationId;
        var (_, locker) = await RegisterDestinationAsync(withBooking: true);
        await Beat(Other);
        Assert.Equal(oldStation, device.StationId); Assert.Equal(oldStation, locker.StationId);
        Assert.Equal("Trạm đích", device.LocationName);      // location still updates
    }

    [Fact] public async Task LockerCodeClashBlocksMove()
    {
        var oldStation = device.StationId;
        await RegisterDestinationAsync(clashCode: "M-01");
        await Beat(Other);
        Assert.Equal(oldStation, device.StationId);
    }

    [Theory] [InlineData("aa-bb-cc-dd-ee-01", Airport)] [InlineData(" AA:BB:CC:DD:EE:01 ", Airport)]
    [InlineData("AABBCCDDEE01", null)] [InlineData("", null)] [InlineData(null, null)]
    public void NormalizeBssid(string? input, string? expected) => Assert.Equal(expected, HeartbeatEventHandler.NormalizeBssid(input));

    public void Dispose() => db.Dispose();
}
