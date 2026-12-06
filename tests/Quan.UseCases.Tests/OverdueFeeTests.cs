using Domain.Entities;
using Domain.Enums;
using Infrastructure.Services;
using Moq;
using Xunit;

namespace Quan.UseCases.Tests;

public class OverdueFeeTests
{
    [Fact]
    public async Task CalculateOverdueFee_ReturnsZeroWithinGracePeriod_AndRoundsUpHourlyPastGrace()
    {
        using var db = TestFixture.CreateDb();
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S); // Grace=15m, OverdueFeePerHour=30,000
        var pricing = new PricingService(db);

        var endAt = DateTime.UtcNow.AddHours(-2);

        var withinGrace = new Booking
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            Size = LockerSize.S,
            EndAt = endAt,
            CheckedOutAt = endAt.AddMinutes(10)
        };
        var oneMinutePastGrace = new Booking
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            Size = LockerSize.S,
            EndAt = endAt,
            CheckedOutAt = endAt.AddMinutes(16)
        };
        var seventyFiveMinutesPastGrace = new Booking
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            Size = LockerSize.S,
            EndAt = endAt,
            CheckedOutAt = endAt.AddMinutes(90) // 90 - 15 = 75 mins -> rounds up to 2 hours
        };

        Assert.Equal(0m, pricing.CalculateOverdueFee(withinGrace, policyS));
        Assert.Equal(30000m, pricing.CalculateOverdueFee(oneMinutePastGrace, policyS));
        Assert.Equal(60000m, pricing.CalculateOverdueFee(seventyFiveMinutesPastGrace, policyS));
    }

    [Fact]
    public async Task PayOverdueFeeAsync_CanRetryAfterGatewayFailureWithoutLeavingPendingPayment()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var endAt = DateTime.UtcNow.AddHours(-2); // 120 mins overdue - 15 grace = 105 mins -> 2h * 30k = 60,000
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-OVR-01",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            IsOverdue = true,
            OverdueSince = endAt,
            StartAt = endAt.AddHours(-2),
            EndAt = endAt,
            CreatedAt = endAt.AddHours(-2),
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var failingGateway = TestFixture.CreateMockGateway();
        failingGateway.Setup(g => g.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("Gateway unavailable."));
        var failed = await TestFixture.CreateBookingService(db, gatewayMock: failingGateway)
            .PayOverdueFeeAsync(user.Id, booking.Id);
        Assert.False(failed.Success);
        Assert.Empty(db.Payments);

        var gateway = TestFixture.CreateMockGateway();
        var service = TestFixture.CreateBookingService(db, gatewayMock: gateway);

        var result = await service.PayOverdueFeeAsync(user.Id, booking.Id);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Equal(60000m, result.Data!.Amount);
        Assert.StartsWith("https://pay.payos.vn/web/", result.Data.PaymentUrl);

        var payment = db.Payments.Single(p => p.BookingId == booking.Id && p.Kind == PaymentKind.OVERDUE);
        Assert.Equal(PaymentStatus.PENDING, payment.Status);
        Assert.Equal(60000m, payment.Amount);
        gateway.Verify(
            g => g.CreatePaymentLinkAsync(
                It.IsAny<long>(),
                60000,
                It.IsAny<string>(),
                It.Is<string>(u => u == $"https://www.smartlocker.id.vn/?paymentFlow=overdue&bookingId={booking.Id}"),
                It.Is<string>(u => u == $"https://www.smartlocker.id.vn/?paymentFlow=overdue&paymentCancelled=1&bookingId={booking.Id}")),
            Times.Once);
    }

    [Fact]
    public async Task GetUserBookingsAsync_PopulatesCurrentOverdueFeeAndHours_MatchingPayOverdueAmount()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, lockers, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);
        policyS.PricePerBlock = 10000m;
        policyS.OverdueFeePerHour = 15000m; // Size S: 15,000 VND/h
        policyS.GracePeriodMinutes = 15;
        await db.SaveChangesAsync();

        // Simulate BK-20261205-1547: 25h35m past EndAt -> 25h20m past 15m grace -> 26 hours * 15,000 = 390,000 VND
        var endAt = DateTime.UtcNow.AddHours(-25).AddMinutes(-35);
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-20261205-1547",
            UserId = user.Id,
            StationId = station.Id,
            LockerId = lockers.First().Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            IsOverdue = true,
            OverdueSince = endAt.AddMinutes(15),
            StartAt = endAt.AddHours(-1),
            EndAt = endAt,
            CheckedInAt = endAt.AddHours(-1),
            BaseAmount = 10000m,
            CreatedAt = endAt.AddHours(-1),
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var gateway = TestFixture.CreateMockGateway();
        var service = TestFixture.CreateBookingService(db, gatewayMock: gateway);

        var listRes = await service.GetUserBookingsAsync(user.Id, null, 1, 20);
        Assert.True(listRes.Success);
        var item = Assert.Single(listRes.Data!.Items);
        Assert.True(item.IsOverdue);
        Assert.Equal(26, item.OverdueHours);
        Assert.Equal(15, item.GracePeriodMinutes);
        Assert.Equal(15000m, item.OverdueFeePerHour);
        Assert.Equal(390000m, item.CurrentOverdueFee);

        var detailRes = await service.GetBookingByIdAsync(user.Id, booking.Id);
        Assert.True(detailRes.Success);
        Assert.Equal(390000m, detailRes.Data!.CurrentOverdueFee);

        var payRes = await service.PayOverdueFeeAsync(user.Id, booking.Id);
        Assert.True(payRes.Success);
        Assert.Equal(item.CurrentOverdueFee, payRes.Data!.Amount);
    }

    [Fact]
    public async Task PayOverdueFeeAsync_RejectsNonStoredOrNonOverdueBooking()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var confirmedBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-OVR-CONF",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED,
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var activeNonOverdueStored = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-OVR-NOTYET",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            IsOverdue = false,
            StartAt = DateTime.UtcNow.AddHours(-1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.AddRange(confirmedBooking, activeNonOverdueStored);
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);

        var nonStoredResult = await service.PayOverdueFeeAsync(user.Id, confirmedBooking.Id);
        var nonOverdueResult = await service.PayOverdueFeeAsync(user.Id, activeNonOverdueStored.Id);

        Assert.False(nonStoredResult.Success);
        Assert.False(nonOverdueResult.Success);
    }
}
