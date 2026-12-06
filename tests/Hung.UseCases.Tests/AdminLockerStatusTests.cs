using Application.DTOs.Admin;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class AdminLockerStatusTests : IDisposable
{
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IAuditLogService> auditLog = new();
    private readonly Guid adminId = Guid.NewGuid();
    private readonly AdminStationLockerService service;

    public AdminLockerStatusTests()
    {
        service = new AdminStationLockerService(db, auditLog.Object, new PendingSelfTests());
    }

    public void Dispose() => db.Dispose();

    private Locker SeedLocker(LockerBusinessStatus status = LockerBusinessStatus.MAINTENANCE,
        LockerHealthStatus health = LockerHealthStatus.WARNING, string doorState = "UNKNOWN")
    {
        var station = new Station { Id = Guid.NewGuid(), Name = "FPT", Address = "Da Nang", Status = StationStatus.ACTIVE };
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            LockerCode = "S-05",
            Size = LockerSize.S,
            BusinessStatus = status,
            HealthStatus = health,
            DoorState = doorState,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Stations.Add(station);
        db.Lockers.Add(locker);
        db.SaveChanges();
        return locker;
    }

    [Fact]
    public async Task RestoreToAvailable_AllowsUnknownDoorState_WhenHealthy()
    {
        var locker = SeedLocker(LockerBusinessStatus.DISABLED, LockerHealthStatus.CRITICAL, "UNKNOWN");

        var result = await service.UpdateLockerStatusAsync(locker.Id, new UpdateLockerStatusRequest
        {
            BusinessStatus = LockerBusinessStatus.AVAILABLE,
            HealthStatus = LockerHealthStatus.HEALTHY,
            Reason = "  Đã kiểm tra sẵn sàng  "
        }, adminId);

        Assert.True(result.Success);
        Assert.Equal(LockerBusinessStatus.AVAILABLE, locker.BusinessStatus);
        Assert.Equal(LockerHealthStatus.HEALTHY, locker.HealthStatus);
        Assert.Equal("Đã kiểm tra sẵn sàng", locker.Notes);
    }

    [Fact]
    public async Task RestoreToAvailable_BlocksOpenDoor_AndUnhealthyLocker()
    {
        var locker = SeedLocker(LockerBusinessStatus.MAINTENANCE, LockerHealthStatus.WARNING, "OPEN");

        var unhealthy = await service.UpdateLockerStatusAsync(locker.Id, new UpdateLockerStatusRequest
        {
            BusinessStatus = LockerBusinessStatus.AVAILABLE,
            HealthStatus = LockerHealthStatus.WARNING,
            Reason = "Khôi phục sẵn sàng"
        }, adminId);
        Assert.False(unhealthy.Success);

        var openDoor = await service.UpdateLockerStatusAsync(locker.Id, new UpdateLockerStatusRequest
        {
            BusinessStatus = LockerBusinessStatus.AVAILABLE,
            HealthStatus = LockerHealthStatus.HEALTHY,
            Reason = "Khôi phục sẵn sàng"
        }, adminId);
        Assert.False(openDoor.Success);
        Assert.Equal(LockerBusinessStatus.MAINTENANCE, locker.BusinessStatus);

        locker.DoorState = "CLOSED";
        await db.SaveChangesAsync();

        var closedDoor = await service.UpdateLockerStatusAsync(locker.Id, new UpdateLockerStatusRequest
        {
            BusinessStatus = LockerBusinessStatus.AVAILABLE,
            HealthStatus = LockerHealthStatus.HEALTHY,
            Reason = "Đã đóng cửa hoàn tất"
        }, adminId);
        Assert.True(closedDoor.Success);
        Assert.Equal(LockerBusinessStatus.AVAILABLE, locker.BusinessStatus);
    }
}
