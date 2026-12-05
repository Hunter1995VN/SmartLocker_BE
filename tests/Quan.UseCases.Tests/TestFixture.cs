using Application.DTOs.Payment;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Quan.UseCases.Tests;

internal static class TestFixture
{
    public static SmartLockerDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<SmartLockerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    public static async Task<User> SeedUserAsync(
        SmartLockerDbContext db,
        UserStatus status = UserStatus.ACTIVE,
        decimal overdueDebt = 0m,
        UserRole role = UserRole.TRAVELER,
        string? email = null,
        string? phone = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = $"Test User {suffix}",
            Email = email ?? $"quan_{suffix}@test.local",
            Phone = phone ?? $"090{Math.Abs(suffix.GetHashCode()) % 10000000:D7}",
            PasswordHash = "hashed-pw",
            Role = role,
            Status = status,
            OverdueDebt = overdueDebt,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public static async Task<(Station Station, IoTDevice Device, List<Locker> Lockers, List<PricingPolicy> Policies)> SeedStationAsync(
        SmartLockerDbContext db,
        StationStatus status = StationStatus.ACTIVE,
        string name = "Ben Thanh Smart Station",
        string address = "12 Le Loi, Da Nang",
        decimal lat = 16.0544m,
        decimal lng = 108.2022m,
        string connectivity = "ONLINE")
    {
        var now = DateTime.UtcNow;
        var station = new Station
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Latitude = lat,
            Longitude = lng,
            Status = status,
            OpensAt = new TimeOnly(0, 0),
            ClosesAt = new TimeOnly(23, 59),
            TotalS = 1,
            TotalM = 1,
            TotalL = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        var device = new IoTDevice
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            DeviceCode = $"ESP-{Guid.NewGuid().ToString("N")[..6].ToUpper()}",
            ConnectivityStatus = connectivity,
            LastSeenAt = connectivity == "ONLINE" ? now : now.AddHours(-1),
            CreatedAt = now,
            UpdatedAt = now
        };
        var lockers = new List<Locker>
        {
            new() { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id, LockerCode = "S-01", Size = LockerSize.S, BusinessStatus = LockerBusinessStatus.AVAILABLE, HealthStatus = LockerHealthStatus.HEALTHY, CreatedAt = now, UpdatedAt = now },
            new() { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id, LockerCode = "M-01", Size = LockerSize.M, BusinessStatus = LockerBusinessStatus.AVAILABLE, HealthStatus = LockerHealthStatus.HEALTHY, CreatedAt = now, UpdatedAt = now },
            new() { Id = Guid.NewGuid(), StationId = station.Id, IoTDeviceId = device.Id, LockerCode = "L-01", Size = LockerSize.L, BusinessStatus = LockerBusinessStatus.AVAILABLE, HealthStatus = LockerHealthStatus.HEALTHY, CreatedAt = now, UpdatedAt = now }
        };
        var policies = new List<PricingPolicy>
        {
            BuildPolicy(station.Id, LockerSize.S, 15000m, now),
            BuildPolicy(station.Id, LockerSize.M, 25000m, now),
            BuildPolicy(station.Id, LockerSize.L, 35000m, now)
        };
        db.Stations.Add(station);
        db.IoTDevices.Add(device);
        db.Lockers.AddRange(lockers);
        db.PricingPolicies.AddRange(policies);
        await db.SaveChangesAsync();
        return (station, device, lockers, policies);
    }

    public static PricingPolicy BuildPolicy(Guid stationId, LockerSize size, decimal pricePerBlock, DateTime effectiveFrom) =>
        new()
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            Size = size,
            PricePerBlock = pricePerBlock,
            BlockHours = 1,
            OverdueFeePerHour = 30000m,
            GracePeriodMinutes = 15,
            MinHours = 1,
            MaxHours = 72,
            NoShowWindowMinutes = 30,
            RefundCutoffHours = 2,
            RefundRateEarly = 1.00m,
            RefundRateLate = 0.50m,
            EffectiveFrom = effectiveFrom.AddDays(-1),
            EffectiveTo = null,
            CreatedAt = effectiveFrom
        };

    public static Mock<IPaymentGatewayService> CreateMockGateway()
    {
        var mock = new Mock<IPaymentGatewayService>();
        mock.Setup(g => g.CreatePaymentLinkAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((long orderCode, int _, string _, string _, string _) => new PaymentLinkResult
            {
                CheckoutUrl = $"https://pay.payos.vn/web/{orderCode}",
                PaymentLinkId = $"pl-{orderCode}",
                QrCode = $"000201010212{orderCode}"
            });
        mock.Setup(g => g.CancelPaymentLinkAsync(It.IsAny<long>(), It.IsAny<string?>()))
            .ReturnsAsync(true);
        return mock;
    }

    public static BookingService CreateBookingService(
        SmartLockerDbContext db,
        Mock<IPaymentGatewayService>? gatewayMock = null,
        Mock<IPaymentService>? paymentServiceMock = null,
        Mock<IOfflineTicketService>? offlineTicketMock = null,
        IPromotionVoucherService? promoService = null)
    {
        var pricing = new PricingService(db);
        var gw = gatewayMock ?? CreateMockGateway();
        var paySvc = paymentServiceMock ?? new Mock<IPaymentService>();
        var offline = offlineTicketMock ?? new Mock<IOfflineTicketService>();
        return new BookingService(
            db,
            pricing,
            gw.Object,
            paySvc.Object,
            offline.Object,
            NullLogger<BookingService>.Instance,
            promoService);
    }

    public static PaymentService CreatePaymentService(
        SmartLockerDbContext db,
        Mock<IPaymentGatewayService>? gatewayMock = null,
        Mock<IOfflineTicketService>? offlineTicketMock = null,
        Mock<IAccessPinProtector>? pinProtectorMock = null)
    {
        var gw = gatewayMock ?? CreateMockGateway();
        var offline = offlineTicketMock ?? new Mock<IOfflineTicketService>();
        offline.Setup(o => o.GenerateHmacToken(It.IsAny<Booking>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string>()))
            .Returns("mock.hmac.token");
        var pin = pinProtectorMock ?? new Mock<IAccessPinProtector>();
        pin.Setup(p => p.Protect(It.IsAny<Guid>(), It.IsAny<string>())).Returns((Guid _, string s) => $"ENC:{s}");
        pin.Setup(p => p.Unprotect(It.IsAny<Guid>(), It.IsAny<string>())).Returns((Guid _, string s) => s.Replace("ENC:", ""));
        return new PaymentService(
            db,
            gw.Object,
            offline.Object,
            NullLogger<PaymentService>.Instance,
            pin.Object);
    }
}
