namespace Infrastructure.Services;

using System.Text.Json;
using Application.DTOs.Support;
using Application.Interfaces;
using Domain.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Hồ sơ xử lý chi tiết của một yêu cầu tìm đồ thất lạc.
/// Lưu dạng JSON trong AuditLogs (Action = LOST_ITEM_CASE_META, TargetId = Id yêu cầu); mỗi lần thay đổi
/// thêm một bản ghi mới và bản ghi mới nhất là trạng thái hiện tại. Không thay đổi cấu trúc database.
/// Ảnh đồ vật nhân viên chụp được lưu riêng (Action = LOST_ITEM_FOUND_PHOTO) để không nhân bản ảnh mỗi lần cập nhật.
/// </summary>
public sealed class LostItemCaseRecord
{
    public Guid ReportId { get; set; }
    public string Stage { get; set; } = LostItemStages.Submitted;
    public Guid? AssignedStaffId { get; set; }
    public string? AssignedStaffName { get; set; }
    public DateTime? AssignedAt { get; set; }
    public string? StorageLocation { get; set; }
    public string? FoundNote { get; set; }
    public Guid? FoundBy { get; set; }
    public DateTime? FoundAt { get; set; }
    public string? CustomerDecision { get; set; }
    public string? CustomerNote { get; set; }
    public DateTime? DecidedAt { get; set; }
    public int RejectCount { get; set; }
    public string? ReturnMethod { get; set; }
    public Guid? ReturnBookingId { get; set; }
    public string? ReturnBookingCode { get; set; }
    public Guid? ReturnLockerId { get; set; }
    public string? ReturnLockerCode { get; set; }
    public DateTime? PickupDeadline { get; set; }
    public string? HandoverCodeHash { get; set; }
    public string? HandoverCodeProtected { get; set; }
    public int HandoverFailedAttempts { get; set; }
    public DateTime? ReturnedAt { get; set; }
    public Guid? ReturnedBy { get; set; }
    public string? ReturnedVia { get; set; }
    public Guid? AbandonedRecordId { get; set; }
    public string? AbandonedRecordCode { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public static class LostItemCaseStore
{
    public const string MetaAction = "LOST_ITEM_CASE_META";
    public const string PhotoAction = "LOST_ITEM_FOUND_PHOTO";
    public const string Target = "LostItemReport";
    /// <summary>Tiền tố mã đơn trả đồ thất lạc qua tủ (đơn 0đ, không tính phí quá hạn, không gia hạn).</summary>
    public const string ReturnBookingPrefix = "LFR-";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsReturnBookingCode(string? code) =>
        code != null && code.StartsWith(ReturnBookingPrefix, StringComparison.OrdinalIgnoreCase);

    public static async Task<LostItemCaseRecord?> LoadAsync(ISmartLockerDbContext db, Guid reportId, CancellationToken ct = default)
    {
        var key = reportId.ToString();
        var log = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == MetaAction && a.TargetEntity == Target && a.TargetId == key)
            .OrderByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);
        return Deserialize(log?.Details);
    }

    public static async Task<Dictionary<Guid, LostItemCaseRecord>> LoadManyAsync(ISmartLockerDbContext db, IEnumerable<Guid> reportIds, CancellationToken ct = default)
    {
        var keys = reportIds.Select(id => id.ToString()).Distinct().ToList();
        var result = new Dictionary<Guid, LostItemCaseRecord>();
        if (keys.Count == 0) return result;
        var logs = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == MetaAction && a.TargetEntity == Target && a.TargetId != null && keys.Contains(a.TargetId))
            .OrderBy(a => a.Id)
            .Select(a => a.Details)
            .ToListAsync(ct);
        foreach (var details in logs)
        {
            var rec = Deserialize(details);
            if (rec != null) result[rec.ReportId] = rec; // bản ghi sau ghi đè bản ghi trước
        }
        return result;
    }

    public static async Task<Dictionary<Guid, string>> LoadPhotosAsync(ISmartLockerDbContext db, IEnumerable<Guid> reportIds, CancellationToken ct = default)
    {
        var keys = reportIds.Select(id => id.ToString()).Distinct().ToList();
        var result = new Dictionary<Guid, string>();
        if (keys.Count == 0) return result;
        var logs = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == PhotoAction && a.TargetEntity == Target && a.TargetId != null && keys.Contains(a.TargetId))
            .OrderBy(a => a.Id)
            .Select(a => new { a.TargetId, a.Details })
            .ToListAsync(ct);
        foreach (var log in logs)
        {
            if (Guid.TryParse(log.TargetId, out var id) && !string.IsNullOrEmpty(log.Details)) result[id] = log.Details;
        }
        return result;
    }

    /// <summary>Thêm một bản ghi trạng thái mới (chưa SaveChanges).</summary>
    public static void Append(ISmartLockerDbContext db, LostItemCaseRecord record, Guid? actorId, string? actorRole)
    {
        record.UpdatedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserRole = actorRole,
            Action = MetaAction,
            TargetEntity = Target,
            TargetId = record.ReportId.ToString(),
            Details = JsonSerializer.Serialize(record, Json),
            CreatedAt = DateTime.UtcNow
        });
    }

    public static void AppendPhoto(ISmartLockerDbContext db, Guid reportId, string photo, Guid? actorId, string? actorRole)
    {
        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserRole = actorRole,
            Action = PhotoAction,
            TargetEntity = Target,
            TargetId = reportId.ToString(),
            Details = photo,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>Dòng nhật ký hiển thị trên màn hình Audit Log (không chứa mã PIN/mã bàn giao).</summary>
    public static void AppendVisibleAudit(ISmartLockerDbContext db, Guid? actorId, string? actorRole, string action, Guid reportId, string details)
    {
        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserRole = actorRole,
            Action = action,
            TargetEntity = Target,
            TargetId = reportId.ToString(),
            Details = details.Length > 1000 ? details[..1000] : details,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>Bước hiện tại: trạng thái gốc trong bảng LostItemReports luôn được ưu tiên cho các kết cục cuối.</summary>
    public static string ResolveStage(string reportStatus, LostItemCaseRecord? record)
    {
        if (reportStatus == "RETURNED") return LostItemStages.Returned;
        if (reportStatus == "NOT_FOUND") return LostItemStages.NotFound;
        if (record == null) return reportStatus == "FOUND" ? LostItemStages.AwaitingCustomer : LostItemStages.Submitted;
        if (reportStatus == "OPEN" && record.Stage is not (LostItemStages.Submitted or LostItemStages.Searching))
            return record.AssignedStaffId != null ? LostItemStages.Searching : LostItemStages.Submitted;
        if (reportStatus == "FOUND" && record.Stage is LostItemStages.Submitted or LostItemStages.Searching)
            return LostItemStages.AwaitingCustomer;
        return record.Stage;
    }

    private static LostItemCaseRecord? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<LostItemCaseRecord>(json, Json); }
        catch (JsonException) { return null; }
    }
}
