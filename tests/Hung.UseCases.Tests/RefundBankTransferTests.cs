namespace Hung.UseCases.Tests;

using Application.DTOs.Admin;
using Application.DTOs.Booking;
using Application.DTOs.Refund;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Persistence;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

/// <summary>
/// Hoàn tiền khi khách hủy đơn: khai báo tài khoản nhận tiền, duyệt, chuyển khoản VietQR, xác nhận mã giao dịch.
/// Duyệt KHÔNG đồng nghĩa đã hoàn tiền: phiếu chỉ sang PAID khi admin nhập mã giao dịch ngân hàng.
/// </summary>
public class RefundBankTransferTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly Mock<IPaymentGatewayService> _gateway = new();
    private readonly Mock<IUserAlertService> _alert = new();
    private readonly Mock<IOfflineTicketService> _offline = new();
    private readonly Mock<ILockerNotificationService> _signalR = new();
    private readonly Mock<IAccessPinProtector> _protector = new();
    private readonly Mock<IPricingService> _pricing = new();
    private readonly Guid _stationId = Guid.NewGuid();
    private readonly Guid _policyId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _adminId = Guid.NewGuid();

    public RefundBankTransferTests()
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
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<IBookingService, BookingService>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var policy = new PricingPolicy
        {
            Id = _policyId, StationId = _stationId, Size = LockerSize.M, BlockHours = 1, PricePerBlock = 20000,
            MinHours = 1, MaxHours = 24, RefundCutoffHours = 2, RefundRateEarly = 1.00m, RefundRateLate = 0.50m
        };
        db.Stations.Add(new Station { Id = _stationId, Name = "Trạm Đà Nẵng", Address = "Hải Châu", Status = StationStatus.ACTIVE });
        db.PricingPolicies.Add(policy);
        db.Users.Add(new User { Id = _userId, FullName = "Nguyễn Văn A", Email = "usera@gmail.com", Status = UserStatus.ACTIVE });
        db.Users.Add(new User { Id = _adminId, FullName = "Admin", Email = "admin@smartlocker.vn", Role = UserRole.ADMIN, Status = UserStatus.ACTIVE });
        db.SaveChanges();
        _pricing.Setup(p => p.GetActivePolicyAsync(_stationId, LockerSize.M)).ReturnsAsync(policy);
    }

    public void Dispose() => _services.Dispose();

    private async Task<Guid> SeedPaidAdvanceBookingAsync(string code)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        var start = DateTime.UtcNow.AddDays(1);
        var booking = new Booking
        {
            Id = Guid.NewGuid(), BookingCode = code, UserId = _userId, StationId = _stationId, PricingPolicyId = _policyId,
            Size = LockerSize.M, Status = BookingStatus.CONFIRMED, StartAt = start, EndAt = start.AddHours(3),
            BaseAmount = 60000m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        db.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(), BookingId = booking.Id, Kind = PaymentKind.BASE, Status = PaymentStatus.PAID,
            Amount = 60000m, OrderCode = "2612061234" + code[^2..], PaidAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return booking.Id;
    }

    private static RefundDestinationInput ValidAccount(bool save = false) => new()
    {
        BankBin = "970436",
        BankName = "Vietcombank",
        AccountNumber = "1234 5678 90",
        AccountHolder = "Nguyễn Văn Đức",
        SaveForNextTime = save
    };

    private (SmartLockerDbContext Db, IBookingService Bookings, AdminRefundService Admin, CustomerRefundService Customer, IServiceScope Scope) Create()
    {
        var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartLockerDbContext>();
        return (db,
            scope.ServiceProvider.GetRequiredService<IBookingService>(),
            new AdminRefundService(db, NullLogger<AdminRefundService>.Instance, _alert.Object, _signalR.Object),
            new CustomerRefundService(db, NullLogger<CustomerRefundService>.Instance, _signalR.Object),
            scope);
    }

    [Fact]
    public async Task CancelWithAccount_CreatesRefundAwaitingApprovalWithNormalizedAccount()
    {
        var bookingId = await SeedPaidAdvanceBookingAsync("BK-RF-01");
        var (db, bookings, _, customer, scope) = Create();
        using var lease = scope;

        var res = await bookings.CancelBookingAsync(_userId, bookingId,
            new CancelBookingRequest { Reason = "Việc đột xuất", RefundDestination = ValidAccount(save: true) });
        Assert.True(res.Success, res.Message);

        var status = (await customer.GetRefundStatusAsync(_userId, bookingId)).Data!;
        Assert.Equal(60000m, status.Amount);
        Assert.Equal(RefundStages.AwaitingApproval, status.Stage);
        Assert.Equal("NGUYEN VAN DUC", status.AccountHolder);
        Assert.Equal("••••7890", status.AccountNumberMasked);
        Assert.True(status.CanEditDestination);

        var saved = (await customer.GetSavedAccountAsync(_userId)).Data!;
        Assert.Equal("1234567890", saved.AccountNumber);
        Assert.Equal("970436", saved.BankBin);

        var refund = await db.Payments.SingleAsync(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND);
        Assert.Equal(PaymentStatus.PENDING, refund.Status);
    }

    [Fact]
    public async Task CancelWithInvalidAccount_IsRejectedAndBookingIsNotCancelled()
    {
        var bookingId = await SeedPaidAdvanceBookingAsync("BK-RF-02");
        var (db, bookings, _, _, scope) = Create();
        using var lease = scope;

        var bad = ValidAccount();
        bad.AccountNumber = "12AB";
        var res = await bookings.CancelBookingAsync(_userId, bookingId, new CancelBookingRequest { Reason = "x", RefundDestination = bad });

        Assert.False(res.Success);
        var booking = await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == bookingId);
        Assert.Equal(BookingStatus.CONFIRMED, booking.Status);
        Assert.False(await db.Payments.AnyAsync(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND));
    }

    [Fact]
    public async Task FullFlow_ApproveDoesNotMarkPaid_OnlyTransferReferenceDoes()
    {
        var bookingId = await SeedPaidAdvanceBookingAsync("BK-RF-03");
        var (db, bookings, admin, customer, scope) = Create();
        using var lease = scope;

        Assert.True((await bookings.CancelBookingAsync(_userId, bookingId, new CancelBookingRequest { Reason = "Đổi lịch" })).Success);
        var refund = await db.Payments.SingleAsync(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND);
        Assert.Equal(RefundStages.AwaitingInfo, (await customer.GetRefundStatusAsync(_userId, bookingId)).Data!.Stage);

        // Chưa có tài khoản thì không duyệt được
        Assert.False((await admin.ApproveRefundAsync(refund.Id, _adminId, null)).Success);

        // Khách bổ sung tài khoản
        var submitted = await customer.SubmitDestinationAsync(_userId, bookingId, ValidAccount());
        Assert.True(submitted.Success, submitted.Message);
        Assert.Equal(RefundStages.AwaitingApproval, submitted.Data!.Stage);

        // Duyệt: chờ chuyển khoản, phiếu vẫn PENDING
        var approved = await admin.ApproveRefundAsync(refund.Id, _adminId, new ProcessRefundRequest { Note = "OK" });
        Assert.True(approved.Success, approved.Message);
        Assert.Equal(RefundStages.AwaitingTransfer, approved.Data!.Stage);
        Assert.Equal("PENDING", approved.Data.Status);
        Assert.Equal("••••7890", approved.Data.AccountNumberMasked);

        // Đã duyệt thì khách không đổi tài khoản được
        Assert.False((await customer.SubmitDestinationAsync(_userId, bookingId, ValidAccount())).Success);

        // Admin xem đủ số tài khoản để tạo VietQR
        var info = (await admin.GetTransferInfoAsync(refund.Id)).Data!;
        Assert.Equal("1234567890", info.AccountNumber);
        Assert.Equal("HOAN TIEN BK-RF-03", info.TransferContent);

        // Thiếu mã giao dịch thì không xác nhận được
        Assert.False((await admin.ConfirmTransferAsync(refund.Id, _adminId, new ConfirmRefundTransferRequest { TransferReference = "" })).Success);

        var done = await admin.ConfirmTransferAsync(refund.Id, _adminId, new ConfirmRefundTransferRequest { TransferReference = "FT26340123456" });
        Assert.True(done.Success, done.Message);
        Assert.Equal("PAID", done.Data!.Status);
        Assert.Equal(RefundStages.Transferred, done.Data.Stage);

        var basePayment = await db.Payments.AsNoTracking().SingleAsync(p => p.BookingId == bookingId && p.Kind == PaymentKind.BASE);
        Assert.Equal(60000m, basePayment.RefundAmount);
        Assert.NotNull(basePayment.RefundedAt);

        var status = (await customer.GetRefundStatusAsync(_userId, bookingId)).Data!;
        Assert.Equal("FT26340123456", status.TransferReference);
        Assert.False(status.CanEditDestination);

        _alert.Verify(a => a.NotifyUserAsync(_userId, UserAlertCategory.RefundUpdate, "REFUND_APPROVED",
            It.Is<string>(t => t.Contains("BK-RF-03")), It.Is<string>(b => b.Contains("FT26340123456")),
            It.IsAny<string>(), It.Is<string>(b => b.Contains("FT26340123456") && b.Contains("60,000")),
            bookingId, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestInfo_ReturnsToAwaitingInfo_AndRejectIsBlockedAfterApproval()
    {
        var bookingId = await SeedPaidAdvanceBookingAsync("BK-RF-04");
        var (db, bookings, admin, customer, scope) = Create();
        using var lease = scope;

        Assert.True((await bookings.CancelBookingAsync(_userId, bookingId,
            new CancelBookingRequest { Reason = "x", RefundDestination = ValidAccount() })).Success);
        var refund = await db.Payments.SingleAsync(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND);

        var asked = await admin.RequestInfoAsync(refund.Id, _adminId, new ProcessRefundRequest { Note = "Tên chủ tài khoản không khớp" });
        Assert.True(asked.Success, asked.Message);
        var status = (await customer.GetRefundStatusAsync(_userId, bookingId)).Data!;
        Assert.Equal(RefundStages.AwaitingInfo, status.Stage);
        Assert.Equal("Tên chủ tài khoản không khớp", status.AdminNote);

        Assert.True((await customer.SubmitDestinationAsync(_userId, bookingId, ValidAccount())).Success);
        Assert.True((await admin.ApproveRefundAsync(refund.Id, _adminId, null)).Success);
        Assert.False((await admin.RejectRefundAsync(refund.Id, _adminId, null)).Success);
    }

    [Fact]
    public async Task CustomerCannotReadAnotherUsersRefund()
    {
        var bookingId = await SeedPaidAdvanceBookingAsync("BK-RF-05");
        var (_, bookings, _, customer, scope) = Create();
        using var lease = scope;
        Assert.True((await bookings.CancelBookingAsync(_userId, bookingId,
            new CancelBookingRequest { Reason = "x", RefundDestination = ValidAccount() })).Success);

        Assert.False((await customer.GetRefundStatusAsync(_adminId, bookingId)).Success);
        Assert.False((await customer.SubmitDestinationAsync(_adminId, bookingId, ValidAccount())).Success);
    }

    [Theory]
    [InlineData("97043", "Vietcombank", "1234567890", "NGUYEN VAN A", false)]   // BIN thiếu số
    [InlineData("970436", "Vietcombank", "12345", "NGUYEN VAN A", false)]        // STK quá ngắn
    [InlineData("970436", "Vietcombank", "12345678901234567890", "NGUYEN VAN A", false)] // STK quá dài
    [InlineData("970436", "Vietcombank", "1234567890", "A", false)]              // tên quá ngắn
    [InlineData("970436", "Vietcombank", "1234567890", "Trần Thị Bé", true)]     // có dấu -> tự chuẩn hóa
    [InlineData("970422", "MB Bank", "0901-234-567", "le hoang", true)]          // STK có gạch -> bỏ gạch
    public void ValidateRefundDestination(string bin, string bank, string account, string holder, bool expectedOk)
    {
        var (ok, error, normalized) = RefundCaseStore.Validate(new RefundDestinationInput
        {
            BankBin = bin, BankName = bank, AccountNumber = account, AccountHolder = holder
        });
        Assert.Equal(expectedOk, ok);
        if (ok)
        {
            Assert.Null(error);
            Assert.Matches("^[A-Z ]+$", normalized!.AccountHolder);
            Assert.Matches("^[0-9]+$", normalized.AccountNumber);
        }
    }
}
