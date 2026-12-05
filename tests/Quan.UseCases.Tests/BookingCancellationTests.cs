using Application.DTOs.Booking;
using Domain.Entities;
using Domain.Enums;
using Xunit;

namespace Quan.UseCases.Tests;

public class BookingCancellationTests
{
    [Fact]
    public async Task GetCancelPreviewAsync_ReturnsEarlyLateAndDailyLimitRefundTiers()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S); // Cutoff=2h, Early=100%, Late=50%

        var earlyBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-CAN-EARLY",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED,
            StartAt = DateTime.UtcNow.AddHours(5),
            EndAt = DateTime.UtcNow.AddHours(7),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var lateBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-CAN-LATE",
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
        db.Bookings.AddRange(earlyBooking, lateBooking);
        db.Payments.AddRange(
            new Payment
            {
                Id = Guid.NewGuid(),
                BookingId = earlyBooking.Id,
                Kind = PaymentKind.BASE,
                Status = PaymentStatus.PAID,
                Amount = 30000m,
                OrderCode = "100001",
                CreatedAt = DateTime.UtcNow
            },
            new Payment
            {
                Id = Guid.NewGuid(),
                BookingId = lateBooking.Id,
                Kind = PaymentKind.BASE,
                Status = PaymentStatus.PAID,
                Amount = 30000m,
                OrderCode = "100002",
                CreatedAt = DateTime.UtcNow
            }
        );
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);

        var earlyPreview = await service.GetCancelPreviewAsync(user.Id, earlyBooking.Id);
        var latePreview = await service.GetCancelPreviewAsync(user.Id, lateBooking.Id);

        Assert.True(earlyPreview.Success);
        Assert.Equal(1.00m, earlyPreview.Data!.RefundRate);
        Assert.Equal(30000m, earlyPreview.Data.RefundAmount);

        Assert.True(latePreview.Success);
        Assert.Equal(0.50m, latePreview.Data!.RefundRate);
        Assert.Equal(15000m, latePreview.Data.RefundAmount);

        // Seed 2 already cancelled bookings updated today -> triggers daily refund limit (0%)
        db.Bookings.AddRange(
            new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-CAN-OLD1",
                UserId = user.Id,
                StationId = station.Id,
                Size = LockerSize.S,
                Status = BookingStatus.CANCELLED,
                StartAt = DateTime.UtcNow.AddHours(4),
                EndAt = DateTime.UtcNow.AddHours(5),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            },
            new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-CAN-OLD2",
                UserId = user.Id,
                StationId = station.Id,
                Size = LockerSize.S,
                Status = BookingStatus.CANCELLED,
                StartAt = DateTime.UtcNow.AddHours(4),
                EndAt = DateTime.UtcNow.AddHours(5),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            }
        );
        await db.SaveChangesAsync();

        var cappedPreview = await service.GetCancelPreviewAsync(user.Id, earlyBooking.Id);
        Assert.True(cappedPreview.Success);
        Assert.Equal(0m, cappedPreview.Data!.RefundRate);
        Assert.Equal(0m, cappedPreview.Data.RefundAmount);
    }

    [Fact]
    public async Task CancelBookingAsync_CancelsConfirmedBookingAndCreatesRefundPayment()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-CAN-DO",
            UserId = user.Id,
            StationId = station.Id,
            PricingPolicyId = policyS.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED,
            StartAt = DateTime.UtcNow.AddHours(5),
            EndAt = DateTime.UtcNow.AddHours(7),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Kind = PaymentKind.BASE,
            Status = PaymentStatus.PAID,
            Amount = 30000m,
            OrderCode = "200001",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);
        var result = await service.CancelBookingAsync(user.Id, booking.Id, new CancelBookingRequest
        {
            Reason = "Change of travel schedule"
        });

        Assert.True(result.Success);
        var updated = db.Bookings.Single(b => b.Id == booking.Id);
        Assert.Equal(BookingStatus.CANCELLED, updated.Status);
        Assert.Equal(1.00m, updated.CancelPolicyRate);
        Assert.Equal("Change of travel schedule", updated.CancellationReason);

        var refundPayment = db.Payments.Single(p => p.BookingId == booking.Id && p.Kind == PaymentKind.REFUND);
        Assert.Equal(30000m, refundPayment.Amount);
    }

    [Fact]
    public async Task CancelBookingAsync_RejectsStoredAndUnauthorizedBookings()
    {
        using var db = TestFixture.CreateDb();
        var owner = await TestFixture.SeedUserAsync(db);
        var intruder = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var storedBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-CAN-STORED",
            UserId = owner.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.STORED,
            StartAt = DateTime.UtcNow.AddHours(-1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            UpdatedAt = DateTime.UtcNow
        };
        var confirmedBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-CAN-AUTH",
            UserId = owner.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.CONFIRMED,
            StartAt = DateTime.UtcNow.AddHours(4),
            EndAt = DateTime.UtcNow.AddHours(6),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.AddRange(storedBooking, confirmedBooking);
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);

        var storedResult = await service.CancelBookingAsync(owner.Id, storedBooking.Id, new CancelBookingRequest { Reason = "Test" });
        var unauthorizedResult = await service.CancelBookingAsync(intruder.Id, confirmedBooking.Id, new CancelBookingRequest { Reason = "Test" });

        Assert.False(storedResult.Success);
        Assert.False(unauthorizedResult.Success);
    }
}
