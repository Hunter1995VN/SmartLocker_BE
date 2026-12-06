namespace Application.DTOs.Refund;

/// <summary>
/// Các bước xử lý một phiếu hoàn tiền khi khách hủy đơn (chuyển khoản thủ công qua VietQR).
/// Trạng thái Payment (REFUND) giữ PENDING cho tới khi admin xác nhận đã chuyển khoản.
/// </summary>
public static class RefundStages
{
    /// <summary>Chờ khách cung cấp/bổ sung tài khoản nhận tiền.</summary>
    public const string AwaitingInfo = "AWAITING_INFO";
    /// <summary>Đã có tài khoản nhận tiền, chờ admin/staff duyệt.</summary>
    public const string AwaitingApproval = "AWAITING_APPROVAL";
    /// <summary>Đã duyệt, chờ admin chuyển khoản và nhập mã giao dịch.</summary>
    public const string AwaitingTransfer = "AWAITING_TRANSFER";
    /// <summary>Admin đã chuyển khoản và nhập mã giao dịch ngân hàng.</summary>
    public const string Transferred = "TRANSFERRED";
    /// <summary>Phiếu bị từ chối.</summary>
    public const string Rejected = "REJECTED";
}

/// <summary>Tài khoản ngân hàng khách khai báo để nhận tiền hoàn.</summary>
public class RefundDestinationInput
{
    /// <summary>Mã BIN ngân hàng theo chuẩn VietQR/NAPAS (6 chữ số).</summary>
    public string? BankBin { get; set; }
    public string? BankName { get; set; }
    public string? AccountNumber { get; set; }
    public string? AccountHolder { get; set; }
    /// <summary>Lưu tài khoản này để điền sẵn cho lần hủy sau.</summary>
    public bool SaveForNextTime { get; set; }
}

/// <summary>Tình trạng hoàn tiền hiển thị cho khách (số tài khoản đã che).</summary>
public class CustomerRefundStatusDto
{
    public Guid PaymentId { get; set; }
    public Guid BookingId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Stage { get; set; } = RefundStages.AwaitingInfo;
    public string? BankBin { get; set; }
    public string? BankName { get; set; }
    public string? AccountNumberMasked { get; set; }
    public string? AccountHolder { get; set; }
    public string? TransferReference { get; set; }
    public DateTime? TransferredAt { get; set; }
    public string? AdminNote { get; set; }
    public bool CanEditDestination { get; set; }
    public DateTime RequestedAt { get; set; }
}

/// <summary>Tài khoản nhận tiền khách đã lưu (chỉ trả cho chính chủ).</summary>
public class SavedRefundAccountDto
{
    public string BankBin { get; set; } = string.Empty;
    public string BankName { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public string AccountHolder { get; set; } = string.Empty;
}

/// <summary>Thông tin đầy đủ để admin tạo mã VietQR và chuyển khoản.</summary>
public class AdminRefundTransferInfoDto
{
    public Guid PaymentId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string BankBin { get; set; } = string.Empty;
    public string BankName { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public string AccountHolder { get; set; } = string.Empty;
    /// <summary>Nội dung chuyển khoản gợi ý (không dấu), ví dụ "HOAN TIEN BK-20261206-1234".</summary>
    public string TransferContent { get; set; } = string.Empty;
}

public class ConfirmRefundTransferRequest
{
    /// <summary>Mã giao dịch / số tham chiếu trên biên lai ngân hàng.</summary>
    public string? TransferReference { get; set; }
    public string? Note { get; set; }
}
