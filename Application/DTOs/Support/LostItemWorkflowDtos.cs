namespace Application.DTOs.Support;

/// <summary>
/// Các bước xử lý chi tiết của một yêu cầu tìm đồ thất lạc.
/// Bảng LostItemReports vẫn chỉ giữ 4 trạng thái gốc (OPEN/FOUND/NOT_FOUND/RETURNED);
/// bước chi tiết được lưu dạng JSON trong AuditLogs (Action = LOST_ITEM_CASE_META).
/// </summary>
public static class LostItemStages
{
    /// <summary>Khách vừa gửi yêu cầu, chưa có nhân viên nhận xử lý.</summary>
    public const string Submitted = "SUBMITTED";
    /// <summary>Nhân viên đã nhận việc và đang tìm.</summary>
    public const string Searching = "SEARCHING";
    /// <summary>Đã tìm thấy (có ảnh + nơi cất), chờ khách xác nhận đúng đồ.</summary>
    public const string AwaitingCustomer = "FOUND_AWAITING_CUSTOMER";
    /// <summary>Khách chọn nhận qua tủ, chờ nhân viên cất đồ vào tủ trả đồ.</summary>
    public const string AwaitingLockerStow = "AWAITING_LOCKER_STOW";
    /// <summary>Đồ đã nằm trong tủ trả đồ, khách dùng mã PIN một lần để lấy.</summary>
    public const string AwaitingPickupLocker = "AWAITING_PICKUP_LOCKER";
    /// <summary>Khách chọn nhận tại quầy, chờ khách đọc mã bàn giao 6 số.</summary>
    public const string AwaitingPickupCounter = "AWAITING_PICKUP_COUNTER";
    /// <summary>Đã bàn giao đồ cho khách.</summary>
    public const string Returned = "RETURNED";
    /// <summary>Không tìm thấy đồ.</summary>
    public const string NotFound = "NOT_FOUND";
    /// <summary>Quá hạn nhận qua tủ: đã chuyển sang quy trình tài sản bỏ quên (biên bản 4 mắt).</summary>
    public const string MovedToAbandoned = "MOVED_TO_ABANDONED";
    /// <summary>Tài sản bỏ quên đã được thanh lý theo biên bản.</summary>
    public const string Disposed = "DISPOSED";
    /// <summary>Quá hạn nhận tại quầy: chờ nhân viên xử lý theo quy định tài sản bỏ quên.</summary>
    public const string CounterExpired = "COUNTER_EXPIRED";

    public const string MethodLocker = "LOCKER";
    public const string MethodCounter = "COUNTER";
}

public record LostItemFoundRequest(string Photo, string StorageLocation, string? Note);

public record LostItemStowRequest(Guid LockerId);

public record LostItemHandoverRequest(string Code);

public record LostItemDecisionRequest(bool Accept, string? Method, string? Note);

public class LostItemReturnLockerDto
{
    public Guid Id { get; set; }
    public string LockerCode { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public bool IsInspectionLocker { get; set; }
}

/// <summary>Thông tin bước xử lý của một yêu cầu tìm đồ (dùng chung cho khách và nhân viên).</summary>
public class LostItemCaseDto
{
    public Guid ReportId { get; set; }
    public Guid BookingId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Stage { get; set; } = LostItemStages.Submitted;
    public string? AssignedStaffName { get; set; }
    public DateTime? AssignedAt { get; set; }
    public string? FoundPhoto { get; set; }
    public string? StorageLocation { get; set; }
    public string? FoundNote { get; set; }
    public DateTime? FoundAt { get; set; }
    public string? CustomerDecision { get; set; }
    public string? CustomerNote { get; set; }
    public DateTime? DecidedAt { get; set; }
    public int RejectCount { get; set; }
    public string? ReturnMethod { get; set; }
    public Guid? ReturnBookingId { get; set; }
    public string? ReturnBookingCode { get; set; }
    public string? ReturnLockerCode { get; set; }
    public string? StationName { get; set; }
    public string? StationAddress { get; set; }
    public DateTime? PickupDeadline { get; set; }
    public DateTime? ReturnedAt { get; set; }
    public string? AbandonedRecordCode { get; set; }
    /// <summary>Chỉ trả cho chủ yêu cầu: mã PIN 8 số mở tủ trả đồ.</summary>
    public string? PickupPin { get; set; }
    /// <summary>Chỉ trả cho chủ yêu cầu: mã bàn giao 6 số đọc cho nhân viên quầy.</summary>
    public string? HandoverCode { get; set; }
    public bool HandoverCodeIssued { get; set; }
}
