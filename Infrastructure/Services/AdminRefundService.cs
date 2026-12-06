namespace Infrastructure.Services;

using Application.DTOs.Admin;
using Application.DTOs.Common;
using Application.DTOs.Refund;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Xử lý phiếu hoàn tiền khi khách hủy đơn.
/// Luồng: AWAITING_INFO → AWAITING_APPROVAL → (duyệt) AWAITING_TRANSFER → (admin chuyển khoản, nhập mã GD) TRANSFERRED.
/// Phiếu (Payment REFUND) chỉ chuyển sang PAID khi admin xác nhận đã chuyển khoản; duyệt không có nghĩa là đã hoàn tiền.
/// </summary>
public class AdminRefundService : IAdminRefundService
{
    private readonly ISmartLockerDbContext _context;
    private readonly ILogger<AdminRefundService> _logger;
    private readonly IUserAlertService? _userAlertService;
    private readonly ILockerNotificationService? _notifications;

    public AdminRefundService(
        ISmartLockerDbContext context,
        ILogger<AdminRefundService> logger,
        IUserAlertService? userAlertService = null,
        ILockerNotificationService? notifications = null)
    {
        _context = context;
        _logger = logger;
        _userAlertService = userAlertService;
        _notifications = notifications;
    }

    public async Task<ApiResponse<PagedResult<AdminRefundDto>>> GetRefundRequestsAsync(string? status, int page = 1, int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = RefundQuery();

        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<PaymentStatus>(status, true, out var filterStatus))
            query = query.Where(p => p.Status == filterStatus);

        var total = await query.CountAsync();
        var payments = await query
            .OrderByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        var records = await RefundCaseStore.LoadManyAsync(_context, payments.Select(p => p.Id));

