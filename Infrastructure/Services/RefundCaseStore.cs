namespace Infrastructure.Services;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.DTOs.Refund;
using Application.Interfaces;
using Domain.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Hồ sơ xử lý một phiếu hoàn tiền (thông tin tài khoản nhận + bước xử lý).
/// Lưu dạng JSON trong AuditLogs (Action = REFUND_CASE_META), mỗi lần thay đổi thêm một bản ghi mới;
/// bản ghi mới nhất theo PaymentId là trạng thái hiện tại. Không thay đổi cấu trúc database.
/// </summary>
public sealed class RefundCaseRecord
{
    public Guid PaymentId { get; set; }
    public Guid BookingId { get; set; }
    public Guid UserId { get; set; }
    public string Stage { get; set; } = RefundStages.AwaitingInfo;
    public string? BankBin { get; set; }
    public string? BankName { get; set; }
    public string? AccountNumber { get; set; }
    public string? AccountHolder { get; set; }
    public Guid? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? TransferReference { get; set; }
    public Guid? TransferredBy { get; set; }
    public DateTime? TransferredAt { get; set; }
    public string? AdminNote { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool HasDestination =>
        !string.IsNullOrWhiteSpace(BankBin) && !string.IsNullOrWhiteSpace(AccountNumber) && !string.IsNullOrWhiteSpace(AccountHolder);
}

public static class RefundCaseStore
{
    /// <summary>Bản ghi trạng thái phiếu hoàn tiền (ẩn khỏi màn hình nhật ký vì chứa số tài khoản đầy đủ).</summary>
    public const string MetaAction = "REFUND_CASE_META";
    /// <summary>Tài khoản nhận tiền khách lưu để dùng lại (ẩn khỏi màn hình nhật ký).</summary>
    public const string SavedAccountAction = "USER_REFUND_ACCOUNT";
    private const string MetaTarget = "Payment";
    private const string AccountTarget = "User";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Digits = new("^[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex HolderChars = new("^[A-Z ]+$", RegexOptions.Compiled);
    private static readonly Regex TransferRefChars = new("^[A-Za-z0-9._/\\- ]+$", RegexOptions.Compiled);

    public static async Task<RefundCaseRecord?> LoadAsync(ISmartLockerDbContext db, Guid paymentId, CancellationToken ct = default)
    {
        var key = paymentId.ToString();
        var log = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == MetaAction && a.TargetEntity == MetaTarget && a.TargetId == key)
            .OrderByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);
        return Deserialize<RefundCaseRecord>(log?.Details);
    }

