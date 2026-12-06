using Application.DTOs.Admin;
using Application.Interfaces;
using Domain.Enums;
using Infrastructure.Mqtt;
using Infrastructure.Services;
using Moq;
using Xunit;

namespace Quan.UseCases.Tests;

public class PricingPolicyTests
{
    [Fact]
    public async Task UpdatePricingPolicyAsync_ExpiresPreviousPolicyActivatesNewPolicyAndLogsAudit()
    {
        using var db = TestFixture.CreateDb();
        var admin = await TestFixture.SeedUserAsync(db, role: UserRole.ADMIN);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var oldPolicyId = policies.Single(p => p.Size == LockerSize.S).Id;

        var auditLog = new Mock<IAuditLogService>();
        var service = new AdminStationLockerService(db, auditLog.Object, new PendingSelfTests());

        var result = await service.UpdatePricingPolicyAsync(station.Id, new UpdatePricingPolicyRequest
        {
            Size = LockerSize.S,
            PricePerBlock = 20000m,
            BlockHours = 2,
            OverdueFeePerHour = 35000m,
            GracePeriodMinutes = 20,
            RefundCutoffHours = 4,
            RefundRateEarly = 0.9m,
            RefundRateLate = 0.4m,
            NoShowWindowMinutes = 45,
            MinHours = 2,
            MaxHours = 48
        }, admin.Id);

        Assert.True(result.Success);
        Assert.True(result.Data);

        var oldPolicy = db.PricingPolicies.Single(p => p.Id == oldPolicyId);
        Assert.NotNull(oldPolicy.EffectiveTo);

        var activePolicy = db.PricingPolicies.Single(p =>
            p.StationId == station.Id && p.Size == LockerSize.S && p.EffectiveTo == null);
        Assert.NotEqual(oldPolicyId, activePolicy.Id);
        Assert.Equal(20000m, activePolicy.PricePerBlock);
        Assert.Equal((short)2, activePolicy.BlockHours);
        Assert.Equal(35000m, activePolicy.OverdueFeePerHour);

        auditLog.Verify(a => a.LogAsync(
            admin.Id,
            null,
            "ADMIN",
            "UPDATE_PRICING",
            "PricingPolicy",
            activePolicy.Id.ToString(),
            It.IsAny<string>(),
            It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task UpdatePricingPolicyAsync_ClampsRefundRatesAndAppliesSafeDefaults()
    {
        using var db = TestFixture.CreateDb();
        var admin = await TestFixture.SeedUserAsync(db, role: UserRole.ADMIN);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);

        var auditLog = new Mock<IAuditLogService>();
        var service = new AdminStationLockerService(db, auditLog.Object, new PendingSelfTests());

        var result = await service.UpdatePricingPolicyAsync(station.Id, new UpdatePricingPolicyRequest
        {
            Size = LockerSize.M,
            PricePerBlock = 30000m,
            BlockHours = 0,
            OverdueFeePerHour = 40000m,
            GracePeriodMinutes = -5,
            RefundCutoffHours = 0,
            RefundRateEarly = 1.5m,
            RefundRateLate = -0.2m,
            NoShowWindowMinutes = 0,
            MinHours = 0,
            MaxHours = -1
        }, admin.Id);

        Assert.True(result.Success);
        var activePolicy = db.PricingPolicies.Single(p =>
            p.StationId == station.Id && p.Size == LockerSize.M && p.EffectiveTo == null);

        Assert.Equal(1.0m, activePolicy.RefundRateEarly);
        Assert.Equal(0.0m, activePolicy.RefundRateLate);
        Assert.Equal((short)1, activePolicy.BlockHours);
        Assert.Equal((short)15, activePolicy.GracePeriodMinutes);
        Assert.Equal((short)2, activePolicy.RefundCutoffHours);
        Assert.Equal((short)30, activePolicy.NoShowWindowMinutes);
        Assert.Equal((short)1, activePolicy.MinHours);
        Assert.Equal((short)72, activePolicy.MaxHours);
    }

    [Fact]
    public async Task UpdatePricingPolicyAsync_ReturnsError_WhenStationNotFound()
    {
        using var db = TestFixture.CreateDb();
        var admin = await TestFixture.SeedUserAsync(db, role: UserRole.ADMIN);
        var auditLog = new Mock<IAuditLogService>();
        var service = new AdminStationLockerService(db, auditLog.Object, new PendingSelfTests());

        var result = await service.UpdatePricingPolicyAsync(Guid.NewGuid(), new UpdatePricingPolicyRequest
        {
            Size = LockerSize.S,
            PricePerBlock = 18000m,
            OverdueFeePerHour = 30000m
        }, admin.Id);

        Assert.False(result.Success);
        auditLog.Verify(a => a.LogAsync(
            It.IsAny<Guid?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>()), Times.Never);
    }
}
