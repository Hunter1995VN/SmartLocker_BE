using API.Controllers;
using Application.DTOs.Common;
using Application.DTOs.Station;
using Domain.Entities;
using Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Quan.UseCases.Tests;

public class StationSearchTests
{
    [Fact]
    public async Task GetStations_ExcludesInactiveStations()
    {
        using var db = TestFixture.CreateDb();
        await TestFixture.SeedStationAsync(db, StationStatus.ACTIVE, "Dragon Bridge Station", "01 Bach Dang");
        await TestFixture.SeedStationAsync(db, StationStatus.MAINTENANCE, "Airport Terminal Station", "02 Duy Tan");
        await TestFixture.SeedStationAsync(db, StationStatus.INACTIVE, "Closed Old Station", "99 Tran Phu");

        var controller = new StationsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStations());
        var payload = Assert.IsType<ApiResponse<List<StationListItemDto>>>(ok.Value);

        Assert.True(payload.Success);
        Assert.Equal(2, payload.Data!.Count);
        Assert.DoesNotContain(payload.Data, s => s.Status == "INACTIVE");
    }

    [Fact]
    public async Task GetStations_FiltersByKeywordAndRadiusAndSortsByDistance()
    {
        using var db = TestFixture.CreateDb();
        await TestFixture.SeedStationAsync(db, StationStatus.ACTIVE, "Han Market Hub", "119 Tran Phu, Da Nang", 16.0680m, 108.2240m);
        await TestFixture.SeedStationAsync(db, StationStatus.ACTIVE, "My Khe Beach Hub", "200 Vo Nguyen Giap, Da Nang", 16.0590m, 108.2470m);
        await TestFixture.SeedStationAsync(db, StationStatus.ACTIVE, "Hoi An Hub", "05 Nguyen Thai Hoc, Hoi An", 15.8770m, 108.3280m);

        var controller = new StationsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStations(
            search: "Da Nang", userLat: 16.0678, userLng: 108.2208, radiusKm: 5.0));
        var payload = Assert.IsType<ApiResponse<List<StationListItemDto>>>(ok.Value);

        Assert.Equal(2, payload.Data!.Count);
        Assert.Equal("Han Market Hub", payload.Data[0].Name);
        Assert.True(payload.Data[0].DistanceKm <= payload.Data[1].DistanceKm);
    }

    [Fact]
    public async Task GetStation_ReturnsPricingAndAggregatedVisibleRatings()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db, StationStatus.ACTIVE, "Central Station");

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-REV-01",
            UserId = user.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.COMPLETED,
            StartAt = DateTime.UtcNow.AddHours(-3),
            EndAt = DateTime.UtcNow.AddHours(-1),
            CreatedAt = DateTime.UtcNow.AddHours(-3),
            UpdatedAt = DateTime.UtcNow.AddHours(-1)
        };
        db.Bookings.Add(booking);
        db.StationReviews.AddRange(
            new StationReview { Id = Guid.NewGuid(), BookingId = booking.Id, Stars = 5, IsHidden = false, CreatedAt = DateTime.UtcNow },
            new StationReview { Id = Guid.NewGuid(), BookingId = booking.Id, Stars = 3, IsHidden = false, CreatedAt = DateTime.UtcNow },
            new StationReview { Id = Guid.NewGuid(), BookingId = booking.Id, Stars = 1, IsHidden = true, CreatedAt = DateTime.UtcNow }
        );
        await db.SaveChangesAsync();

        var controller = new StationsController(db);
        var ok = Assert.IsType<OkObjectResult>(await controller.GetStation(station.Id));
        var payload = Assert.IsType<ApiResponse<StationDto>>(ok.Value);

        Assert.Equal(15000m, payload.Data!.PriceS);
        Assert.Equal(25000m, payload.Data.PriceM);
        Assert.Equal(35000m, payload.Data.PriceL);
        Assert.Equal(2, payload.Data.RatingCount);
        Assert.Equal(4.0, payload.Data.RatingAverage);
    }

    [Fact]
    public async Task GetStation_ReturnsNotFound_WhenStationDoesNotExist()
    {
        using var db = TestFixture.CreateDb();
        var controller = new StationsController(db);

        var result = await controller.GetStation(Guid.NewGuid());

        Assert.IsType<NotFoundObjectResult>(result);
    }
}
