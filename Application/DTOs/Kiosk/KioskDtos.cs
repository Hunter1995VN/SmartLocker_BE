namespace Application.DTOs.Kiosk;

public class KioskAuthRequest
{
    public string DeviceCode { get; set; } = string.Empty;
    public string? SecretKey { get; set; }
}

public class KioskAuthResponse
{
    public bool Success { get; set; }
    public string StationId { get; set; } = string.Empty;
    public string StationName { get; set; } = string.Empty;
    public string DeviceCode { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
}

public class KioskCheckInRequest
{
    public Guid StationId { get; set; }
    public string CredentialType { get; set; } = "QR"; // "QR" or "ACCESS_CODE"
    public string Payload { get; set; } = string.Empty;
    public bool ProhibitedItemsAccepted { get; set; }
}

public class KioskCheckInResponse
{
    public string? SessionToken { get; set; }
    public Guid BookingId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public Guid LockerId { get; set; }
    public string LockerCode { get; set; } = string.Empty;
    public string LockerSize { get; set; } = string.Empty;
    public string DoorState { get; set; } = "OPEN";
    public string Message { get; set; } = string.Empty;
}

public class KioskCheckOutRequest
{
    public string? SessionToken { get; set; }
    public Guid StationId { get; set; }
    public string CredentialType { get; set; } = "QR"; // "QR" or "ACCESS_CODE"
    public string Payload { get; set; } = string.Empty;
}

public class KioskCheckOutResponse
{
    public string? SessionToken { get; set; }
    public Guid BookingId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public Guid? LockerId { get; set; }
    public string? LockerCode { get; set; }
    public string? LockerSize { get; set; }
    public bool IsOverdue { get; set; }
    public int OverdueHours { get; set; }
    public decimal OverdueFeePerHour { get; set; }
    public decimal OverdueFee { get; set; }
    public string? CheckoutUrl { get; set; }
    public string? QrCode { get; set; }
    public string? AccountNumber { get; set; }
    public string? AccountName { get; set; }
    public string? Bin { get; set; }
    public long? OrderCode { get; set; }
    public DateTime? PaymentExpiresAt { get; set; }
    public string? DoorState { get; set; }
    public string Message { get; set; } = string.Empty;
}

public class KioskOverduePaymentRequest
{
    public Guid? BookingId { get; set; }
    public string? BookingCode { get; set; }
    public Guid? StationId { get; set; }
    public string CredentialType { get; set; } = "QR";
    public string Payload { get; set; } = string.Empty;
    public string? SessionToken { get; set; }
}

public class KioskOverduePaymentResponse
{
    public Guid BookingId { get; set; }
    public string BookingCode { get; set; } = string.Empty;
    public int OverdueHours { get; set; }
    public decimal OverdueFeePerHour { get; set; }
    public decimal Amount { get; set; }
    public string PaymentUrl { get; set; } = string.Empty;
    public DateTime PaymentExpiresAt { get; set; }
    public string? QrCode { get; set; }
    public string? AccountNumber { get; set; }
    public string? AccountName { get; set; }
    public string? Bin { get; set; }
    public long OrderCode { get; set; }
}

public class KioskFeePaymentRequest : KioskCheckOutRequest
{
    public Guid BookingId { get; set; }
}

public class KioskManualConfirmRequest
{
    public string? SessionToken { get; set; }
    public Guid StationId { get; set; }
    public Guid BookingId { get; set; }
    public Guid LockerId { get; set; }
    public string? PhotoBase64 { get; set; }
    public string? Notes { get; set; }
}

public class KioskLockerItemDto
{
    public Guid LockerId { get; set; }
    public string LockerCode { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public string BusinessStatus { get; set; } = string.Empty;
    public string HealthStatus { get; set; } = string.Empty;
    public string DoorState { get; set; } = "UNKNOWN";
    public string ConnectivityStatus { get; set; } = "OFFLINE";
    public DateTime? LastDoorEventAt { get; set; }
}

public class KioskSizeReservationDto
{
    public string Size { get; set; } = "";
    public int PendingPayment { get; set; }
    public int AwaitingDeposit { get; set; }
    public int UnassignedReservations { get; set; }
    public int Stored { get; set; }
}

public class KioskStationStatusResponse
{
    public List<KioskSizeReservationDto> Reservations { get; set; } = new();
    public Guid StationId { get; set; }
    public string StationName { get; set; } = string.Empty;
    public string StationAddress { get; set; } = string.Empty;
    public string ConnectivityStatus { get; set; } = "OFFLINE";
    public List<KioskLockerItemDto> Lockers { get; set; } = new();
}

public class KioskOperationStatusRequest
{
    public Guid StationId { get; set; }
    public Guid BookingId { get; set; }
    public string SessionToken { get; set; } = string.Empty;
}

public class KioskOperationStatusResponse
{
    public string BookingStatus { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string DoorState { get; set; } = string.Empty;
    public bool Complete { get; set; }
    public bool ManualReviewPending { get; set; }
}
