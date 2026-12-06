namespace Infrastructure.Services;

using Application.DTOs.Common;
using Application.DTOs.Refund;
using Application.Interfaces;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Phía khách: xem tình trạng hoàn tiền của đơn đã hủy và khai báo/bổ sung tài khoản nhận tiền.
/// Tài khoản chỉ sửa được khi phiếu chưa được duyệt (AWAITING_INFO / AWAITING_APPROVAL).
/// </summary>
public class CustomerRefundService : ICustomerRefundService
{
    private readonly ISmartLockerDbContext _db;
    private readonly ILogger<CustomerRefundService> _logger;
    private readonly ILockerNotificationService? _notifications;

    public CustomerRefundService(ISmartLockerDbContext db, ILogger<CustomerRefundService> logger,
        ILockerNotificationService? notifications = null)
    {
        _db = db;
        _logger = logger;
        _notifications = notifications;
    }

    public async Task<ApiResponse<CustomerRefundStatusDto?>> GetRefundStatusAsync(Guid userId, Guid bookingId)
    {
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId);
        if (booking == null || booking.UserId != userId)
            return ApiResponse<CustomerRefundStatusDto?>.ErrorResponse("Không tìm thấy đơn hoặc bạn không có quyền truy cập.");

        var payment = await _db.Payments.AsNoTracking()
            .Where(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (payment == null)
            return ApiResponse<CustomerRefundStatusDto?>.SuccessResponse(null, "Đơn này không có phiếu hoàn tiền.");

        var record = await RefundCaseStore.LoadAsync(_db, payment.Id);
        return ApiResponse<CustomerRefundStatusDto?>.SuccessResponse(ToDto(payment, booking.BookingCode, record));
    }

    public async Task<ApiResponse<CustomerRefundStatusDto>> SubmitDestinationAsync(Guid userId, Guid bookingId, RefundDestinationInput input)
    {
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId);
        if (booking == null || booking.UserId != userId)
            return ApiResponse<CustomerRefundStatusDto>.ErrorResponse("Không tìm thấy đơn hoặc bạn không có quyền truy cập.");

        var payment = await _db.Payments.AsNoTracking()
            .Where(p => p.BookingId == bookingId && p.Kind == PaymentKind.REFUND)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (payment == null)
            return ApiResponse<CustomerRefundStatusDto>.ErrorResponse("Đơn này không có phiếu hoàn tiền.");
        if (payment.Status != PaymentStatus.PENDING)
            return ApiResponse<CustomerRefundStatusDto>.ErrorResponse("Phiếu hoàn tiền đã được xử lý, không thể đổi tài khoản nhận tiền.");

        var record = await RefundCaseStore.LoadAsync(_db, payment.Id) ?? new RefundCaseRecord
        {
            PaymentId = payment.Id,
            BookingId = bookingId,
            UserId = userId,
            Stage = RefundStages.AwaitingInfo
        };
        if (record.Stage != RefundStages.AwaitingInfo && record.Stage != RefundStages.AwaitingApproval)
            return ApiResponse<CustomerRefundStatusDto>.ErrorResponse("Phiếu hoàn tiền đã được duyệt, không thể đổi tài khoản nhận tiền. Vui lòng liên hệ hỗ trợ nếu cần.");

        var (ok, error, account) = RefundCaseStore.Validate(input);
        if (!ok || account == null)
            return ApiResponse<CustomerRefundStatusDto>.ErrorResponse(error ?? "Tài khoản nhận tiền không hợp lệ.");

        record.BankBin = account.BankBin;
        record.BankName = account.BankName;
        record.AccountNumber = account.AccountNumber;
        record.AccountHolder = account.AccountHolder;
        record.Stage = RefundStages.AwaitingApproval;
        record.AdminNote = null;
        RefundCaseStore.Append(_db, record, userId, "TRAVELER");
        if (input.SaveForNextTime) RefundCaseStore.AppendSavedAccount(_db, userId, account);
        await _db.SaveChangesAsync();

        _logger.LogInformation("Khách {UserId} khai báo tài khoản nhận hoàn tiền cho phiếu {PaymentId}", userId, payment.Id);
        if (_notifications != null)
        {
            try { await _notifications.NotifyOpsNotificationsChangedAsync(); } catch { /* best-effort */ }
        }

        return ApiResponse<CustomerRefundStatusDto>.SuccessResponse(ToDto(payment, booking.BookingCode, record),
            "Đã lưu tài khoản nhận tiền. Yêu cầu hoàn tiền đang chờ duyệt.");
    }

    public async Task<ApiResponse<SavedRefundAccountDto?>> GetSavedAccountAsync(Guid userId)
    {
        var saved = await RefundCaseStore.LoadSavedAccountAsync(_db, userId);
        return ApiResponse<SavedRefundAccountDto?>.SuccessResponse(saved);
    }

    private static CustomerRefundStatusDto ToDto(Domain.Entities.Payment payment, string bookingCode, RefundCaseRecord? record)
    {
        var stage = record?.Stage ?? RefundCaseStore.LegacyStage(payment.Status);
        return new CustomerRefundStatusDto
        {
            PaymentId = payment.Id,
            BookingId = payment.BookingId,
            BookingCode = bookingCode,
            Amount = payment.Amount,
            Stage = stage,
            BankBin = record?.BankBin,
            BankName = record?.BankName,
            AccountNumberMasked = RefundCaseStore.Mask(record?.AccountNumber),
            AccountHolder = record?.AccountHolder,
            TransferReference = record?.TransferReference,
            TransferredAt = record?.TransferredAt,
            AdminNote = record?.AdminNote,
            CanEditDestination = payment.Status == PaymentStatus.PENDING
                && (stage == RefundStages.AwaitingInfo || stage == RefundStages.AwaitingApproval),
            RequestedAt = payment.CreatedAt
        };
    }
}
