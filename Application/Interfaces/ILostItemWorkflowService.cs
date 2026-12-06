namespace Application.Interfaces;

using Application.DTOs.Support;

public enum LostItemOpStatus
{
    Ok,
    NotFound,
    BadRequest,
    Conflict
}

public sealed record LostItemOpResult(LostItemOpStatus Status, string Message, LostItemCaseDto? Case = null)
{
    public bool IsOk => Status == LostItemOpStatus.Ok;
}

/// <summary>
/// Quy trình tìm đồ thất lạc giai đoạn 1: nhân viên nhận việc → ghi kết quả (ảnh + nơi cất) →
/// khách xác nhận đúng đồ → nhận qua tủ (PIN một lần, tự hoàn tất khi cửa đóng) hoặc tại quầy (mã bàn giao 6 số)
/// → quá hạn nhận qua tủ thì chuyển sang biên bản tài sản bỏ quên.
/// </summary>
public interface ILostItemWorkflowService
{
    Task<List<LostItemCaseDto>> GetStaffCasesAsync(CancellationToken ct = default);
    Task<List<LostItemCaseDto>?> GetCustomerCasesAsync(Guid userId, Guid bookingId, CancellationToken ct = default);
    Task<List<LostItemReturnLockerDto>?> GetReturnLockersAsync(Guid reportId, CancellationToken ct = default);
    Task<LostItemOpResult> ClaimAsync(Guid reportId, Guid staffId, CancellationToken ct = default);
    Task<LostItemOpResult> RecordFoundAsync(Guid reportId, Guid staffId, LostItemFoundRequest request, CancellationToken ct = default);
    Task<LostItemOpResult> CustomerDecideAsync(Guid userId, Guid bookingId, Guid reportId, LostItemDecisionRequest request, CancellationToken ct = default);
    Task<LostItemOpResult> StowInLockerAsync(Guid reportId, Guid staffId, LostItemStowRequest request, CancellationToken ct = default);
    Task<LostItemOpResult> ConfirmCounterHandoverAsync(Guid reportId, Guid staffId, LostItemHandoverRequest request, CancellationToken ct = default);
    /// <summary>Đồng bộ các yêu cầu đang chờ nhận: tủ đã được mở lấy đồ, quá hạn nhận... Trả về số yêu cầu thay đổi.</summary>
    Task<int> SyncAsync(IReadOnlyCollection<Guid>? reportIds = null, CancellationToken ct = default);
}
