using API.Controllers;
using API.Services;
using Application.DTOs.Booking;
using Application.DTOs.Common;
using Application.DTOs.Kiosk;
using Application.DTOs.Payment;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Mqtt;
using Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hung.UseCases.Tests;

public class WalkInTests : IDisposable
{
    private readonly SmartLockerDbContext db = new(new DbContextOptionsBuilder<SmartLockerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IBookingService> bookings = new();
    private WalkInController Controller => new(db, bookings.Object) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

    [Theory]
    [InlineData("XL", 3, "guest@example.com")]
    [InlineData("S", 0, "guest@example.com")]
    [InlineData("S", 73, "guest@example.com")]
    [InlineData("S", 3, "bad-email")]
    [InlineData("S", 3, "0901234567")]
    public async Task InvalidWalkInNeverCreatesBooking(string size, int hours, string email)
    {
        Assert.IsType<BadRequestObjectResult>(await Controller.Create(new(Guid.NewGuid(), size, hours, email)));
        bookings.VerifyNoOtherCalls(); Assert.Empty(db.Users);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task WrongOrExpiredSecretCannotReadGuestTicket(bool expired)
    {
        var secret = new string('A', 64);
        var booking = new Booking { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = BookingStatus.PENDING_PAYMENT };
        var session = new WalkInSession { Id = Guid.NewGuid(), Booking = booking, BookingId = booking.Id,
            SecretHash = OnlineTicket.HashPin(secret), ExpiresAt = DateTime.UtcNow.AddMinutes(expired ? -1 : 30) };
        db.Add(session); await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await Controller.Status(session.Id, new(expired ? secret : new string('B', 64))));
        bookings.VerifyNoOtherCalls();
    }

    [Fact] public async Task GuestStatusUsesStoredOwnerAndPaymentReconciliationService()
    {
        var secret = new string('A', 64);
        var booking = new Booking { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = BookingStatus.PENDING_PAYMENT };
        var session = new WalkInSession { Id = Guid.NewGuid(), Booking = booking, BookingId = booking.Id,
            SecretHash = OnlineTicket.HashPin(secret), ExpiresAt = DateTime.UtcNow.AddMinutes(30) };
        db.Add(session); await db.SaveChangesAsync();
        bookings.Setup(x => x.GetBookingByIdAsync(booking.UserId, booking.Id)).ReturnsAsync(
            ApiResponse<BookingDto>.SuccessResponse(new BookingDto { Id = booking.Id, Status = "PENDING_PAYMENT" }));
        var result = Assert.IsType<OkObjectResult>(await Controller.Status(session.Id, new(secret)));
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("PENDING_PAYMENT", json); Assert.Contains("\"AccessCode\":null", json);
        bookings.Verify(x => x.GetBookingByIdAsync(booking.UserId, booking.Id), Times.Once);
    }
    // ── UC-T15: nhánh hủy đơn chưa thanh toán, ô sẵn sàng và trả PIN ──
    private async Task<(WalkInSession session, string secret, Booking booking)> Session(BookingStatus status, int expiresInMinutes = 30)
    {
        var secret = new string('C', 64);
        var booking = new Booking { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = status };
        var session = new WalkInSession { Id = Guid.NewGuid(), Booking = booking, BookingId = booking.Id,
            SecretHash = OnlineTicket.HashPin(secret), ExpiresAt = DateTime.UtcNow.AddMinutes(expiresInMinutes) };
        db.Add(session); await db.SaveChangesAsync();
        return (session, secret, booking);
    }
    private void StubBooking(Booking booking, string status, string? accessCode = null) =>
        bookings.Setup(x => x.GetBookingByIdAsync(booking.UserId, booking.Id)).ReturnsAsync(
            ApiResponse<BookingDto>.SuccessResponse(new BookingDto { Id = booking.Id, Status = status, AccessCode = accessCode }));

    [Fact] public async Task UnpaidWalkInCanBeCancelledAndSessionEnds()
    {
        var (session, secret, booking) = await Session(BookingStatus.PENDING_PAYMENT);
        StubBooking(booking, "PENDING_PAYMENT");
        bookings.Setup(x => x.CancelBookingAsync(booking.UserId, booking.Id, It.IsAny<CancelBookingRequest>()))
            .ReturnsAsync(ApiResponse<BookingDto>.SuccessResponse(new BookingDto { Id = booking.Id, Status = "CANCELLED" }));
        var ok = Assert.IsType<OkObjectResult>(await Controller.Cancel(session.Id, new(secret, null)));
        Assert.Contains("CANCELLED", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        bookings.Verify(x => x.CancelBookingAsync(booking.UserId, booking.Id, It.Is<CancelBookingRequest>(r => r.Reason!.Contains("Walk-in"))), Times.Once);
        Assert.True((await db.WalkInSessions.FindAsync(session.Id))!.ExpiresAt <= DateTime.UtcNow);
        // Phiên đã kết thúc: không đọc được vé nữa.
        Assert.IsType<NotFoundResult>(await Controller.Status(session.Id, new(secret)));
    }

    [Theory] [InlineData("CONFIRMED")] [InlineData("STORED")] [InlineData("CANCELLED")]
    public async Task PaidOrFinishedWalkInIsNeverCancelledFromKiosk(string status)
    {
        var (session, secret, booking) = await Session(Enum.Parse<BookingStatus>(status));
        StubBooking(booking, status);
        Assert.IsType<ConflictObjectResult>(await Controller.Cancel(session.Id, new(secret, null)));
        bookings.Verify(x => x.CancelBookingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancelBookingRequest>()), Times.Never);
    }

    [Fact] public async Task PaidPaymentBlocksCancelEvenIfStatusLagsBehind()
    {
        var (session, secret, booking) = await Session(BookingStatus.PENDING_PAYMENT);
        db.Payments.Add(new Payment { Id = Guid.NewGuid(), BookingId = booking.Id, Status = PaymentStatus.PAID, Amount = 15000 });
        await db.SaveChangesAsync();
        StubBooking(booking, "PENDING_PAYMENT");
        Assert.IsType<ConflictObjectResult>(await Controller.Cancel(session.Id, new(secret, null)));
        bookings.Verify(x => x.CancelBookingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancelBookingRequest>()), Times.Never);
    }

