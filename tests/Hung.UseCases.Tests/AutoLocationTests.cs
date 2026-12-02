using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class AutoLocationTests : IDisposable
{
    private const string Router = "AA:BB:CC:DD:EE:10";
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ILockerNotificationService> notifications = new();
    private readonly Mock<IWifiGeolocationService> geo = new();
    private readonly IoTDevice device;
    private readonly Station home;
    private readonly Station cafe;
    private readonly Locker locker;

    public AutoLocationTests()
    {
        home = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE, Latitude = 16.0538m, Longitude = 108.2036m };
        cafe = new Station { Id = Guid.NewGuid(), Status = StationStatus.ACTIVE, Latitude = 16.0700m, Longitude = 108.2200m };
        device = new IoTDevice { Id = Guid.NewGuid(), StationId = home.Id, DeviceCode = "TEST-DEVICE", LastSeenAt = DateTime.UtcNow };
        locker = new Locker { Id = Guid.NewGuid(), StationId = home.Id, IoTDeviceId = device.Id, LockerCode = "DAD-M-01",
            Size = LockerSize.M, DoorState = "CLOSED", BusinessStatus = LockerBusinessStatus.AVAILABLE };
        db.Stations.AddRange(home, cafe); db.IoTDevices.Add(device); db.Lockers.Add(locker);
        db.SaveChanges();
        geo.SetupGet(x => x.StationRadiusMeters).Returns(300);
    }

    private Task Beat(string bssid, bool withScan = true) => new HeartbeatEventHandler(db, notifications.Object, null, geo.Object).HandleAsync(
        "smartlocker/devices/TEST-DEVICE/heartbeat",
        "{\"deviceCode\":\"TEST-DEVICE\",\"status\":\"ONLINE\",\"uptime\":10,\"rssi\":-50,\"bssid\":\"" + bssid + "\",\"ssid\":\"Lab\""
        + (withScan ? ",\"aps\":[{\"m\":\"" + bssid + "\",\"r\":-40},{\"m\":\"AA:BB:CC:DD:EE:11\",\"r\":-60},{\"m\":\"bad\",\"r\":-70}]" : "")
        + "}", false, default);

    [Fact] public async Task ScanWithKnownCoordinatesLocatesAutomaticallyWithoutRegistration()
    {
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(10.5m, 106.5m, 40));
        await Beat(Router);
        Assert.Equal("AUTO", device.LocationSource); Assert.Equal(10.5m, device.LocationLatitude);
        Assert.Equal(40, device.LocationAccuracyMeters);
        Assert.Equal(home.Id, device.StationId); // nothing within 300 m -> stays
        geo.Verify(x => x.LocateAsync(It.Is<IReadOnlyList<WifiScanAp>>(l => l.Count == 2 && l[0].Bssid == Router && l[0].Rssi == -40),
            It.IsAny<CancellationToken>()), Times.Once); // invalid MAC dropped
    }

    [Fact] public async Task FixNearAStationMovesLockersThere()
    {
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(16.0702m, 108.2201m, 25));
        await Beat(Router);
        Assert.Equal(cafe.Id, device.StationId); Assert.Equal(cafe.Id, locker.StationId);
    }

    [Fact] public async Task RegisteredRouterOverridesAutomaticLocation()
    {
        db.WifiAccessPoints.Add(new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = Router, Name = "Đăng ký tay", Latitude = 1m, Longitude = 2m });
        await db.SaveChangesAsync();
        await Beat(Router);
        Assert.Equal("ROUTER", device.LocationSource); Assert.Equal("Đăng ký tay", device.LocationName);
        geo.Verify(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] public async Task HeartbeatWithoutScanNeverCallsTheProvider()
    {
        await Beat(Router, withScan: false);
        geo.Verify(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact] public async Task ProviderWithoutDataKeepsLastKnownLocationOnSameRouter()
    {
        geo.SetupSequence(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(10.5m, 106.5m, 40)).ReturnsAsync((GeoFix?)null);
        await Beat(Router);
        await Beat(Router);
        Assert.Equal("AUTO", device.LocationSource); Assert.Equal(10.5m, device.LocationLatitude);
    }

    [Fact] public async Task NewUnplaceableRouterClearsOldLocation()
    {
        geo.SetupSequence(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(10.5m, 106.5m, 40)).ReturnsAsync((GeoFix?)null);
        await Beat(Router);
        await Beat("AA:BB:CC:DD:EE:99");
        Assert.Null(device.LocationLatitude); Assert.Null(device.LocationSource);
    }

    [Fact] public async Task ActiveBookingBlocksAutomaticMove()
    {
        db.Bookings.Add(new Booking { Id = Guid.NewGuid(), BookingCode = "BK-A", StationId = home.Id, LockerId = locker.Id,
            Size = LockerSize.M, Status = BookingStatus.CONFIRMED });
        await db.SaveChangesAsync();
        geo.Setup(x => x.LocateAsync(It.IsAny<IReadOnlyList<WifiScanAp>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoFix(16.0702m, 108.2201m, 25));
        await Beat(Router);
        Assert.Equal(home.Id, device.StationId); Assert.Equal("AUTO", device.LocationSource);
    }

    public void Dispose() => db.Dispose();
}
