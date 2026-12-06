using API.Controllers;
using Application.DTOs.Common;
using Application.DTOs.Station;
using Domain.Entities;
using Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Quan.UseCases.Tests;

public class LockerAvailabilityTests
{
    [Fact]
    public async Task GetStation_ReturnsRealTimeAvailabilityBySize_ExcludingOverlappingBookingsAndMaintenanceLockers()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, device, lockers, _) = await TestFixture.SeedStationAsync(db);
        foreach (var locker in lockers)
        {
            locker.DoorState = "CLOSED";
        }

        // Add extra lockers: 1 healthy S, 1 maintenance M, 1 offline L
        var offlineDevice = new IoTDevice
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            DeviceCode = "IOT-OFFLINE",
            ConnectivityStatus = "OFFLINE",
            LastSeenAt = DateTime.UtcNow.AddMinutes(-10),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.IoTDevices.Add(offlineDevice);
        db.Lockers.AddRange(
            new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = device.Id,
                LockerCode = "S-02",
                Size = LockerSize.S,
                BusinessStatus = LockerBusinessStatus.AVAILABLE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                DoorState = "CLOSED",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            },
            new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = device.Id,
                LockerCode = "M-02",
                Size = LockerSize.M,
                BusinessStatus = LockerBusinessStatus.MAINTENANCE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                DoorState = "CLOSED",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            },
            new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = offlineDevice.Id,
                LockerCode = "L-02",
                Size = LockerSize.L,
                BusinessStatus = LockerBusinessStatus.AVAILABLE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                DoorState = "CLOSED",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        );

        var start = DateTime.UtcNow.AddHours(1);
        var end = start.AddHours(2);

        // Overlapping CONFIRMED reservation on Size S (reduces S from 2 -> 1)
        // Active PENDING_PAYMENT reservation on Size M (reduces M from 1 -> 0)
        // Expired PENDING_PAYMENT reservation on Size L (does NOT reduce L, stays 1)
        db.Bookings.AddRange(
            new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-AVL-S",
                UserId = user.Id,
                StationId = station.Id,
                Size = LockerSize.S,
                Status = BookingStatus.CONFIRMED,
                StartAt = start.AddMinutes(-30),
                EndAt = end.AddMinutes(30),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            },
            new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-AVL-M",
                UserId = user.Id,
                StationId = station.Id,
                Size = LockerSize.M,
                Status = BookingStatus.PENDING_PAYMENT,
                PaymentExpiresAt = DateTime.UtcNow.AddMinutes(10),
                StartAt = start,
                EndAt = end,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            },
            new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-AVL-L-EXP",
                UserId = user.Id,
                StationId = station.Id,
                Size = LockerSize.L,
                Status = BookingStatus.PENDING_PAYMENT,
                PaymentExpiresAt = DateTime.UtcNow.AddMinutes(-5),
                StartAt = start,
                EndAt = end,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        );
        await db.SaveChangesAsync();

        var controller = new StationsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStation(station.Id, start, end));
        var payload = Assert.IsType<ApiResponse<StationDto>>(ok.Value);

        Assert.Equal(1, payload.Data!.AvailableS);
        Assert.Equal(0, payload.Data.AvailableM);
        Assert.Equal(1, payload.Data.AvailableL);
    }

    [Fact]
    public async Task GetStation_ReturnsZeroAvailability_WhenStationIsInMaintenance()
    {
        using var db = TestFixture.CreateDb();
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db, status: StationStatus.MAINTENANCE);

        var controller = new StationsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStation(station.Id));
        var payload = Assert.IsType<ApiResponse<StationDto>>(ok.Value);

        Assert.Equal(0, payload.Data!.AvailableS);
        Assert.Equal(0, payload.Data.AvailableM);
        Assert.Equal(0, payload.Data.AvailableL);
    }

    [Fact]
    public async Task GetStation_ReturnsBadRequest_WhenTimeRangeIsInvalid()
    {
        using var db = TestFixture.CreateDb();
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var start = DateTime.UtcNow.AddHours(3);
        var end = DateTime.UtcNow.AddHours(1);

        var controller = new StationsController(db);
        var badRequest = await controller.GetStation(station.Id, start, end);

        Assert.IsType<BadRequestObjectResult>(badRequest);
    }
}
