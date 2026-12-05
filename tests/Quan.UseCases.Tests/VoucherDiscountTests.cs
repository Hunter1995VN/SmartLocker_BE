using Application.DTOs.Promotion;
using Application.Interfaces;
using Domain.Entities;
using Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Quan.UseCases.Tests;

public class VoucherDiscountTests
{
    [Fact]
    public async Task ValidateVoucherForUserAsync_CalculatesPercentageDiscountWithMaxCap()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var now = DateTime.UtcNow;
        db.Vouchers.Add(new Voucher
        {
            Id = Guid.NewGuid(),
            Code = "SALE20CAP",
            Title = "20% Off Max 15k",
            DiscountType = "PERCENTAGE",
            DiscountValue = 20m,
            MaxDiscountAmount = 15000m,
            MinOrderAmount = 30000m,
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(7),
            UsageLimit = 100,
            UsedCount = 0,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var auditLog = new Mock<IAuditLogService>();
        var service = new PromotionVoucherService(db, auditLog.Object, NullLogger<PromotionVoucherService>.Instance);

        var result = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "sale20cap",
            StationId = station.Id,
            Size = "M",
            OrderAmount = 100000m
        });

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.True(result.Data!.IsValid);
        Assert.Equal(15000m, result.Data.DiscountAmount);
        Assert.Equal(85000m, result.Data.FinalPayableAmount);
    }

    [Fact]
    public async Task ValidateVoucherForUserAsync_CapsFixedDiscountAtPayOsMinimumPayable()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var now = DateTime.UtcNow;
        db.Vouchers.Add(new Voucher
        {
            Id = Guid.NewGuid(),
            Code = "FIX4K",
            Title = "4,000 VND Off",
            DiscountType = "FIXED",
            DiscountValue = 4000m,
            MinOrderAmount = 0m,
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(5),
            UsageLimit = 50,
            UsedCount = 0,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var auditLog = new Mock<IAuditLogService>();
        var service = new PromotionVoucherService(db, auditLog.Object, NullLogger<PromotionVoucherService>.Instance);

        // Order 5,000 VND with MaxDiscountPercentPerOrder = 70% (3,500) and PayOS min payable = 2,000 -> cap is 3,000
        var result = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "FIX4K",
            StationId = station.Id,
            Size = "S",
            OrderAmount = 5000m
        });

        Assert.True(result.Success);
        Assert.Equal(3000m, result.Data!.DiscountAmount);
        Assert.Equal(2000m, result.Data.FinalPayableAmount);
    }

    [Fact]
    public async Task ValidateVoucherForUserAsync_RejectsExpiredInactiveMinOrderAndUnknownVoucher()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var now = DateTime.UtcNow;
        db.Vouchers.AddRange(
            new Voucher
            {
                Id = Guid.NewGuid(),
                Code = "INACTIVE10",
                Title = "Paused Voucher",
                DiscountType = "PERCENTAGE",
                DiscountValue = 10m,
                StartDate = now.AddDays(-2),
                EndDate = now.AddDays(2),
                UsageLimit = 10,
                IsActive = false,
                CreatedAt = now,
                UpdatedAt = now
            },
            new Voucher
            {
                Id = Guid.NewGuid(),
                Code = "EXPIRED10",
                Title = "Expired Voucher",
                DiscountType = "PERCENTAGE",
                DiscountValue = 10m,
                StartDate = now.AddDays(-10),
                EndDate = now.AddDays(-1),
                UsageLimit = 10,
                IsActive = true,
                CreatedAt = now.AddDays(-10),
                UpdatedAt = now
            },
            new Voucher
            {
                Id = Guid.NewGuid(),
                Code = "MIN100K",
                Title = "High Min Order",
                DiscountType = "FIXED",
                DiscountValue = 10000m,
                MinOrderAmount = 100000m,
                StartDate = now.AddDays(-1),
                EndDate = now.AddDays(5),
                UsageLimit = 10,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now
            }
        );
        await db.SaveChangesAsync();

        var service = new PromotionVoucherService(
            db,
            new Mock<IAuditLogService>().Object,
            NullLogger<PromotionVoucherService>.Instance);

        var unknown = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "DOESNOTEXIST",
            StationId = station.Id,
            Size = "S",
            OrderAmount = 50000m
        });
        var inactive = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "INACTIVE10",
            StationId = station.Id,
            Size = "S",
            OrderAmount = 50000m
        });
        var expired = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "EXPIRED10",
            StationId = station.Id,
            Size = "S",
            OrderAmount = 50000m
        });
        var belowMin = await service.ValidateVoucherForUserAsync(user.Id, new ValidateVoucherRequest
        {
            Code = "MIN100K",
            StationId = station.Id,
            Size = "S",
            OrderAmount = 50000m
        });

        Assert.False(unknown.Success);
        Assert.False(inactive.Success);
        Assert.False(expired.Success);
        Assert.False(belowMin.Success);
    }

    [Fact]
    public async Task RedeemVoucherForBookingAsync_IncrementsUsedCountAndWritesAuditLog()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var now = DateTime.UtcNow;
        var voucher = new Voucher
        {
            Id = Guid.NewGuid(),
            Code = "REDEEM10",
            Title = "10% Discount",
            DiscountType = "PERCENTAGE",
            DiscountValue = 10m,
            MinOrderAmount = 10000m,
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(7),
            UsageLimit = 5,
            UsedCount = 0,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Vouchers.Add(voucher);
        await db.SaveChangesAsync();

        var service = new PromotionVoucherService(
            db,
            new Mock<IAuditLogService>().Object,
            NullLogger<PromotionVoucherService>.Instance);

        var result = await service.RedeemVoucherForBookingAsync(
            user.Id,
            Guid.NewGuid(),
            "BK-VOUCH-01",
            station.Id,
            "S",
            50000m,
            "REDEEM10");

        Assert.True(result.Success);
        Assert.Equal(5000m, result.Data!.DiscountAmount);
        Assert.Equal(45000m, result.Data.FinalPayableAmount);

        var updatedVoucher = db.Vouchers.Single(v => v.Id == voucher.Id);
        Assert.Equal(1, updatedVoucher.UsedCount);
        Assert.Contains(db.AuditLogs, a => a.Action == "VOUCHER_REDEEMED" && a.TargetId == voucher.Id.ToString());
    }
}
