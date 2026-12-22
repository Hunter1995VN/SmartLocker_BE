using System.Text.Json;
using Application.Interfaces;
using Domain.Entities;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class SelfTestTests : IDisposable
{
    private const string DeviceCode = "TEST-DEVICE";
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly PendingSelfTests pending = new();
    private readonly Mock<IMqttPublishService> mqtt = new();
    private readonly Guid stationId = Guid.NewGuid();

    [Fact]
    public async Task Reboot_dispatches_an_event_without_persisting_a_rebooting_connectivity_status()
    {
        await AddDevice("ONLINE", 0);
        var notifications = new Mock<ILockerNotificationService>();
        mqtt.Setup(x => x.PublishRebootCommandAsync(DeviceCode, null)).ReturnsAsync(true);
        var service = new AdminStationLockerService(db, Mock.Of<IAuditLogService>(), pending,
            notifications.Object, mqtt.Object);

        var result = await service.RebootDeviceAsync(stationId, Guid.NewGuid());

        Assert.True(result.Success);
        Assert.Equal("ONLINE", await db.IoTDevices.AsNoTracking().Select(d => d.ConnectivityStatus).SingleAsync());
        notifications.Verify(x => x.NotifyDeviceRebootingAsync(stationId, DeviceCode), Times.Once);
    }

    [Theory]
    [InlineData("OFFLINE", 0)]
    [InlineData("ONLINE", 3)]
    public async Task Offline_device_does_not_receive_a_self_test_command(string status, int minutesSinceLastSeen)
    {
        await AddDevice(status, minutesSinceLastSeen);

        var result = await CreateService().TriggerSelfTestAsync(stationId, Guid.NewGuid());

        Assert.False(result.Success);
        Assert.Contains("offline", result.Message);
        mqtt.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Self_test_returns_only_the_matching_nonretained_device_report()
    {
        await AddDevice("ONLINE", 0);
        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.Setup(x => x.PublishSelfTestCommandAsync(DeviceCode, It.IsAny<string>()))
            .ReturnsAsync((string _, string requestId) => { sent.SetResult(requestId); return true; });
        var service = CreateService();
        var resultTask = service.TriggerSelfTestAsync(stationId, Guid.NewGuid());
        var requestId = await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var handler = new DiagnosticsEventHandler(db, Mock.Of<ILockerNotificationService>(), pending,
            NullLogger<DiagnosticsEventHandler>.Instance);
        const string topic = "smartlocker/devices/TEST-DEVICE/diagnostics";
        static string Payload(string? id) => JsonSerializer.Serialize(new
        {
            deviceCode = DeviceCode,
            requestId = id,
            status = "DEGRADED",
            durationMs = 1543,
            relays = new { M = "FAIL" },
            doors = new { M = "OPEN" }
        });

        var duplicate = await service.TriggerSelfTestAsync(stationId, Guid.NewGuid());
        Assert.False(duplicate.Success);
        await handler.HandleAsync(topic, Payload(null), false, default);
        await handler.HandleAsync(topic, Payload(Guid.NewGuid().ToString("N")), false, default);
        await handler.HandleAsync(topic, Payload(requestId), true, default);
        await handler.HandleAsync("smartlocker/devices/ANOTHER-DEVICE/diagnostics", Payload(requestId), false, default);
        Assert.False(resultTask.IsCompleted);

        await handler.HandleAsync(topic, Payload(requestId), false, default);

        var result = await resultTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.Success);
        var report = Assert.IsType<Application.DTOs.Admin.DiagnosticsResultDto>(result.Data?.Diagnostics);
        Assert.Equal(requestId, report.RequestId);
        Assert.Equal("DEGRADED", report.Status);
        Assert.Equal(1543, report.DurationMs);
        Assert.Equal("FAIL", report.Relays["M"]);
        Assert.Equal("OPEN", report.Doors["M"]);
        Assert.False(report.Relays.ContainsKey("S"));
    }

    [Fact]
    public async Task Self_test_without_a_reply_times_out_and_releases_the_device()
    {
        await AddDevice("ONLINE", 0);
        mqtt.SetupSequence(x => x.PublishSelfTestCommandAsync(DeviceCode, It.IsAny<string>()))
            .ReturnsAsync(true)
            .ReturnsAsync(false);
        var service = CreateService(TimeSpan.FromMilliseconds(50));

        var timeout = await service.TriggerSelfTestAsync(stationId, Guid.NewGuid());
        var retry = await service.TriggerSelfTestAsync(stationId, Guid.NewGuid());

        Assert.False(timeout.Success);
        Assert.Contains("Thiết bị chưa phản hồi Self-Test trong", timeout.Message);
        Assert.Null(timeout.Data);
        Assert.False(retry.Success);
        Assert.Contains("MQTT", retry.Message);
    }

    [Fact]
    public void Default_self_test_timeout_is_30_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), AdminStationLockerService.DefaultSelfTestTimeout);
        Assert.Equal(
            "Thiết bị chưa phản hồi Self-Test trong 30 giây.",
            AdminStationLockerService.FormatSelfTestTimeoutMessage(AdminStationLockerService.DefaultSelfTestTimeout));
    }

    [Fact]
    public async Task Diagnostics_falls_back_on_blank_timestamp_invalid_types_and_syncs_matching_device_locker()
    {
        await AddDevice("ONLINE", 0);
        var device = await db.IoTDevices.FirstAsync(d => d.DeviceCode == DeviceCode);
        var otherDeviceId = Guid.NewGuid();

        var ownLockerS = new Locker
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            IoTDeviceId = device.Id,
            LockerCode = "A-S1",
            Size = Domain.Enums.LockerSize.S,
            DoorState = "CLOSED"
        };
        var otherLockerS = new Locker
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            IoTDeviceId = otherDeviceId,
            LockerCode = "B-S1",
            Size = Domain.Enums.LockerSize.S,
            DoorState = "CLOSED"
        };
        var ownLockerM = new Locker
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            IoTDeviceId = device.Id,
            LockerCode = "A-M1",
            Size = Domain.Enums.LockerSize.M,
            DoorState = "CLOSED"
        };
        // Insert otherLockerS before ownLockerS so IoTDeviceId match must take precedence.
        db.Lockers.AddRange(otherLockerS, ownLockerS, ownLockerM);
        await db.SaveChangesAsync();

        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.Setup(x => x.PublishSelfTestCommandAsync(DeviceCode, It.IsAny<string>()))
            .ReturnsAsync((string _, string requestId) => { sent.SetResult(requestId); return true; });

        var notifications = new Mock<ILockerNotificationService>();
        var service = CreateService();
        var resultTask = service.TriggerSelfTestAsync(stationId, Guid.NewGuid());
        var requestId = await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var handler = new DiagnosticsEventHandler(db, notifications.Object, pending,
            NullLogger<DiagnosticsEventHandler>.Instance);

        var payload = $$"""
        {
          "deviceCode": "{{DeviceCode}}",
          "requestId": "{{requestId}}",
          "status": "HEALTHY",
          "durationMs": 1200,
          "wifiRssi": "invalid-string",
          "freeHeapBytes": 180000,
          "uptimeSeconds": 42,
          "timestamp": "",
          "relays": { "S": "OK", "M": "OK" },
          "doors": { "S": "open", "M": "UNKNOWN" }
        }
        """;

        await handler.HandleAsync($"smartlocker/devices/{DeviceCode}/diagnostics", payload, false, default);

        var result = await resultTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.Success);
        var report = Assert.IsType<Application.DTOs.Admin.DiagnosticsResultDto>(result.Data?.Diagnostics);
        Assert.Equal(-50, report.WifiRssi);
        Assert.False(string.IsNullOrWhiteSpace(report.Timestamp));
        Assert.True(DateTime.TryParse(report.Timestamp, out _));

        var refreshedOwnS = await db.Lockers.FindAsync(ownLockerS.Id);
        var refreshedOtherS = await db.Lockers.FindAsync(otherLockerS.Id);
        var refreshedOwnM = await db.Lockers.FindAsync(ownLockerM.Id);
        Assert.Equal("OPEN", refreshedOwnS?.DoorState);
        Assert.Equal("CLOSED", refreshedOtherS?.DoorState);
        Assert.Equal("CLOSED", refreshedOwnM?.DoorState);

        notifications.Verify(
            n => n.NotifyDoorStatusChangedAsync(stationId, ownLockerS.Id, "A-S1", "OPEN", It.IsAny<DateTimeOffset>()),
            Times.Once);
        notifications.Verify(
            n => n.NotifyDoorStatusChangedAsync(stationId, otherLockerS.Id, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>()),
            Times.Never);
    }

    private AdminStationLockerService CreateService(TimeSpan? selfTestTimeout = null) =>
        new(db, Mock.Of<IAuditLogService>(), pending, mqtt: mqtt.Object, selfTestTimeout: selfTestTimeout);

    private async Task AddDevice(string status, int minutesSinceLastSeen)
    {
        db.Stations.Add(new Station { Id = stationId, Name = "Self-Test Station" });
        db.IoTDevices.Add(new IoTDevice
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            DeviceCode = DeviceCode,
            ConnectivityStatus = status,
            LastSeenAt = DateTime.UtcNow.AddMinutes(-minutesSinceLastSeen)
        });
        await db.SaveChangesAsync();
    }

    public void Dispose() => db.Dispose();
}
