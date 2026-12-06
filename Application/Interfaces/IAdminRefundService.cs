namespace Application.Interfaces;

using Application.DTOs.Admin;
using Application.DTOs.Common;
using Application.DTOs.Refund;

public interface IAdminRefundService
{
    Task<ApiResponse<PagedResult<AdminRefundDto>>> GetRefundRequestsAsync(string? status, int page = 1, int pageSize = 20);
    Task<ApiResponse<AdminRefundDto>> ApproveRefundAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request);
    Task<ApiResponse<AdminRefundDto>> RejectRefundAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request);
    /// <summary>Yêu cầu khách bổ sung/sửa tài khoản nhận tiền.</summary>
    Task<ApiResponse<AdminRefundDto>> RequestInfoAsync(Guid paymentId, Guid adminId, ProcessRefundRequest? request);
    /// <summary>Thông tin đầy đủ để chuyển khoản (chỉ ADMIN).</summary>
    Task<ApiResponse<AdminRefundTransferInfoDto>> GetTransferInfoAsync(Guid paymentId);
    /// <summary>Admin xác nhận đã chuyển khoản kèm mã giao dịch ngân hàng: phiếu chuyển sang PAID.</summary>
    Task<ApiResponse<AdminRefundDto>> ConfirmTransferAsync(Guid paymentId, Guid adminId, ConfirmRefundTransferRequest request);
}

