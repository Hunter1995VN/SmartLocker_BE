namespace Application.Interfaces;

/// <summary>
/// Phát hiện ô tủ bị để mở cửa quá lâu (mặc định 3 phút) và báo cho nhân viên.
/// Nếu đó là lần mở để lấy đồ, hệ thống tự hoàn tất đơn cho khách và khóa ô đến khi cửa được đóng.
/// </summary>
public interface IDoorLeftOpenService
{
    /// <summary>Quét một lượt; trả về số ô tủ vừa được báo cáo.</summary>
    Task<int> ScanAsync(DateTime nowUtc, TimeSpan threshold, CancellationToken ct = default);
}