        return ApiResponse<PagedResult<AdminRefundDto>>.SuccessResponse(new PagedResult<AdminRefundDto>
        {
            Items = payments.Select(p => ToDto(p, records.GetValueOrDefault(p.Id))).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    /// <summary>Duyệt phiếu: chốt số tiền, chuyển sang chờ chuyển khoản. Chưa báo khách là đã hoàn tiền.</summary>
    public async Task<ApiResponse<AdminRefundDto>> ApproveRefundAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request)
    {
        var (payment, record, error) = await LoadPendingAsync(paymentId);
        if (payment == null || record == null) return ApiResponse<AdminRefundDto>.ErrorResponse(error!);

        if (record.Stage == RefundStages.AwaitingInfo || !record.HasDestination)
            return ApiResponse<AdminRefundDto>.ErrorResponse("Khách chưa cung cấp tài khoản nhận tiền. Hãy dùng \"Yêu cầu bổ sung\" để khách khai báo trước khi duyệt.");
        if (record.Stage != RefundStages.AwaitingApproval)
            return ApiResponse<AdminRefundDto>.ErrorResponse("Phiếu hoàn tiền đã được duyệt, đang chờ xác nhận chuyển khoản.");

        record.Stage = RefundStages.AwaitingTransfer;
        record.ApprovedBy = adminId;
        record.ApprovedAt = DateTime.UtcNow;
        record.AdminNote = Clean(request?.Note);
        RefundCaseStore.Append(_context, record, adminId, "ADMIN");
        RefundCaseStore.AppendVisibleAudit(_context, adminId, "ADMIN", "REFUND_APPROVED", record, payment.Amount, payment.Booking.BookingCode);
        payment.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        _logger.LogInformation("Admin {AdminId} duyệt hoàn tiền {PaymentId} ({Amount} VND), chờ chuyển khoản", adminId, payment.Id, payment.Amount);

        await NotifyAsync(payment, "GENERIC",
            $"Hoàn tiền đơn {payment.Booking.BookingCode} đã được duyệt – đang chuyển khoản",
            $"Yêu cầu hoàn {payment.Amount:N0} VNĐ (mã {RefCode(payment)}) cho đơn {payment.Booking.BookingCode} đã được duyệt. SmartLocker sẽ chuyển khoản về {record.BankName} {RefundCaseStore.Mask(record.AccountNumber)} và gửi mã giao dịch cho bạn ngay khi chuyển xong.",
            $"Refund approved – #{payment.Booking.BookingCode}",
            $"Your refund of {AmountEn(payment)} VND (Ref: {RefCode(payment)}) for booking #{payment.Booking.BookingCode} has been approved. SmartLocker will transfer it to {record.BankName} {RefundCaseStore.Mask(record.AccountNumber)} and send you the bank transaction reference once completed.");

        return ApiResponse<AdminRefundDto>.SuccessResponse(ToDto(payment, record), "Đã duyệt. Vui lòng chuyển khoản rồi xác nhận kèm mã giao dịch.");
    }

    /// <summary>Admin đã chuyển khoản: nhập mã giao dịch ngân hàng, phiếu chuyển sang PAID và báo khách.</summary>
    public async Task<ApiResponse<AdminRefundDto>> ConfirmTransferAsync(Guid paymentId, Guid adminId, ConfirmRefundTransferRequest request)
    {
        var (payment, record, error) = await LoadPendingAsync(paymentId);
        if (payment == null || record == null) return ApiResponse<AdminRefundDto>.ErrorResponse(error!);
        if (record.Stage != RefundStages.AwaitingTransfer)
            return ApiResponse<AdminRefundDto>.ErrorResponse("Chỉ xác nhận chuyển khoản cho phiếu đã được duyệt.");

        var (ok, refError, reference) = RefundCaseStore.ValidateTransferReference(request?.TransferReference);
        if (!ok) return ApiResponse<AdminRefundDto>.ErrorResponse(refError!);

        var now = DateTime.UtcNow;
        payment.Status = PaymentStatus.PAID;
        payment.PaidAt = now;
        payment.Gateway = "BANK_TRANSFER";
        payment.GatewayTxnId = reference;
        payment.UpdatedAt = now;

        var basePayment = await _context.Payments
            .FirstOrDefaultAsync(p => p.BookingId == payment.BookingId && p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID);
        if (basePayment != null)
        {
            basePayment.RefundAmount = payment.Amount;
            basePayment.RefundedAt = now;
            basePayment.UpdatedAt = now;
        }

        record.Stage = RefundStages.Transferred;
        record.TransferReference = reference;
        record.TransferredBy = adminId;
        record.TransferredAt = now;
        record.AdminNote = Clean(request?.Note) ?? record.AdminNote;
        RefundCaseStore.Append(_context, record, adminId, "ADMIN");
        RefundCaseStore.AppendVisibleAudit(_context, adminId, "ADMIN", "REFUND_TRANSFER_CONFIRMED", record, payment.Amount,
            payment.Booking.BookingCode, $"Mã GD: {reference}");
        await _context.SaveChangesAsync();
        _logger.LogInformation("Admin {AdminId} xác nhận đã chuyển khoản hoàn tiền {PaymentId}, mã GD {Reference}", adminId, payment.Id, reference);

        var transferredVn = now.AddHours(7).ToString("HH:mm dd/MM/yyyy");
        await NotifyAsync(payment, "REFUND_APPROVED",
            $"Đã hoàn tiền đơn {payment.Booking.BookingCode}",
            $"SmartLocker đã chuyển khoản {payment.Amount:N0} VNĐ (mã {RefCode(payment)}) về {record.BankName} {RefundCaseStore.Mask(record.AccountNumber)} lúc {transferredVn}. Mã giao dịch: {reference}. Nội dung: {RefundCaseStore.TransferContent(payment.Booking.BookingCode)}.",
            $"Refund transferred – #{payment.Booking.BookingCode}",
            $"SmartLocker transferred {AmountEn(payment)} VND (Ref: {RefCode(payment)}) to {record.BankName} {RefundCaseStore.Mask(record.AccountNumber)} at {transferredVn} (GMT+7). Bank transaction reference: {reference}. Transfer note: {RefundCaseStore.TransferContent(payment.Booking.BookingCode)}.");

        return ApiResponse<AdminRefundDto>.SuccessResponse(ToDto(payment, record), "Đã xác nhận chuyển khoản và thông báo cho khách.");
    }

    /// <summary>Yêu cầu khách bổ sung hoặc sửa tài khoản nhận tiền (khi chưa có hoặc sai thông tin).</summary>
    public async Task<ApiResponse<AdminRefundDto>> RequestInfoAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request)
    {
        var (payment, record, error) = await LoadPendingAsync(paymentId);
        if (payment == null || record == null) return ApiResponse<AdminRefundDto>.ErrorResponse(error!);
        if (record.Stage != RefundStages.AwaitingInfo && record.Stage != RefundStages.AwaitingApproval)
            return ApiResponse<AdminRefundDto>.ErrorResponse("Phiếu đã được duyệt, không thể yêu cầu khách đổi tài khoản.");

        var note = Clean(request?.Note) ?? "Vui lòng khai báo tài khoản ngân hàng nhận tiền hoàn.";
        record.Stage = RefundStages.AwaitingInfo;
        record.AdminNote = note;
        RefundCaseStore.Append(_context, record, adminId, "ADMIN");
        RefundCaseStore.AppendVisibleAudit(_context, adminId, "ADMIN", "REFUND_INFO_REQUESTED", record, payment.Amount, payment.Booking.BookingCode);
        await _context.SaveChangesAsync();

        await NotifyAsync(payment, "GENERIC",
            $"Cần bổ sung tài khoản nhận hoàn tiền – {payment.Booking.BookingCode}",
            $"Để nhận {payment.Amount:N0} VNĐ hoàn tiền (mã {RefCode(payment)}) cho đơn {payment.Booking.BookingCode}, vui lòng mở chi tiết đơn và khai báo tài khoản ngân hàng. Ghi chú: {note}",
            $"Refund account needed – #{payment.Booking.BookingCode}",
            $"To receive your {AmountEn(payment)} VND refund (Ref: {RefCode(payment)}) for booking #{payment.Booking.BookingCode}, please open the booking details and enter your bank account. Note: {note}");

        return ApiResponse<AdminRefundDto>.SuccessResponse(ToDto(payment, record), "Đã gửi yêu cầu bổ sung tài khoản cho khách.");
    }

