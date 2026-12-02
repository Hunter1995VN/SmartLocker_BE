using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class MobileStationTests : IDisposable
{
    private const string Router = "AA:BB:CC:DD:EE:20";
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ILockerNotificationService> notifications = new();
    private readonly Mock<IWifiGeolocationService> geo = new();
    private readonly Station mobile;
    private readonly Station fixedStation;
    private readonly IoTDevice device;

    public MobileStationTests()
    {
        mobile = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE, IsMobile = true, Latitude = 1m, Longitude = 1m };
        fixedStation = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE, Latitude = 16.0702m, Longitude = 108.2201m };
        device = new IoTDevice { Id = Guid.NewGuid(), StationId = mobile.Id, DeviceCode = "TEST-DEVICE", LastSeenAt = DateTime.UtcNow };
        db.Stations.AddRange(mobile, fixedStation); db.IoTDevices.Add(device);
        db.Lockers.Add(new Locker { Id = Guid.NewGuid(), StationId = mobile.Id, IoTDeviceId = device.Id, LockerCode = "MOB-M-01",
            Size = LockerSize.M, DoorState = "CLOSED", BusinessStatus = LockerBusinessStatus.AVAILABLE });
        db.SaveChanges();
        geo.SetupGet(x => x.StationRadiusMeters).Returns(300);
    }

    private Task Beat() => new HeartbeatEventHandler(db, notifications.Object, null, geo.Object).HandleAsync(
        "smartlocker/devices/TEST-DEVICE/heartbeat",
        "{\"deviceCode\":\"TEST-DEVICE\",\"status\":\"ONLINE\",\"uptime\":10,\"rssi\":-50,\"bssid\":\"" + Router + "\","
        + "\"aps\":[{\"m\":\"" + Router + "\",\"r\":-40},{\"m\":\"AA:BB:CC:DD:EE:21\",\"r\":-60}]}", false, default);

    [Fact] public async Task MobileStationFollowsAutomaticLocation()
    {
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(10.7769m, 106.7009m, 30));
        await Beat();
        Assert.Equal(10.7769m, mobile.Latitude); Assert.Equal(106.7009m, mobile.Longitude);
        Assert.Equal(mobile.Id, device.StationId);
        notifications.Verify(x => x.NotifyStationStatusChangedAsync(mobile.Id, "ONLINE", It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [Fact] public async Task MobileStationDoesNotJumpToNearbyFixedStation()
    {
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(16.0702m, 108.2201m, 20)); // right on top of the fixed station
        await Beat();
        Assert.Equal(mobile.Id, device.StationId);
        Assert.Equal(16.0702m, mobile.Latitude);
    }

    [Fact] public async Task MobileStationFollowsRegisteredRouter()
    {
        db.WifiAccessPoints.Add(new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = Router, Name = "Quán cà phê", Latitude = 16.04m, Longitude = 108.19m });
        await db.SaveChangesAsync();
        await Beat();
        Assert.Equal(16.04m, mobile.Latitude); Assert.Equal(108.19m, mobile.Longitude);
    }

    [Fact] public async Task FixedStationCoordinatesNeverChange()
    {
        mobile.IsMobile = false; await db.SaveChangesAsync();
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(10.7769m, 106.7009m, 30));
        await Beat();
        Assert.Equal(1m, mobile.Latitude);
    }

    public void Dispose() => db.Dispose();
}
