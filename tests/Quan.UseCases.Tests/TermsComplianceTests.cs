using Application.DTOs.Auth;
using Application.DTOs.Booking;
using Application.Services;
using Domain.Enums;
using Domain.Interfaces;
using Moq;
using Xunit;

namespace Quan.UseCases.Tests;

public class TermsComplianceTests
{
    [Fact]
    public async Task RegisterInitiateAsync_RejectsRegistration_WhenAgreeTermsIsFalse()
    {
        var otpSender = new Mock<IOtpSender>();
        var authService = new AuthService(
            new Mock<IUserRepository>().Object,
            new Mock<IOtpRepository>().Object,
            new Mock<IPasswordHasher>().Object,
            new Mock<IOtpGenerator>().Object,
            otpSender.Object,
            new Mock<IJwtTokenService>().Object,
            new Mock<IGoogleAuthService>().Object);

        var result = await authService.RegisterInitiateAsync(new RegisterRequest
        {
            FullName = "Nguyen Van Quan",
            Email = "quan.terms@test.local",
            Phone = "0901234567",
            Password = "Password123!",
            ConfirmPassword = "Password123!",
            AgreeTerms = false
        });

        Assert.False(result.IsSuccess);
        Assert.Equal("TERMS_NOT_AGREED", result.ErrorCode);
        otpSender.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateBookingAsync_RejectsDurationOutsidePolicyMinAndMaxHours()
    {
        using var db = TestFixture.CreateDb();
        var user = await TestFixture.SeedUserAsync(db);
        var (station, _, _, policies) = await TestFixture.SeedStationAsync(db);
        var policyS = policies.Single(p => p.Size == LockerSize.S);
        policyS.MinHours = 2;
        policyS.MaxHours = 12;
        await db.SaveChangesAsync();

        var service = TestFixture.CreateBookingService(db);
        var start = DateTime.UtcNow.AddHours(1);

        var belowMinResult = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = start,
            EndAt = start.AddHours(1)
        });
        var aboveMaxResult = await service.CreateBookingAsync(user.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = start,
            EndAt = start.AddHours(15)
        });

        Assert.False(belowMinResult.Success);
        Assert.False(aboveMaxResult.Success);
    }

    [Fact]
    public async Task CreateBookingAsync_RejectsSuspendedUser()
    {
        using var db = TestFixture.CreateDb();
        var suspendedUser = await TestFixture.SeedUserAsync(db, status: UserStatus.SUSPENDED);
        var (station, _, _, _) = await TestFixture.SeedStationAsync(db);
        var service = TestFixture.CreateBookingService(db);

        var result = await service.CreateBookingAsync(suspendedUser.Id, new CreateBookingRequest
        {
            StationId = station.Id,
            Size = "S",
            StartAt = DateTime.UtcNow.AddHours(1),
            EndAt = DateTime.UtcNow.AddHours(3)
        });

        Assert.False(result.Success);
    }
}
