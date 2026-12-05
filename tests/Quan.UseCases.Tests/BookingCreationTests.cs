using Application.DTOs.Booking;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Services;
using Xunit;

namespace Quan.UseCases.Tests;

public class BookingCreationTests
{
    [Fact]
    public async Task CalculateBookingPriceAsync_RoundsUpPartialBlocksAndComputesExactTotal()
    {
        using var db = TestFixture.CreateDb();
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);
        var pricing = new PricingService(db);

        var start = DateTime.UtcNow.AddHours(2);

        // 2 exact blocks of 1h at 15,000 VND/block = 30,000 VND
        var exactTotal = await pricing.CalculateBookingPriceAsync(station.Id, LockerSize.S, start, start.AddHours(2));
        // 1.5h rounds up to 2 blocks of 1h at 25,000 VND/block = 50,000 VND
        var roundedTotal = await pricing.CalculateBookingPriceAsync(station.Id, LockerSize.M, start, start.AddMinutes(90));
        // Invalid/zero duration returns 0
        var zeroTotal = await pricing.CalculateBookingPriceAsync(station.Id, LockerSize.L, start, start);

        Assert.Equal(30000m, exactTotal);
        Assert.Equal(50000m, roundedTotal);
        Assert.Equal(0m, zeroTotal);
    }

    [Fact]
    public async Task CalculateBookingPriceAsync_ThrowsWhenNoPricingPolicyExists()
    {
        using var db = TestFixture.CreateDb();
        var pricing = new PricingService(db);

        var start = DateTime.UtcNow.AddHours(1);
        var ex = await Assert.ThrowsAsync<Exception>(() =>
            pricing.CalculateBookingPriceAsync(Guid.NewGuid(), LockerSize.S, start, start.AddHours(2)));
        Assert.Contains("pricing policy", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateBookingAsync_RejectsInvalidSizeAndInvalidDates()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);
        var service = TestFixture.CreateBookingService(db);

        var invalidSizeResult = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "XL",
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3)
        });
        Assert.False(invalidSizeResult.Success);

        var endBeforeStartResult = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = DateTime.UtcNow.AddHours(4),
            EndAt = DateTime.UtcNow.AddHours(2)
        });
        Assert.False(endBeforeStartResult.Success);

        var pastStartResult = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = DateTime.UtcNow.AddHours(-2),
            EndAt = DateTime.UtcNow.AddHours(1)
        });
        Assert.False(pastStartResult.Success);
    }

    [Fact]
    public async Task CreateBookingAsync_RejectsUserWithOverdueDebtOrActiveOverdueStoredBooking()
    {
        using var db = TestFixture.CreateDb();
        var debtor = await TestFixture.SeedUserAsync(db, overdueDebt: 30000m);
        var cleanUser = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        db.Bookings.Add(new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-OVERDUE-STORED",
            UserId = cleanUser.Id,
            StationId = station.Id,
            Size = LockerSize.M,
            Status = BookingStatus.STORED,
            StartAt = DateTime.UtcNow.AddHours(-5),
            EndAt = DateTime.UtcNow.AddHours(-1),
            CreatedAt = DateTime.UtcNow.AddHours(-5),
            UpdatedAt = DateTime.UtcNow.AddHours(-5)
        });
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);
        var request = new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3)
        };

        var debtorResult = await service.CreateBookingAsync(debtor.Id, request);
        var overdueStoredResult = await service.CreateBookingAsync(cleanUser.Id, request);

        Assert.False(debtorResult.Success);
        Assert.False(overdueStoredResult.Success);
    }

    [Fact]
    public async Task CreateBookingAsync_RejectsInactiveStation()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db, status: StationStatus.MAINTENANCE);
        var service = TestFixture.CreateBookingService(db);

        var result = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3)
        });

        Assert.False(result.Success);
    }
}
