using Domain.Entities;
using Domain.Enums;
using Moq;
using PayOS.Models.Webhooks;
using Xunit;

namespace Quan.UseCases.Tests;

public class PaymentWebhookTests
{
    [Fact]
    public async Task ProcessPayOSWebhookAsync_ConfirmsBookingAndIssuesAccessCredential_WhenSignatureIsValid()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-PAY-01",
            UserId = user.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.PENDING_PAYMENT,
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Amount = 30000m,
            Kind = PaymentKind.BASE,
            Status = PaymentStatus.PENDING,
            OrderCode = "123456789",
            Gateway = "PAYOS",
            CreatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        var gateway = TestFixture.CreateMockGateway();
        gateway.Setup(g => g.VerifyWebhookAsync(It.IsAny<object>()))
            .ReturnsAsync((123456789L, true));

        var service = TestFixture.CreatePaymentService(db, gatewayMock: gateway);
        var result = await service.ProcessPayOSWebhookAsync(new Webhook());

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.True(result.Data!.IsSuccess);
        Assert.Equal("PAID", result.Data.Status);

        var updatedBooking = db.Bookings.Single(b => b.Id == booking.Id);
        Assert.Equal(BookingStatus.CONFIRMED, updatedBooking.Status);

        var credential = db.AccessCredentials.Single(c => c.BookingId == booking.Id);
        Assert.True(credential.IsActive);
        Assert.Equal("mock.hmac.token", credential.OfflinePayload);
        Assert.False(string.IsNullOrWhiteSpace(credential.AccessCodeHash));
    }

    [Fact]
    public async Task ProcessPayOSWebhookAsync_IsIdempotent_WhenWebhookIsReplayed()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-PAY-IDEM",
            UserId = user.Id,
            StationId = station.Id,
            Size = LockerSize.M,
            Status = BookingStatus.PENDING_PAYMENT,
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Amount = 25000m,
            Kind = PaymentKind.BASE,
            Status = PaymentStatus.PENDING,
            OrderCode = "987654321",
            Gateway = "PAYOS",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var gateway = TestFixture.CreateMockGateway();
        gateway.Setup(g => g.VerifyWebhookAsync(It.IsAny<object>()))
            .ReturnsAsync((987654321L, true));

        var service = TestFixture.CreatePaymentService(db, gatewayMock: gateway);
        var first = await service.ProcessPayOSWebhookAsync(new Webhook());
        var second = await service.ProcessPayOSWebhookAsync(new Webhook());

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.True(second.Data!.IsSuccess);
        Assert.Equal(1, db.AccessCredentials.Count(c => c.BookingId == booking.Id));
    }

    [Fact]
    public async Task ProcessPayOSWebhookAsync_RejectsInvalidPayloadOrFailedSignatureVerification()
    {
        using var db = TestFixture.CreateDb();
        var gateway = TestFixture.CreateMockGateway();
        gateway.Setup(g => g.VerifyWebhookAsync(It.IsAny<object>()))
            .ReturnsAsync((0L, false));

        var service = TestFixture.CreatePaymentService(db, gatewayMock: gateway);

        var invalidTypeResult = await service.ProcessPayOSWebhookAsync("not-a-webhook");
        var unverifiedResult = await service.ProcessPayOSWebhookAsync(new Webhook());

        Assert.False(invalidTypeResult.Success);
        Assert.False(unverifiedResult.Success);
    }

    [Fact]
    public async Task ProcessPayOSReturnAsync_DoesNotTrustSpoofedPaidStatusWhenDatabaseIsStillPending()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-RET-01",
            UserId = user.Id,
            StationId = station.Id,
            Size = LockerSize.S,
            Status = BookingStatus.PENDING_PAYMENT,
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(2),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Amount = 15000m,
            Kind = PaymentKind.BASE,
            Status = PaymentStatus.PENDING,
            OrderCode = "555666777",
            Gateway = "PAYOS",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var service = TestFixture.CreatePaymentService(db);
        var returnResult = await service.ProcessPayOSReturnAsync(555666777L, "PAID");

        Assert.True(returnResult.Success);
        Assert.False(returnResult.Data!.IsSuccess);
        Assert.Equal("PENDING", returnResult.Data.Status);
        Assert.Equal(BookingStatus.PENDING_PAYMENT, db.Bookings.Single(b => b.Id == booking.Id).Status);
    }
}
