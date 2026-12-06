namespace Hung.UseCases.Tests;

using API.Controllers;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Persistence;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

/// <summary>
/// UC-T07: thông báo "Gia hạn tủ thành công" phải được lưu vào chuông thông báo (giống đặt tủ / trả tủ)
/// và mọi NotificationType lưu xuống phải nằm trong ràng buộc chk_Notif_Type của bảng Notifications.
/// </summary>
public class ExtensionReceiptNotificationTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly Mock<ILockerNotificationService> _signalR = new();
    private readonly Guid _userId = Guid.NewGuid();

    public ExtensionReceiptNotificationTests()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<SmartLockerDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<ISmartLockerDbContext>(sp => sp.GetRequiredService<SmartLockerDbContext>());
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        db.Users.Add(new User { Id = _userId, FullName = "Hải Quân", Email = "traveler@example.com", Status = UserStatus.ACTIVE });
        db.SaveChanges();
    }

    public void Dispose() => _services.Dispose();

    private UserAlertService CreateService(ISmartLockerDbContext db)
    {
        // SMTP not configured: email is recorded as FAILED, no real mail is sent.
        var smtp = new Mock<IOptionsSnapshot<SmtpSettings>>();
        smtp.Setup(s => s.Value).Returns(new SmtpSettings());
        return new UserAlertService(db, smtp.Object, NullLogger<UserAlertService>.Instance, _signalR.Object);
    }

    private ExtensionReceipt Receipt(Guid bookingId, Guid paymentId, string orderCode) => new(
        UserId: _userId,
        BookingId: bookingId,
        PaymentId: paymentId,
        BookingCode: "BK-20261206-2898",
        OrderCode: orderCode,
        StationName: "SmartLocker Tủ Di Động",
        StationAddress: "Đà Nẵng",
        LockerCode: "DAD-L-01",
        Size: "L",
        OldEndAtUtc: new DateTime(2026, 12, 6, 8, 53, 0, DateTimeKind.Utc),
        NewEndAtUtc: new DateTime(2026, 12, 6, 9, 53, 0, DateTimeKind.Utc),
        Amount: 25000m,
        PaidAtUtc: new DateTime(2026, 12, 6, 5, 52, 51, DateTimeKind.Utc));

    [Fact]
    public async Task ExtensionReceipt_StoresBellNotificationShownAsBookingExtended()
    {
        var bookingId = Guid.NewGuid();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();

        await CreateService(db).SendExtensionReceiptAsync(Receipt(bookingId, Guid.NewGuid(), "26120605525152"));

        var push = Assert.Single(await db.Notifications.Where(n => n.BookingId == bookingId && n.Channel == "PUSH").ToListAsync());
        Assert.Contains("Gia hạn", push.Title);
        Assert.Equal("BOOKING_EXTENDED", NotificationsController.ResolveDisplayNotificationType(push));

        var all = await db.Notifications.Where(n => n.BookingId == bookingId).ToListAsync();
        Assert.All(all, n => Assert.Contains(n.NotificationType, UserAlertService.DbAllowedNotificationTypes));
        Assert.Contains(all, n => n.Channel == "EMAIL");

        _signalR.Verify(s => s.NotifyUserNotificationsChangedAsync(_userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExtensionReceipt_IsStoredOnlyOncePerPayment()
    {
        var bookingId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var service = CreateService(db);

        // Webhook and return-page sync can both confirm the same payment.
        await service.SendExtensionReceiptAsync(Receipt(bookingId, paymentId, "26120605079453"));
        await service.SendExtensionReceiptAsync(Receipt(bookingId, paymentId, "26120605079453"));

        Assert.Single(await db.Notifications.Where(n => n.BookingId == bookingId && n.Channel == "PUSH").ToListAsync());
    }

    [Theory]
    [InlineData("BOOKING_EXTENDED", "GENERIC")]
    [InlineData("BOOKING_CANCELLED", "GENERIC")]
    [InlineData("BOOKING_EXPIRED", "GENERIC")]
    [InlineData("BOOKING_HOLD_15M", "GENERIC")]
    [InlineData("OVERDUE_SETTLED", "GENERIC")]
    [InlineData("BOOKING_CONFIRMED", "BOOKING_CONFIRMED")]
    [InlineData("CHECK_IN_STORED", "STORED_CONFIRM")]
    [InlineData("BOOKING_COMPLETED", "COMPLETED")]
    [InlineData("SECURITY_PASSWORD_RESET", "INCIDENT_ALERT")]
    public void StoredNotificationType_AlwaysSatisfiesDatabaseCheckConstraint(string requested, string expected)
    {
        var stored = UserAlertService.ToDbNotificationType(requested);
        Assert.Equal(expected, stored);
        Assert.Contains(stored, UserAlertService.DbAllowedNotificationTypes);
    }

    [Fact]
    public async Task NotifyUserAsync_ExtendedNotificationIsSavedAndShownAsExtended()
    {
        var bookingId = Guid.NewGuid();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();

        await CreateService(db).NotifyUserAsync(_userId, UserAlertCategory.BookingConfirm, "BOOKING_EXTENDED",
            "Gia hạn đơn BK-1 thành công", "Đã gia hạn.", "Booking extended", "Extended.", bookingId: bookingId);

        var push = Assert.Single(await db.Notifications.Where(n => n.BookingId == bookingId && n.Channel == "PUSH").ToListAsync());
        Assert.Equal("GENERIC", push.NotificationType);
        Assert.Equal("BOOKING_EXTENDED", NotificationsController.ResolveDisplayNotificationType(push));
    }
}
