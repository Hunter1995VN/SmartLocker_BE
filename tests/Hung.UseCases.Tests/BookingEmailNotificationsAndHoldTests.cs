namespace Hung.UseCases.Tests;

using System.Text.Json;
using Application.DTOs.Booking;
using Application.DTOs.Payment;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.BackgroundJobs;
using Infrastructure.Mqtt;
using Infrastructure.Persistence;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

public class BookingEmailNotificationsAndHoldTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly Mock<IPaymentGatewayService> _gateway = new();
    private readonly Mock<IUserAlertService> _alert = new();
    private readonly Mock<IOfflineTicketService> _offline = new();
    private readonly Mock<ILockerNotificationService> _signalR = new();
    private readonly Mock<IAccessPinProtector> _protector = new();
    private readonly Mock<IPricingService> _pricing = new();
    private readonly Guid _stationId = Guid.NewGuid();
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly Guid _lockerId = Guid.NewGuid();
    private readonly Guid _policyId = Guid.NewGuid();
    private readonly Guid _userA = Guid.NewGuid();
    private readonly Guid _userB = Guid.NewGuid();

    public BookingEmailNotificationsAndHoldTests()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<SmartLockerDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<ISmartLockerDbContext>(sp => sp.GetRequiredService<SmartLockerDbContext>());
        services.AddSingleton(_gateway.Object);
        services.AddSingleton(_alert.Object);
        services.AddSingleton(_offline.Object);
        services.AddSingleton(_signalR.Object);
        services.AddSingleton(_protector.Object);
        services.AddSingleton(_pricing.Object);
        services.AddSingleton<ILogger<BookingService>>(NullLogger<BookingService>.Instance);
        services.AddSingleton<ILogger<PaymentService>>(NullLogger<PaymentService>.Instance);
        services.AddSingleton<ILogger<DoorEventHandler>>(NullLogger<DoorEventHandler>.Instance);
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<IBookingService, BookingService>();
        services.AddScoped<DoorEventHandler>();

        _protector.Setup(x => x.Protect(It.IsAny<Guid>(), It.IsAny<string>())).Returns<Guid, string>((_, p) => "p:" + p);
        _gateway.Setup(x => x.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new PaymentLinkResult { CheckoutUrl = "https://payos.test/checkout", PaymentLinkId = "pl_1" });
        _gateway.Setup(x => x.CancelPaymentLinkAsync(It.IsAny<long>(), It.IsAny<string>())).ReturnsAsync(true);

        _services = services.BuildServiceProvider();
        SeedBaseData();
    }

    private void SeedBaseData()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var station = new Station { Id = _stationId, Name = "Trạm Đà Nẵng", Address = "Hải Châu", Status = StationStatus.ACTIVE };
        var device = new IoTDevice
        {
            Id = _deviceId,
            StationId = _stationId,
            DeviceCode = "ESP32-TEST-01",
            ConnectivityStatus = "ONLINE",
            LastSeenAt = DateTime.UtcNow
        };
        var policy = new PricingPolicy
        {
            Id = _policyId,
            StationId = _stationId,
            Size = LockerSize.M,
            BlockHours = 1,
            PricePerBlock = 20000,
            MinHours = 1,
            MaxHours = 24
        };
        var locker = new Locker
        {
            Id = _lockerId,
            StationId = _stationId,
            IoTDeviceId = _deviceId,
            LockerCode = "M-01",
            Size = LockerSize.M,
            BusinessStatus = LockerBusinessStatus.AVAILABLE,
            HealthStatus = LockerHealthStatus.HEALTHY,
            DoorState = "CLOSED"
        };
        var u1 = new User { Id = _userA, FullName = "Nguyễn Văn A", Email = "usera@gmail.com", Status = UserStatus.ACTIVE };
        var u2 = new User { Id = _userB, FullName = "Trần Thị B", Email = "userb@gmail.com", Status = UserStatus.ACTIVE };
        db.Stations.Add(station);
        db.IoTDevices.Add(device);
        db.PricingPolicies.Add(policy);
        db.Lockers.Add(locker);
        db.Users.AddRange(u1, u2);
        db.SaveChanges();

        _pricing.Setup(p => p.GetActivePolicyAsync(_stationId, LockerSize.M)).ReturnsAsync(policy);
        _pricing.Setup(p => p.CalculateBookingPriceAsync(_stationId, LockerSize.M, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(60000m);
        _pricing.Setup(p => p.CalculateRefundAmount(It.IsAny<Booking>())).Returns(0m);
    }

    [Fact]
    public async Task CreateBookingHoldsFor15MinutesBlocksOtherUserAndSendsNotification()
    {
        using var scope = _services.CreateScope();
        var bookingService = scope.ServiceProvider.GetRequiredService<IBookingService>();

        var now = DateTime.UtcNow;
        var resA = await bookingService.CreateBookingAsync(_userA, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = now,
            EndAt = now.AddHours(3)
        });

        Assert.True(resA.Success);
        Assert.NotNull(resA.Data);
        Assert.InRange(resA.Data!.PaymentExpiresAt, now.AddMinutes(14), now.AddMinutes(16));

        // User B không thể đặt khi tủ đang trong 15 phút giữ chỗ
        var resB = await bookingService.CreateBookingAsync(_userB, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = now,
            EndAt = now.AddHours(2)
        });
        Assert.False(resB.Success);

        _alert.Verify(a => a.NotifyUserAsync(
            _userA,
            UserAlertCategory.BookingConfirm,
            "BOOKING_HOLD_15M",
            It.Is<string>(t => t.Contains("15 phút")),
            It.Is<string>(b => b.Contains("15 phút") && b.Contains("thanh toán")),
            It.IsAny<string>(),
            It.IsAny<string>(),
            resA.Data.BookingId,
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelBookingNotifiesUserWithRealTimeTimestamp()
    {
        using var scope = _services.CreateScope();
        var bookingService = scope.ServiceProvider.GetRequiredService<IBookingService>();

        var now = DateTime.UtcNow;
        var created = await bookingService.CreateBookingAsync(_userA, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = now,
            EndAt = now.AddHours(2)
        });
        Assert.True(created.Success);

        var cancelled = await bookingService.CancelBookingAsync(_userA, created.Data!.BookingId, new CancelBookingRequest
        {
            Reason = "Thay đổi lịch trình"
        });
        Assert.True(cancelled.Success);
        Assert.Equal("CANCELLED", cancelled.Data!.Status);

        _alert.Verify(a => a.NotifyUserAsync(
            _userA,
            UserAlertCategory.BookingConfirm,
            "BOOKING_CANCELLED",
            It.Is<string>(t => t.Contains("hủy")),
            It.Is<string>(b => b.Contains("GMT+7") && b.Contains("Thay đổi lịch trình")),
            It.IsAny<string>(),
            It.IsAny<string>(),
            created.Data.BookingId,
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DoorEventHandlerSendsStoredAndReturnedAlertsWithRealTimestamps()
    {
        Guid bookingId;
        var openAt = DateTimeOffset.UtcNow.AddSeconds(-20);
        var closeAt = DateTimeOffset.UtcNow.AddSeconds(-10);

        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var locker = await db.Lockers.SingleAsync(l => l.Id == _lockerId);
            locker.BusinessStatus = LockerBusinessStatus.RESERVED;
            locker.DoorState = "OPEN";
            locker.LastDoorEventAt = openAt.UtcDateTime;

            var booking = new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-DOOR-1",
                UserId = _userA,
                StationId = _stationId,
                LockerId = _lockerId,
                Size = LockerSize.M,
                Status = BookingStatus.CONFIRMED,
                StartAt = openAt.UtcDateTime,
                EndAt = openAt.UtcDateTime.AddHours(2),
                CheckedInAt = openAt.UtcDateTime.AddSeconds(-5),
                BaseAmount = 40000
            };
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
            bookingId = booking.Id;
        }

        // 1. Đóng cửa gửi tủ -> STORED_CONFIRM
        using (var scope = _services.CreateScope())
        {
            var handler = scope.ServiceProvider.GetRequiredService<DoorEventHandler>();
            var payload = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                eventId = Guid.NewGuid(),
                deviceCode = "ESP32-TEST-01",
                lockerId = _lockerId,
                doorState = "CLOSED",
                occurredAt = closeAt
            });
            await handler.HandleAsync("smartlocker/devices/ESP32-TEST-01/door", payload, false, CancellationToken.None);
        }

        _alert.Verify(a => a.NotifyUserAsync(
            _userA,
            UserAlertCategory.BookingConfirm,
            "STORED_CONFIRM",
            It.Is<string>(t => t.Contains("Gửi tủ thành công")),
            It.Is<string>(b => b.Contains("M-01") && b.Contains("GMT+7")),
            It.IsAny<string>(),
            It.IsAny<string>(),
            bookingId,
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // 2. Mở & đóng cửa trả tủ -> COMPLETED
        var pickupOpen = DateTimeOffset.UtcNow.AddSeconds(-5);
        var pickupClose = DateTimeOffset.UtcNow.AddSeconds(-1);
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var locker = await db.Lockers.SingleAsync(l => l.Id == _lockerId);
            var booking = await db.Bookings.SingleAsync(b => b.Id == bookingId);
            booking.CheckedOutAt = pickupOpen.UtcDateTime.AddSeconds(-1);
            locker.DoorState = "OPEN";
            locker.LastDoorEventAt = pickupOpen.UtcDateTime;
            await db.SaveChangesAsync();

            var handler = scope.ServiceProvider.GetRequiredService<DoorEventHandler>();
            var payload = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                eventId = Guid.NewGuid(),
                deviceCode = "ESP32-TEST-01",
                lockerId = _lockerId,
                doorState = "CLOSED",
                occurredAt = pickupClose
            });
            await handler.HandleAsync("smartlocker/devices/ESP32-TEST-01/door", payload, false, CancellationToken.None);
        }

        _alert.Verify(a => a.NotifyUserAsync(
            _userA,
            UserAlertCategory.BookingConfirm,
            "COMPLETED",
            It.Is<string>(t => t.Contains("Trả tủ thành công")),
            It.Is<string>(b => b.Contains("M-01") && b.Contains("GMT+7")),
            It.IsAny<string>(),
            It.IsAny<string>(),
            bookingId,
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OverdueCheckJobSendsExpiryReminderOncePerCycleAndReAlertsAfterExtension()
    {
        Guid bookingId;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var booking = new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-EXP-1",
                UserId = _userA,
                StationId = _stationId,
                LockerId = _lockerId,
                Size = LockerSize.M,
                Status = BookingStatus.STORED,
                StartAt = DateTime.UtcNow.AddHours(-2),
                CheckedInAt = DateTime.UtcNow.AddHours(-2),
                EndAt = DateTime.UtcNow.AddMinutes(12),
                CreatedAt = DateTime.UtcNow.AddHours(-2)
            };
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
            bookingId = booking.Id;
        }

        _alert.Setup(a => a.NotifyUserAsync(
                It.IsAny<Guid>(), It.IsAny<UserAlertCategory>(), "EXPIRY_WARNING",
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UserAlertCategory, string, string, string, string, string, Guid?, string?, CancellationToken>(
                (uid, _, type, title, body, _, _, bid, _, _) =>
                {
                    using var s = _services.CreateScope();
                    var d = s.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
                    d.Notifications.Add(new Notification
                    {
                        Id = Guid.NewGuid(),
                        UserId = uid,
                        BookingId = bid,
                        Channel = "PUSH",
                        Status = "SENT",
                        NotificationType = type,
                        Title = title,
                        Body = body,
                        CreatedAt = DateTime.UtcNow
                    });
                    d.SaveChanges();
                })
            .Returns(Task.CompletedTask);

        var job = new OverdueCheckJob(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OverdueCheckJob>.Instance);

        // Chạy 2 lần liên tiếp trong cùng chu kỳ -> chỉ nhắc 1 lần
        await job.RunOnceAsync();
        await job.RunOnceAsync();

        _alert.Verify(a => a.NotifyUserAsync(
            _userA, UserAlertCategory.ExpiryWarning, "EXPIRY_WARNING",
            It.Is<string>(t => t.Contains("M-01")),
            It.Is<string>(b => b.Contains("gia hạn") && b.Contains("GMT+7")),
            It.IsAny<string>(), It.IsAny<string>(), bookingId, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Khách gia hạn thêm -> tạo BookingExtension mới và dời EndAt -> đến gần hạn mới phải nhắc lại lần 2
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var booking = await db.Bookings.SingleAsync(b => b.Id == bookingId);
            var oldEnd = booking.EndAt;
            booking.EndAt = DateTime.UtcNow.AddMinutes(11);
            booking.ExtensionCount = 1;
            db.BookingExtensions.Add(new BookingExtension
            {
                Id = Guid.NewGuid(),
                BookingId = bookingId,
                OldEndAt = oldEnd,
                NewEndAt = booking.EndAt,
                ExtendedAt = DateTime.UtcNow.AddSeconds(1)
            });
            await db.SaveChangesAsync();
        }

        await job.RunOnceAsync();

        _alert.Verify(a => a.NotifyUserAsync(
            _userA, UserAlertCategory.ExpiryWarning, "EXPIRY_WARNING",
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            bookingId, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task UserAlertServiceSkipsGuestInvalidEmailAndStoresVietnamesePushNotification()
    {
        var guestId = Guid.NewGuid();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        db.Users.Add(new User
        {
            Id = guestId,
            FullName = "Khách tại kiosk",
            Email = guestId.ToString("N") + "@guest.invalid",
            Status = UserStatus.ACTIVE
        });
        await db.SaveChangesAsync();

        var smtpOptions = Microsoft.Extensions.Options.Options.Create(new SmtpSettings
        {
            Host = "smtp.gmail.com",
            Port = 587,
            Username = "REPLACE_ME",
            Password = "your-app-password"
        });
        var mockSnapshot = new Mock<Microsoft.Extensions.Options.IOptionsSnapshot<SmtpSettings>>();
        mockSnapshot.Setup(x => x.Value).Returns(smtpOptions.Value);

        var alertService = new UserAlertService(db, mockSnapshot.Object, NullLogger<UserAlertService>.Instance);
        await alertService.NotifyUserAsync(
            guestId,
            UserAlertCategory.BookingConfirm,
            "BOOKING_HOLD_15M",
            "Giữ chỗ tủ 15 phút",
            "Hệ thống giữ chỗ 15 phút.",
            "15-Minute Locker Hold",
            "Held for 15 minutes.",
            bookingId: null,
            deepLink: "/booking-payment");

        var notifs = await db.Notifications.Where(n => n.UserId == guestId).ToListAsync();
        Assert.Single(notifs);
        Assert.Equal("PUSH", notifs[0].Channel);
        // chk_Notif_Type does not allow BOOKING_HOLD_15M: it is stored as GENERIC and shown as a hold notice.
        Assert.Equal("GENERIC", notifs[0].NotificationType);
        Assert.Equal("BOOKING_HOLD_15M", API.Controllers.NotificationsController.ResolveDisplayNotificationType(notifs[0]));
    }

    [Fact]
    public async Task ExtendBookingReturnsVietQrAndOrderCodeOnCreateAndReuse()
    {
        _gateway.Setup(x => x.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new PaymentLinkResult
            {
                CheckoutUrl = "https://payos.test/ext",
                PaymentLinkId = "pl_ext",
                QrCode = "00020101021238570010A000000727012700069704220113VQRQTEST",
                AccountNumber = "0123456789",
                AccountName = "SMARTLOCKER",
                Bin = "970422"
            });

        Guid bookingId;
        var baseEnd = DateTime.UtcNow.AddHours(2);
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var booking = new Booking
            {
                Id = Guid.NewGuid(),
                BookingCode = "BK-EXT-QR-1",
                UserId = _userA,
                StationId = _stationId,
                LockerId = _lockerId,
                PricingPolicyId = _policyId,
                Size = LockerSize.M,
                Status = BookingStatus.STORED,
                StartAt = DateTime.UtcNow.AddHours(-1),
                EndAt = baseEnd,
                BaseAmount = 40000
            };
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
            bookingId = booking.Id;
        }

        _pricing.Setup(p => p.CalculateExtensionPriceAsync(It.IsAny<Booking>(), It.IsAny<DateTime>())).ReturnsAsync(20000m);

        using (var scope = _services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<IBookingService>();
            var first = await svc.ExtendBookingAsync(_userA, bookingId, new ExtendBookingRequest { NewEndAt = baseEnd.AddHours(1) });
            Assert.True(first.Success);
            Assert.NotNull(first.Data);
            Assert.Equal("00020101021238570010A000000727012700069704220113VQRQTEST", first.Data!.QrCode);
            Assert.Equal("0123456789", first.Data.AccountNumber);
            Assert.Equal("SMARTLOCKER", first.Data.AccountName);
            Assert.Equal("970422", first.Data.Bin);
            Assert.True(first.Data.OrderCode > 0);

            // Gọi lại lần 2 (idempotent reuse) vẫn phải giữ nguyên QR & OrderCode
            var second = await svc.ExtendBookingAsync(_userA, bookingId, new ExtendBookingRequest { NewEndAt = baseEnd.AddHours(1) });
            Assert.True(second.Success);
            Assert.Equal(first.Data.QrCode, second.Data!.QrCode);
            Assert.Equal(first.Data.OrderCode, second.Data.OrderCode);
            Assert.Equal(first.Data.Bin, second.Data.Bin);
        }
    }

    [Fact]
    public async Task DelegationPinAcceptsSpacesOnCheckoutAndExplainsWrongModeOnCheckIn()
    {
        var mqtt = new Mock<IMqttPublishService>();
        mqtt.Setup(m => m.PublishUnlockCommandAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>()))
            .ReturnsAsync(true);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var locker = await db.Lockers.SingleAsync(l => l.Id == _lockerId);
        locker.BusinessStatus = LockerBusinessStatus.OCCUPIED;
        locker.DoorState = "CLOSED";

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = "BK-DEL-1",
            UserId = _userA,
            StationId = _stationId,
            LockerId = _lockerId,
            PricingPolicyId = _policyId,
            Size = LockerSize.M,
            Status = BookingStatus.STORED,
            StartAt = DateTime.UtcNow.AddHours(-1),
            EndAt = DateTime.UtcNow.AddHours(2),
            AccessCredential = new AccessCredential
            {
                Id = Guid.NewGuid(),
                AccessCodeHash = OnlineTicket.HashPin("11223344"),
                IsActive = true
            }
        };
        var delegation = new PickupDelegation
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            Contact = "friend@gmail.com",
            PinHash = OnlineTicket.HashPin("89515429"),
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        };
        db.Bookings.Add(booking);
        db.PickupDelegations.Add(delegation);
        await db.SaveChangesAsync();

        var kiosk = new KioskService(
            db,
            mqtt.Object,
            _signalR.Object,
            _pricing.Object,
            NullLogger<KioskService>.Instance);

        // 1. Nhập nhầm ở màn hình Check-in -> báo rõ đây là mã ủy quyền lấy đồ
        var checkInRes = await kiosk.CheckInAsync(new Application.DTOs.Kiosk.KioskCheckInRequest
        {
            StationId = _stationId,
            CredentialType = "ACCESS_CODE",
            Payload = "8951 5429"
        });
        Assert.False(checkInRes.Success);
        Assert.Contains("ủy quyền", checkInRes.Message);

        // 2. Nhập đúng ở màn hình Check-out (kể cả có dấu cách copy từ Gmail) -> mở tủ thành công
        var checkOutRes = await kiosk.CheckOutAsync(new Application.DTOs.Kiosk.KioskCheckOutRequest
        {
            StationId = _stationId,
            CredentialType = "ACCESS_CODE",
            Payload = "8951 5429"
        });
        Assert.True(checkOutRes.Success);
        Assert.NotNull(delegation.UsedAt);
    }

    [Fact]
    public async Task CreateBookingRejectsInvalidScheduleTimestamps()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var station = await db.Stations.SingleAsync(s => s.Id == _stationId);
        station.OpensAt = new TimeOnly(8, 0);
        station.ClosesAt = new TimeOnly(22, 0);
        await db.SaveChangesAsync();

        var bookingService = scope.ServiceProvider.GetRequiredService<IBookingService>();
        var now = DateTime.UtcNow;

        // 1. Giờ bắt đầu trong quá khứ
        var pastRes = await bookingService.CreateBookingAsync(_userA, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = now.AddHours(-1),
            EndAt = now.AddHours(2)
        });
        Assert.False(pastRes.Success);

        // 2. Đặt trước quá 30 ngày
        var farRes = await bookingService.CreateBookingAsync(_userA, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = now.AddDays(31),
            EndAt = now.AddDays(31).AddHours(2)
        });
        Assert.False(farRes.Success);

        // 3. Giờ đến nằm ngoài giờ mở cửa của trạm (03:00 GMT+7 = 20:00 UTC hôm trước)
        var tomorrowVn = DateTime.UtcNow.AddHours(7).Date.AddDays(1);
        var outsideUtc = DateTime.SpecifyKind(tomorrowVn.AddHours(3).AddHours(-7), DateTimeKind.Utc);
        var outsideRes = await bookingService.CreateBookingAsync(_userA, new CreateBookingRequest
        {
            StationId = _stationId,
            Size = "M",
            StartAt = outsideUtc,
            EndAt = outsideUtc.AddHours(2)
        });
        Assert.False(outsideRes.Success);
        Assert.Contains("ngoài giờ hoạt động", outsideRes.Message);
    }

    [Fact]
    public async Task OverdueCheckJobSendsEscalatingOverdueMilestonesWithoutDuplicates()
    {
        var bookingId = Guid.NewGuid();
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            db.Bookings.Add(new Booking
            {
                Id = bookingId,
                BookingCode = "BK-OV-ESC",
                UserId = _userA,
                StationId = _stationId,
                LockerId = _lockerId,
                Size = LockerSize.M,
                Status = BookingStatus.STORED,
                IsOverdue = true,
                OverdueSince = DateTime.UtcNow.AddHours(-7),
                StartAt = DateTime.UtcNow.AddHours(-10),
                EndAt = DateTime.UtcNow.AddHours(-8),
                CheckedInAt = DateTime.UtcNow.AddHours(-10)
            });
            await db.SaveChangesAsync();
        }

        _alert.Setup(a => a.NotifyUserAsync(
                _userA, UserAlertCategory.OverduePenalty,
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), bookingId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UserAlertCategory, string, string, string, string, string, Guid?, string?, CancellationToken>(
                (uid, _, type, title, body, _, _, bid, _, _) =>
                {
                    using var s = _services.CreateScope();
                    var d = s.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
                    d.Notifications.Add(new Notification
                    {
                        Id = Guid.NewGuid(),
                        UserId = uid,
                        BookingId = bid,
                        NotificationType = type,
                        Title = title,
                        Body = body,
                        CreatedAt = DateTime.UtcNow
                    });
                    d.SaveChanges();
                })
            .Returns(Task.CompletedTask);

        var job = new OverdueCheckJob(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OverdueCheckJob>.Instance);

        // At 7h overdue -> sends OVERDUE_6H once (second run does not duplicate)
        await job.RunOnceAsync();
        await job.RunOnceAsync();
        _alert.Verify(a => a.NotifyUserAsync(
            _userA, UserAlertCategory.OverduePenalty, "OVERDUE_6H",
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            bookingId, "/overdue-debt", It.IsAny<CancellationToken>()), Times.Once);

        // Advance OverdueSince to 73h ago -> sends OVERDUE_72H_WARNING (highest reached milestone) once
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            var b = await db.Bookings.SingleAsync(x => x.Id == bookingId);
            b.OverdueSince = DateTime.UtcNow.AddHours(-73);
            await db.SaveChangesAsync();
        }

        await job.RunOnceAsync();
        await job.RunOnceAsync();
        _alert.Verify(a => a.NotifyUserAsync(
            _userA, UserAlertCategory.OverduePenalty, "OVERDUE_72H_WARNING",
            It.IsAny<string>(), It.Is<string>(m => m.Contains("72")), It.IsAny<string>(), It.IsAny<string>(),
            bookingId, "/overdue-debt", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AbandonedPropertyServiceSendsAbandonNoticeOnCreateAndApprove()
    {
        var staffId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();

        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
            db.Users.AddRange(
                new User { Id = staffId, FullName = "Staff A", Email = "staff-ab@test.com", Role = UserRole.STAFF, Status = UserStatus.ACTIVE },
                new User { Id = adminId, FullName = "Admin A", Email = "admin-ab@test.com", Role = UserRole.ADMIN, Status = UserStatus.ACTIVE });
            db.Bookings.Add(new Booking
            {
                Id = bookingId,
                BookingCode = "BK-AB-72",
                UserId = _userA,
                StationId = _stationId,
                LockerId = _lockerId,
                Size = LockerSize.M,
                Status = BookingStatus.STORED,
                IsOverdue = true,
                OverdueSince = DateTime.UtcNow.AddHours(-75),
                StartAt = DateTime.UtcNow.AddHours(-80),
                EndAt = DateTime.UtcNow.AddHours(-76)
            });
            await db.SaveChangesAsync();

            var auditMock = new Mock<IAuditLogService>();
            var service = new AdminAbandonedPropertyService(
                db,
                auditMock.Object,
                NullLogger<AdminAbandonedPropertyService>.Instance,
                notifications: null,
                alertService: _alert.Object);

            var createRes = await service.CreateRecordAsync(new Application.DTOs.Admin.CreateAbandonedPropertyRequest
            {
                BookingId = bookingId,
                LockerId = _lockerId,
                StationId = _stationId,
                OverdueHours = 75,
                ItemDescription = "Blue backpack",
                PhotoUrls = new List<string> { "https://example.com/photo.jpg" }
            }, staffId);

            Assert.True(createRes.Success);
            Assert.NotNull(createRes.Data);

            var approveRes = await service.ApproveRecordAsync(createRes.Data!.Id, new Application.DTOs.Admin.ApproveAbandonedPropertyRequest
            {
                Action = "WAREHOUSE_STORAGE",
                ApprovalNotes = "Stored safely"
            }, adminId);

            Assert.True(approveRes.Success);
        }

        _alert.Verify(a => a.NotifyUserAsync(
            _userA, UserAlertCategory.OverduePenalty, "ABANDON_NOTICE",
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            bookingId, $"/booking-detail?bookingId={bookingId}", It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    public void Dispose() => _services.Dispose();
}
