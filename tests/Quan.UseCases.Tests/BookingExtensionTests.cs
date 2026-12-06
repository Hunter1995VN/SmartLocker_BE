using Application.DTOs.Booking;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Services;
using Moq;
using Xunit;

namespace Quan.UseCases.Tests;

public class BookingExtensionTests
{
    [Fact]
    public async Task ExtendBookingAsync_CreatesExtensionPaymentAndLink_ForStoredBooking()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var startAt = DateTime.UtcNow.AddHours(-1);
        var endAt = DateTime.UtcNow.AddHours(1);
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-EXT-01",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            StartAt = startAt,
            EndAt = endAt,
            CreatedAt = startAt,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var gateway = TestFixture.CreateMockGateway();
        var service = TestFixture.CreateBookingService(db, gatewayMock: gateway);

        var result = await service.ExtendBookingAsync(user.Id, booking.Id, new ExtendBookingRequest
        {
            NewEndAt = endAt.AddHours(2)
        });

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Equal(30000m, result.Data!.Amount);
        Assert.StartsWith("https://pay.payos.vn/web/", result.Data.PaymentUrl);

        var payment = db.Payments.Single(p => p.BookingId == booking.Id && p.Kind == PaymentKind.EXTENSION);
        Assert.Equal(PaymentStatus.PENDING, payment.Status);
        Assert.Equal(30000m, payment.Amount);
        gateway.Verify(
            g => g.CreatePaymentLinkAsync(
                It.IsAny<long>(),
                30000,
                It.IsAny<string>(),
                It.Is<string>(u => u.StartsWith("https://www.smartlocker.id.vn/") && u.Contains($"bookingId={booking.Id}")),
                It.Is<string>(u => u.StartsWith("https://www.smartlocker.id.vn/") && u.Contains("paymentCancelled=1"))),
            Times.Once);
    }

    [Fact]
    public async Task ExtendBookingAsync_IncludesOverdueFee_WhenBookingIsOverdue()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var startAt = DateTime.UtcNow.AddHours(-4);
        var endAt = DateTime.UtcNow.AddHours(-2); // 120 mins ago; grace 15 mins => 105 mins overdue => 2 hours * 30,000 = 60,000 VND
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-EXT-OVR",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            IsOverdue = true,
            OverdueSince = endAt,
            StartAt = startAt,
            EndAt = endAt,
            CreatedAt = startAt,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);
        var newEndAt = DateTime.UtcNow.AddHours(1);
        var expectedExtension = await new PricingService(db).CalculateExtensionPriceAsync(booking, newEndAt);
        var expectedOverdue = new PricingService(db).CalculateOverdueFee(booking, policyS);

        var result = await service.ExtendBookingAsync(user.Id, booking.Id, new ExtendBookingRequest { NewEndAt = newEndAt });

        Assert.True(result.Success);
        Assert.Equal(expectedExtension + expectedOverdue, result.Data!.Amount);
    }

    [Fact]
    public async Task ExtendBookingAsync_RejectsNonStoredBooking_NonPositiveExtension_AndExceedingMaxHours()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var confirmedBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-EXT-CONF",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED,
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var storedBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-EXT-STORED",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            StartAt = DateTime.UtcNow.AddHours(-1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.AddRange(confirmedBooking, storedBooking);
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);

        var notStored = await service.ExtendBookingAsync(user.Id, confirmedBooking.Id, new ExtendBookingRequest
        {
            NewEndAt = confirmedBooking.EndAt.AddHours(1)
        });
        var earlierEnd = await service.ExtendBookingAsync(user.Id, storedBooking.Id, new ExtendBookingRequest
        {
            NewEndAt = storedBooking.EndAt.AddMinutes(-10)
        });
        var exceedsMax = await service.ExtendBookingAsync(user.Id, storedBooking.Id, new ExtendBookingRequest
        {
            NewEndAt = storedBooking.StartAt.AddHours(policyS.MaxHours + 5)
        });

        Assert.False(notStored.Success);
        Assert.False(earlierEnd.Success);
        Assert.False(exceedsMax.Success);
    }

    [Fact]
    public async Task ExtendBookingAsync_ReusesRecentPendingExtensionPayment()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-EXT-REUSE",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            StartAt = DateTime.UtcNow.AddHours(-1),
            EndAt = DateTime.UtcNow.AddHours(1),
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Kind = PaymentKind.EXTENSION,
            Status = PaymentStatus.PENDING,
            Amount = 15000m,
            OrderCode = "11223344",
            PaymentLink = "https://pay.payos.vn/web/11223344",
            CreatedAt = DateTime.UtcNow.AddMinutes(-2)
        });
        await db.SaveChangesAsync();

        var gateway = TestFixture.CreateMockGateway();
        var service = TestFixture.CreateBookingService(db, gatewayMock: gateway);

        var result = await service.ExtendBookingAsync(user.Id, booking.Id, new ExtendBookingRequest
        {
            NewEndAt = booking.EndAt.AddHours(1)
        });

        Assert.True(result.Success);
        Assert.Equal("https://pay.payos.vn/web/11223344", result.Data!.PaymentUrl);
        gateway.Verify(g => g.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
