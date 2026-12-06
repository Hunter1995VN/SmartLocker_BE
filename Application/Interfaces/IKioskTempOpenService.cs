namespace Application.Interfaces;

using Application.DTOs.Common;
using Application.DTOs.Kiosk;

/// <summary>
/// Mở tạm ô tủ tại kiosk khi đơn đang gửi đồ: chỉ mã PIN/QR của chủ đơn, trước giờ hết hạn,
/// tối đa <see cref="MaxTempOpens"/> lần mỗi đơn, không tính thêm tiền và không đổi giờ hết hạn.
/// </summary>
public interface IKioskTempOpenService
{
    public const int MaxTempOpens = 3;

    Task<ApiResponse<KioskTempOpenResponse>> OpenAsync(KioskTempOpenRequest request, CancellationToken ct = default);
    Task<ApiResponse<KioskTempOpenStatusResponse>> GetStatusAsync(KioskTempOpenStatusRequest request, CancellationToken ct = default);
    Task<BookingTempOpenSummaryDto?> GetSummaryAsync(Guid userId, Guid bookingId, CancellationToken ct = default);
}
