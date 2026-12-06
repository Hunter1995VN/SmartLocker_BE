namespace Application.DTOs.Booking;

using Application.DTOs.Refund;

public class CancelBookingRequest
{
    public string? Reason { get; set; }

    /// <summary>
    /// Tài khoản nhận tiền hoàn (bắt buộc khi muốn được duyệt hoàn tiền; có thể bổ sung sau khi hủy).
    /// </summary>
    public RefundDestinationInput? RefundDestination { get; set; }
}