    public static async Task<Dictionary<Guid, RefundCaseRecord>> LoadManyAsync(ISmartLockerDbContext db, IEnumerable<Guid> paymentIds, CancellationToken ct = default)
    {
        var keys = paymentIds.Select(id => id.ToString()).Distinct().ToList();
        var result = new Dictionary<Guid, RefundCaseRecord>();
        if (keys.Count == 0) return result;
        var logs = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == MetaAction && a.TargetEntity == MetaTarget && a.TargetId != null && keys.Contains(a.TargetId))
            .OrderBy(a => a.Id)
            .ToListAsync(ct);
        foreach (var log in logs)
        {
            var rec = Deserialize<RefundCaseRecord>(log.Details);
            if (rec != null) result[rec.PaymentId] = rec; // bản ghi sau ghi đè bản ghi trước
        }
        return result;
    }

    /// <summary>Thêm một bản ghi trạng thái mới (chưa SaveChanges).</summary>
    public static void Append(ISmartLockerDbContext db, RefundCaseRecord record, Guid? actorId, string? actorRole)
    {
        record.UpdatedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserRole = actorRole,
            Action = MetaAction,
            TargetEntity = MetaTarget,
            TargetId = record.PaymentId.ToString(),
            Details = JsonSerializer.Serialize(record, Json),
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>Thêm một dòng nhật ký hiển thị trên màn hình Audit Log (số tài khoản đã che).</summary>
    public static void AppendVisibleAudit(ISmartLockerDbContext db, Guid? actorId, string? actorRole, string action,
        RefundCaseRecord record, decimal amount, string bookingCode, string? extra = null)
    {
        var bank = string.IsNullOrWhiteSpace(record.BankName) ? "-" : record.BankName;
        var account = string.IsNullOrWhiteSpace(record.AccountNumber) ? "-" : Mask(record.AccountNumber);
        var details = $"Đơn {bookingCode} · {amount:N0} VNĐ · {bank} {account}" + (string.IsNullOrWhiteSpace(extra) ? "" : $" · {extra}");
        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserRole = actorRole,
            Action = action,
            TargetEntity = MetaTarget,
            TargetId = record.PaymentId.ToString(),
            Details = details.Length > 1000 ? details[..1000] : details,
            CreatedAt = DateTime.UtcNow
        });
    }

    public static async Task<SavedRefundAccountDto?> LoadSavedAccountAsync(ISmartLockerDbContext db, Guid userId, CancellationToken ct = default)
    {
        var log = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == SavedAccountAction && a.TargetEntity == AccountTarget && a.UserId == userId)
            .OrderByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);
        return Deserialize<SavedRefundAccountDto>(log?.Details);
    }

    public static void AppendSavedAccount(ISmartLockerDbContext db, Guid userId, SavedRefundAccountDto account)
    {
        db.AuditLogs.Add(new AuditLog
        {
            UserId = userId,
            UserRole = "TRAVELER",
            Action = SavedAccountAction,
            TargetEntity = AccountTarget,
            TargetId = userId.ToString(),
            Details = JsonSerializer.Serialize(account, Json),
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>
    /// Kiểm tra và chuẩn hóa tài khoản nhận tiền: BIN 6 số, số tài khoản 6–19 chữ số,
    /// tên chủ tài khoản in hoa không dấu (theo cách ngân hàng hiển thị).
    /// </summary>
    public static (bool Ok, string? Error, SavedRefundAccountDto? Account) Validate(RefundDestinationInput? input)
    {
        if (input == null) return (false, "Vui lòng nhập tài khoản nhận tiền hoàn.", null);
        var bin = (input.BankBin ?? "").Trim();
        var bankName = (input.BankName ?? "").Trim();
        var account = Regex.Replace(input.AccountNumber ?? "", "[\\s.\\-]", "");
        var holder = NormalizeHolder(input.AccountHolder);

        if (bin.Length != 6 || !Digits.IsMatch(bin))
            return (false, "Vui lòng chọn ngân hàng nhận tiền hợp lệ.", null);
        if (bankName.Length == 0 || bankName.Length > 100)
            return (false, "Tên ngân hàng không hợp lệ.", null);
        if (account.Length < 6 || account.Length > 19 || !Digits.IsMatch(account))
            return (false, "Số tài khoản phải gồm 6–19 chữ số.", null);
        if (holder.Length < 2 || holder.Length > 70 || !HolderChars.IsMatch(holder))
            return (false, "Tên chủ tài khoản chỉ gồm chữ cái (viết không dấu), 2–70 ký tự.", null);

        return (true, null, new SavedRefundAccountDto
        {
            BankBin = bin,
            BankName = bankName,
            AccountNumber = account,
            AccountHolder = holder
        });
    }

    /// <summary>Có ít nhất một trường tài khoản được nhập (để phân biệt "không khai báo" với "khai báo sai").</summary>
    public static bool HasAnyValue(RefundDestinationInput? input) =>
        input != null && (!string.IsNullOrWhiteSpace(input.BankBin) || !string.IsNullOrWhiteSpace(input.AccountNumber)
            || !string.IsNullOrWhiteSpace(input.AccountHolder));

    public static (bool Ok, string? Error, string? Value) ValidateTransferReference(string? reference)
    {
        var value = (reference ?? "").Trim();
        if (value.Length < 4 || value.Length > 64 || !TransferRefChars.IsMatch(value))
            return (false, "Vui lòng nhập mã giao dịch ngân hàng (4–64 ký tự, chỉ gồm chữ, số và . _ / -).", null);
        return (true, null, value);
    }

    public static string NormalizeHolder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = value.Trim().Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        }
        var noMarks = sb.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
        return Regex.Replace(noMarks, "\\s+", " ").Trim();
    }

    public static string Mask(string? accountNumber)
    {
        if (string.IsNullOrWhiteSpace(accountNumber)) return string.Empty;
        var tail = accountNumber.Length <= 4 ? accountNumber : accountNumber[^4..];
        return "••••" + tail;
    }

    /// <summary>Nội dung chuyển khoản không dấu, dùng cho mã VietQR và để khách đối chiếu sao kê.</summary>
    public static string TransferContent(string bookingCode) => $"HOAN TIEN {bookingCode}".Trim();

    /// <summary>Bước xử lý mặc định cho phiếu cũ chưa có hồ sơ (tạo trước khi có tính năng này).</summary>
    public static string LegacyStage(Domain.Enums.PaymentStatus status) => status switch
    {
        Domain.Enums.PaymentStatus.PAID or Domain.Enums.PaymentStatus.REFUNDED => RefundStages.Transferred,
        Domain.Enums.PaymentStatus.FAILED or Domain.Enums.PaymentStatus.EXPIRED => RefundStages.Rejected,
        _ => RefundStages.AwaitingInfo
    };

    private static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return null; }
    }
}
