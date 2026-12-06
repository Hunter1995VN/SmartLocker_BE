namespace Application.Interfaces;

using Application.DTOs.Common;
using Application.DTOs.Refund;

/// <summary>Phía khách: xem tình trạng hoàn tiền và khai báo/bổ sung tài khoản nhận tiền.</summary>
public interface ICustomerRefundService
{
    Task<ApiResponse<CustomerRefundStatusDto?>> GetRefundStatusAsync(Guid userId, Guid bookingId);
    Task<ApiResponse<CustomerRefundStatusDto>> SubmitDestinationAsync(Guid userId, Guid bookingId, RefundDestinationInput input);
    Task<ApiResponse<SavedRefundAccountDto?>> GetSavedAccountAsync(Guid userId);
}