    public async Task<ApiResponse<AdminRefundDto>> RejectRefundAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request)
    {
        var (payment, record, error) = await LoadPendingAsync(paymentId);
        if (payment == null || record == null) return ApiResponse<AdminRefundDto>.ErrorResponse(error!);
        if (record.Stage == RefundStages.AwaitingTransfer)
            return ApiResponse<AdminRefundDto>.ErrorResponse("Phiếu đã được duyệt và đang chờ chuyển khoản, không thể từ chối.");

        payment.Status = PaymentStatus.FAILED;
        payment.UpdatedAt = DateTime.UtcNow;
        var noteVi = Clean(request?.Note) ?? "Không đáp ứng điều kiện hoàn tiền.";
        var noteEn = Clean(request?.Note) ?? "Did not meet refund policy requirements.";
        record.Stage = RefundStages.Rejected;
        record.AdminNote = noteVi;
        RefundCaseStore.Append(_context, record, adminId, "ADMIN");
        RefundCaseStore.AppendVisibleAudit(_context, adminId, "ADMIN", "REFUND_REJECTED", record, payment.Amount, payment.Booking.BookingCode, noteVi);
        await _context.SaveChangesAsync();
        _logger.LogInformation("Admin {AdminId} từ chối hoàn tiền {PaymentId}. Lý do: {Note}", adminId, payment.Id, noteVi);

        await NotifyAsync(payment, "REFUND_REJECTED",
            $"Cập nhật yêu cầu hoàn tiền – #{payment.Booking.BookingCode}",
            $"Yêu cầu hoàn tiền {payment.Amount:N0} VNĐ (mã {RefCode(payment)}) cho đơn #{payment.Booking.BookingCode} chưa được phê duyệt. Lý do: {noteVi}",
            $"Refund Request Update – Booking #{payment.Booking.BookingCode}",
            $"Your refund request of {AmountEn(payment)} VND (Ref: {RefCode(payment)}) for booking #{payment.Booking.BookingCode} was declined. Operator note: {noteEn}");

        return ApiResponse<AdminRefundDto>.SuccessResponse(ToDto(payment, record), "Đã từ chối hoàn tiền.");
    }

    public async Task<ApiResponse<AdminRefundTransferInfoDto>> GetTransferInfoAsync(Guid paymentId)
    {
        var payment = await RefundQuery().FirstOrDefaultAsync(p => p.Id == paymentId);
        if (payment == null) return ApiResponse<AdminRefundTransferInfoDto>.ErrorResponse("Không tìm thấy phiếu yêu cầu hoàn tiền.");
        var record = await RefundCaseStore.LoadAsync(_context, paymentId);
        if (record == null || !record.HasDestination)
            return ApiResponse<AdminRefundTransferInfoDto>.ErrorResponse("Khách chưa cung cấp tài khoản nhận tiền.");

        return ApiResponse<AdminRefundTransferInfoDto>.SuccessResponse(new AdminRefundTransferInfoDto
        {
            PaymentId = payment.Id,
            BookingCode = payment.Booking.BookingCode,
            Amount = payment.Amount,
            Stage = record.Stage,
            BankBin = record.BankBin!,
            BankName = record.BankName ?? string.Empty,
            AccountNumber = record.AccountNumber!,
            AccountHolder = record.AccountHolder!,
            TransferContent = RefundCaseStore.TransferContent(payment.Booking.BookingCode)
        });
    }

    // ===== Helpers =====

    private IQueryable<Payment> RefundQuery() => _context.Payments
        .Include(p => p.Booking).ThenInclude(b => b.User)
        .Include(p => p.Booking).ThenInclude(b => b.Station)
        .Include(p => p.Booking).ThenInclude(b => b.Locker)
        .Where(p => p.Kind == PaymentKind.REFUND);

    private async Task<(Payment? Payment, RefundCaseRecord? Record, string? Error)> LoadPendingAsync(Guid paymentId)
    {
        var payment = await RefundQuery().FirstOrDefaultAsync(p => p.Id == paymentId);
        if (payment == null) return (null, null, "Không tìm thấy phiếu yêu cầu hoàn tiền.");
        if (payment.Status != PaymentStatus.PENDING)
            return (null, null, $"Phiếu hoàn tiền đang ở trạng thái {payment.Status}, không thể xử lý tiếp.");
        var record = await RefundCaseStore.LoadAsync(_context, paymentId) ?? new RefundCaseRecord
        {
            PaymentId = payment.Id,
            BookingId = payment.BookingId,
            UserId = payment.Booking.UserId,
            Stage = RefundStages.AwaitingInfo
        };
        return (payment, record, null);
    }

    private async Task NotifyAsync(Payment payment, string type, string titleVi, string bodyVi, string titleEn, string bodyEn)
    {
        if (_userAlertService != null)
        {
            await _userAlertService.NotifyUserAsync(payment.Booking.UserId, UserAlertCategory.RefundUpdate, type,
                titleVi, bodyVi, titleEn, bodyEn,
                bookingId: payment.BookingId,
                deepLink: $"/booking-detail?bookingId={payment.BookingId}");
        }
        if (_notifications != null)
        {
            try { await _notifications.NotifyOpsNotificationsChangedAsync(); } catch { /* best-effort */ }
        }
    }

    private static string RefCode(Payment payment) =>
        string.IsNullOrWhiteSpace(payment.OrderCode) ? payment.Id.ToString("N")[..8].ToUpperInvariant() : payment.OrderCode;

    private static string AmountEn(Payment payment) =>
        payment.Amount.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private static string? Clean(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var value = note.Trim();
        return value.Length > 500 ? value[..500] : value;
    }

    private static AdminRefundDto ToDto(Payment p, RefundCaseRecord? record) => new()
    {
        PaymentId = p.Id,
        BookingId = p.BookingId,
        BookingCode = p.Booking.BookingCode,
        UserId = p.Booking.UserId,
        UserFullName = p.Booking.User?.FullName ?? string.Empty,
        UserEmail = p.Booking.User?.Email ?? string.Empty,
        UserPhoneNumber = p.Booking.User?.Phone ?? string.Empty,
        StationName = p.Booking.Station?.Name ?? string.Empty,
        LockerCode = p.Booking.Locker != null ? p.Booking.Locker.LockerCode : $"Size {p.Booking.Size}",
        OriginalAmount = p.Booking.BaseAmount,
        RefundAmount = p.Amount,
        Status = p.Status.ToString(),
        OrderCode = p.OrderCode,
        CancellationReason = p.Booking.CancellationReason,
        CancelPolicyRate = p.Booking.CancelPolicyRate,
        RequestedAt = p.CreatedAt,
        ProcessedAt = p.PaidAt,
        Stage = record?.Stage ?? RefundCaseStore.LegacyStage(p.Status),
        BankName = record?.BankName,
        BankBin = record?.BankBin,
        AccountNumberMasked = string.IsNullOrWhiteSpace(record?.AccountNumber) ? null : RefundCaseStore.Mask(record.AccountNumber),
        AccountHolder = record?.AccountHolder,
        TransferReference = record?.TransferReference,
        TransferredAt = record?.TransferredAt,
        AdminNote = record?.AdminNote
    };
}