    [Theory] [InlineData("wrong")] [InlineData("short")] [InlineData("expired")]
    public async Task CancelRequiresTheSessionSecretAndLiveSession(string variant)
    {
        var (session, secret, booking) = await Session(BookingStatus.PENDING_PAYMENT, variant == "expired" ? -1 : 30);
        var attempt = variant switch { "wrong" => new string('D', 64), "short" => "abc", _ => secret };
        var result = await Controller.Cancel(session.Id, new(attempt, null));
        Assert.True(result is NotFoundResult or BadRequestResult);
        bookings.Verify(x => x.CancelBookingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancelBookingRequest>()), Times.Never);
    }

    [Fact] public async Task ConfirmedGuestStatusReturnsPinOnlyToSecretHolder()
    {
        var (session, secret, booking) = await Session(BookingStatus.CONFIRMED);
        StubBooking(booking, "CONFIRMED", "01234567");
        var ok = Assert.IsType<OkObjectResult>(await Controller.Status(session.Id, new(secret)));
        Assert.Contains("01234567", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        Assert.IsType<NotFoundResult>(await Controller.Status(session.Id, new(new string('E', 64))));
    }

    [Fact] public async Task StationWithoutReadyLockerNeverCreatesGuestOrBooking()
    {
        var station = new Station { Id = Guid.NewGuid(), Name = "Trạm không có ô", Status = StationStatus.ACTIVE };
        db.Stations.Add(station); await db.SaveChangesAsync();
        var bad = Assert.IsType<BadRequestObjectResult>(await Controller.Create(new(station.Id, "S", 3, "guest@example.com")));
        Assert.Contains("ô tủ phù hợp", System.Text.Json.JsonSerializer.Serialize(bad.Value, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Empty(db.Users); Assert.Empty(db.WalkInSessions);
        bookings.VerifyNoOtherCalls();
    }

    [Fact] public async Task ReservedSizeWithoutFreeCapacityNeverCreatesGuestOrBooking()
    {
        var now = DateTime.UtcNow;
        var station = new Station { Id = Guid.NewGuid(), Name = "Trạm đã đặt hết", Status = StationStatus.ACTIVE };
        var device = new IoTDevice { Id = Guid.NewGuid(), StationId = station.Id, DeviceCode = "ESP-01", ConnectivityStatus = "ONLINE", LastSeenAt = now };
        var locker = new Locker { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id, LockerCode = "L-01", Size = LockerSize.L, BusinessStatus = LockerBusinessStatus.AVAILABLE, HealthStatus = LockerHealthStatus.HEALTHY, DoorState = "CLOSED" };
        var existing = new Booking { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), StationId = station.Id, LockerId = null, Size = LockerSize.L, Status = BookingStatus.CONFIRMED, StartAt = now.AddMinutes(-10), EndAt = now.AddHours(2), BookingCode = "BK-TEST-1" };
        db.AddRange(station, device, locker, existing);
        await db.SaveChangesAsync();
        var bad = Assert.IsType<BadRequestObjectResult>(await Controller.Create(new(station.Id, "L", 1, "guest@example.com")));
        Assert.Contains("ô tủ phù hợp", System.Text.Json.JsonSerializer.Serialize(bad.Value, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Empty(db.Users); Assert.Empty(db.WalkInSessions);
        bookings.VerifyNoOtherCalls();
    }

    [Theory] [InlineData("0901234567")] [InlineData("++++12345678")] [InlineData("not-an-email")] [InlineData("a@guest.invalid")]
    public async Task WalkInRequiresARealEmailAddress(string email)
    {
        Assert.IsType<BadRequestObjectResult>(await Controller.Create(new(Guid.NewGuid(), "M", 2, email)));
        Assert.Empty(db.Users); bookings.VerifyNoOtherCalls();
    }

    [Fact] public async Task EndToEndWalkInCreatePayAndCheckInWorksWithRealServices()
    {
        var now = DateTime.UtcNow;
        var station = new Station { Id = Guid.NewGuid(), Name = "SmartLocker Tủ Di Động", Status = StationStatus.ACTIVE, OpensAt = TimeOnly.MinValue, ClosesAt = new TimeOnly(23, 59) };
        var device = new IoTDevice { Id = Guid.NewGuid(), StationId = station.Id, DeviceCode = "ESP32-TEST", ConnectivityStatus = "ONLINE", LastSeenAt = now };
        var locker = new Locker { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id, LockerCode = "DAD-M-01", Size = LockerSize.M, BusinessStatus = LockerBusinessStatus.AVAILABLE, HealthStatus = LockerHealthStatus.HEALTHY, DoorState = "CLOSED" };
        var policy = new PricingPolicy { Id = Guid.NewGuid(), StationId = station.Id, Size = LockerSize.M, PricePerBlock = 15000m, BlockHours = 1, MinHours = 1, MaxHours = 72, OverdueFeePerHour = 22500m, EffectiveFrom = now.AddDays(-1) };
        db.AddRange(station, device, locker, policy);
        await db.SaveChangesAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["JwtSettings:SecretKey"] = "TestSecretKeyForUnitTestingAtLeast32Bytes!",
            ["OfflineTicket:HmacSecret"] = "TestOfflineHmacSecretAtLeast32Bytes!"
        }).Build();
        var pinProtector = new AccessPinProtector(config);
        var offlineTicket = new OfflineTicketService(db, config, NullLogger<OfflineTicketService>.Instance, pinProtector);
        var pricing = new PricingService(db);
        var gateway = new Mock<IPaymentGatewayService>();
        gateway.Setup(g => g.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new PaymentLinkResult { CheckoutUrl = "https://pay.payos.vn/web/test", PaymentLinkId = "pl_123", QrCode = "000201010212..." });
        gateway.Setup(g => g.GetPaymentStatusAsync(It.IsAny<long>())).ReturnsAsync("PAID");

        var paymentService = new PaymentService(db, gateway.Object, offlineTicket, NullLogger<PaymentService>.Instance, pinProtector);
        var realBookings = new BookingService(db, pricing, gateway.Object, paymentService, offlineTicket, NullLogger<BookingService>.Instance, pinProtector: pinProtector);
        var realController = new WalkInController(db, realBookings) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

        var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

        // 1. Create Walk-in booking & session
        var createRes = Assert.IsType<OkObjectResult>(await realController.Create(new(station.Id, "M", 1, "guest@example.com")));
        var createJson = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(createRes.Value, jsonOpts)).RootElement;
        var sessionId = createJson.GetProperty("id").GetGuid();
        var secret = createJson.GetProperty("secret").GetString()!;
        var bookingId = createJson.GetProperty("payment").GetProperty("bookingId").GetGuid();
        Assert.Equal(15000m, createJson.GetProperty("payment").GetProperty("amount").GetDecimal());
        Assert.Equal("000201010212...", createJson.GetProperty("payment").GetProperty("qrCode").GetString());

        // 2. Poll Status (gateway reports PAID -> PaymentService issues 8-digit PIN)
        var statusRes = Assert.IsType<OkObjectResult>(await realController.Status(sessionId, new(secret)));
        var statusJson = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(statusRes.Value, jsonOpts)).RootElement;
        Assert.Equal("CONFIRMED", statusJson.GetProperty("status").GetString());
        var pin = statusJson.GetProperty("accessCode").GetString()!;
        Assert.Matches(@"^\d{8}$", pin);

        // 3. Kiosk Check-in with that 8-digit PIN unlocks ESP32 via MQTT
        var mqtt = new Mock<IMqttPublishService>();
        mqtt.Setup(m => m.PublishUnlockCommandAsync("ESP32-TEST", locker.Id, "DAD-M-01", It.IsAny<string?>(), 500)).ReturnsAsync(true);
        var kioskService = new KioskService(db, mqtt.Object, new Mock<ILockerNotificationService>().Object, pricing, NullLogger<KioskService>.Instance);
        var checkIn = await kioskService.CheckInAsync(new KioskCheckInRequest { StationId = station.Id, CredentialType = "ACCESS_CODE", Payload = pin });
        Assert.True(checkIn.Success);
        Assert.Equal(bookingId, checkIn.Data!.BookingId);
        Assert.Equal("DAD-M-01", checkIn.Data.LockerCode);
        mqtt.Verify(m => m.PublishUnlockCommandAsync("ESP32-TEST", locker.Id, "DAD-M-01", It.IsAny<string?>(), 500), Times.Once);
    }

    public void Dispose() => db.Dispose();
}
