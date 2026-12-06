namespace Application.DTOs.Kiosk;

/// <summary>Mở tạm ô tủ giữa chừng: khách lấy / bỏ thêm đồ, đóng cửa và đơn vẫn tiếp tục.</summary>
public class KioskTempOpenRequest
{
    public Guid StationId { get; set; }
    public string CredentialType { get; set; } = "ACCESS_CODE"; // "QR" hoặc "ACCESS_CODE"
    public string Payload { get; set; } = string.Empty;
}

public class KioskTempOpenResponse
{
    public string SessionToken { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public Guid LockerId { get; set; }
    public string LockerCode { get; set; } = string.Empty;
    public string LockerSize { get; set; } = string.Empty;
    public string DoorState { get; set; } = "UNKNOWN";
    public DateTime OpenedAt { get; set; }
    public DateTime EndAt { get; set; }
    public int UsedCount { get; set; }
    public int MaxCount { get; set; }
    public string Message { get; set; } = string.Empty;
}

public class KioskTempOpenStatusRequest
{
    public Guid StationId { get; set; }
    public Guid BookingId { get; set; }
    public string SessionToken { get; set; } = string.Empty;
}

public class KioskTempOpenStatusResponse
{
    public string DoorState { get; set; } = "UNKNOWN";
    public DateTime? LastDoorEventAt { get; set; }
    /// <summary>Cửa đã đóng lại sau lần mở tạm (đơn vẫn đang gửi đồ).</summary>
    public bool ClosedAgain { get; set; }
    public string BookingStatus { get; set; } = string.Empty;
    public DateTime EndAt { get; set; }
}

/// <summary>Tóm tắt số lần mở tạm cho trang chi tiết đơn của khách.</summary>
public class BookingTempOpenSummaryDto
{
    public int UsedCount { get; set; }
    public int MaxCount { get; set; }
    public int RemainingCount { get; set; }
    /// <summary>Đơn hiện có thể mở tạm (đang gửi đồ, chưa hết giờ, chưa dùng hết lượt).</summary>
    public bool Eligible { get; set; }
    public List<DateTime> OpenedAt { get; set; } = new();
}
