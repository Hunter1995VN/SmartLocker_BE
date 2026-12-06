namespace Infrastructure.Services;

using System.Globalization;
using System.Security.Cryptography;
using Application.DTOs.Support;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Quy trình tìm đồ thất lạc giai đoạn 1 (lưu bước chi tiết bằng JSON trong AuditLogs, không đổi cấu trúc DB).
/// </summary>
public sealed class LostItemWorkflowService(
    ISmartLockerDbContext db,
    IAccessPinProtector? pinProtector = null,
    IOfflineTicketService? offlineTickets = null,
    IMqttPublishService? mqtt = null,
    ILostItemEmailNotifier? lostItemEmail = null,
    ILockerNotificationService? notifications = null,
    ILogger<LostItemWorkflowService>? logger = null) : ILostItemWorkflowService
{
    /// <summary>Tiêu đề thông báo trong app (trùng tiêu đề cũ để hiện cả trong khung "Tìm đồ thất lạc").</summary>
    public const string CustomerNoticeTitle = "Phản hồi yêu cầu tìm đồ";
    public static readonly TimeSpan PickupWindow = TimeSpan.FromHours(72);
    private const string StaffRole = "STAFF";

    private readonly List<LostItemEmailPayload> _emails = new();
    private readonly HashSet<Guid> _usersChanged = new();
    private bool _opsChanged;
    private (string DeviceCode, Guid LockerId, string LockerCode, Guid StationId)? _pendingUnlock;

    // ===================== Đọc =====================

    public async Task<List<LostItemCaseDto>> GetStaffCasesAsync(CancellationToken ct = default)
    {
        await TrySyncAsync(null, ct);
        var reports = await db.LostItemReports.AsNoTracking().Include(r => r.Booking)
            .OrderByDescending(r => r.CreatedAt).Take(100).ToListAsync(ct);
        return await BuildDtosAsync(reports, forOwner: false, ct);
    }

    public async Task<List<LostItemCaseDto>?> GetCustomerCasesAsync(Guid userId, Guid bookingId, CancellationToken ct = default)
    {
        if (!await db.Bookings.AnyAsync(b => b.Id == bookingId && b.UserId == userId, ct)) return null;
        var ids = await db.LostItemReports.Where(r => r.BookingId == bookingId).Select(r => r.Id).ToListAsync(ct);
        if (ids.Count > 0) await TrySyncAsync(ids, ct);
        var reports = await db.LostItemReports.AsNoTracking().Include(r => r.Booking)
            .Where(r => r.BookingId == bookingId).OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        return await BuildDtosAsync(reports, forOwner: true, ct);
    }

    public async Task<List<LostItemReturnLockerDto>?> GetReturnLockersAsync(Guid reportId, CancellationToken ct = default)
    {
        var report = await db.LostItemReports.AsNoTracking().Include(r => r.Booking).FirstOrDefaultAsync(r => r.Id == reportId, ct);
        if (report == null) return null;
        var lockers = await AvailableLockersQuery(report.Booking.StationId)
            .OrderBy(l => l.Size).ThenBy(l => l.LockerCode)
            .Select(l => new { l.Id, l.LockerCode, l.Size })
            .ToListAsync(ct);
        return lockers.Select(l => new LostItemReturnLockerDto
        {
            Id = l.Id,
            LockerCode = l.LockerCode,
            Size = l.Size.ToString(),
            IsInspectionLocker = l.Id == report.Booking.LockerId
        }).ToList();
    }

    // ===================== Nhân viên =====================

    public Task<LostItemOpResult> ClaimAsync(Guid reportId, Guid staffId, CancellationToken ct = default) => RunAsync(async () =>
    {
        var report = await LoadReportAsync(reportId, ct);
        if (report == null) return Fail(LostItemOpStatus.NotFound, "Không tìm thấy yêu cầu tìm đồ.");
        if (report.Status != "OPEN")
            return Fail(LostItemOpStatus.Conflict, "Chỉ nhận xử lý yêu cầu đang chờ kiểm tra.");
        var staffName = await StaffNameAsync(staffId, ct);
        var record = await LostItemCaseStore.LoadAsync(db, reportId, ct) ?? new LostItemCaseRecord { ReportId = reportId };
        var takeover = record.AssignedStaffId != null && record.AssignedStaffId != staffId;
        record.Stage = LostItemStages.Searching;
        record.AssignedStaffId = staffId;
        record.AssignedStaffName = staffName;
        record.AssignedAt = DateTime.UtcNow;
        LostItemCaseStore.Append(db, record, staffId, StaffRole);
        LostItemCaseStore.AppendVisibleAudit(db, staffId, StaffRole, "LOST_ITEM_CLAIM", reportId,
            $"Đơn {report.Booking.BookingCode} · {(takeover ? "Chuyển người xử lý sang " : "Nhận xử lý: ")}{staffName}");
        if (!takeover)
            AddCustomerNotice(report.Booking, $"Nhân viên {staffName} đã nhận yêu cầu và đang tìm đồ của bạn tại trạm.");
        _opsChanged = true;
        await db.SaveChangesAsync(ct);
        return Ok("Đã nhận xử lý yêu cầu tìm đồ.");
    }, ct);

    public Task<LostItemOpResult> RecordFoundAsync(Guid reportId, Guid staffId, LostItemFoundRequest request, CancellationToken ct = default) => RunAsync(async () =>
    {
        var location = request.StorageLocation?.Trim() ?? string.Empty;
        var note = request.Note?.Trim();
        if (string.IsNullOrWhiteSpace(request.Photo) || !SupportInput.IsSupportedImage(request.Photo, 500000))
            return Fail(LostItemOpStatus.BadRequest, "Cần ảnh chụp đồ vật JPG/PNG tối đa 500 KB.");
        if (location.Length is < 2 or > 200)
            return Fail(LostItemOpStatus.BadRequest, "Nhập nơi đang cất giữ đồ (2–200 ký tự).");
        if (note?.Length > 1000)
            return Fail(LostItemOpStatus.BadRequest, "Ghi chú tối đa 1000 ký tự.");

        var report = await LoadReportAsync(reportId, ct);
        if (report == null) return Fail(LostItemOpStatus.NotFound, "Không tìm thấy yêu cầu tìm đồ.");
        if (report.Status != "OPEN")
            return Fail(LostItemOpStatus.Conflict, "Yêu cầu không còn ở bước tìm kiếm.");

        var staffName = await StaffNameAsync(staffId, ct);
        var record = await LostItemCaseStore.LoadAsync(db, reportId, ct) ?? new LostItemCaseRecord { ReportId = reportId };
        record.Stage = LostItemStages.AwaitingCustomer;
        record.AssignedStaffId ??= staffId;
        record.AssignedStaffName ??= staffName;
        record.AssignedAt ??= DateTime.UtcNow;
        record.StorageLocation = location;
        record.FoundNote = string.IsNullOrWhiteSpace(note) ? null : note;
        record.FoundBy = staffId;
        record.FoundAt = DateTime.UtcNow;
        record.CustomerDecision = null;
        record.CustomerNote = null;
        record.DecidedAt = null;

        report.Status = "FOUND";
        report.StaffResponse = Limit($"Đã tìm thấy một món đồ khớp mô tả, đang cất tại: {location}."
            + (string.IsNullOrWhiteSpace(note) ? "" : " " + note)
            + " Vui lòng xem ảnh và xác nhận có đúng đồ của bạn.", 2000);
        await ReleaseInspectionLockerAsync(report, staffId, report.StaffResponse, ct);

        LostItemCaseStore.AppendPhoto(db, reportId, request.Photo, staffId, StaffRole);
        LostItemCaseStore.Append(db, record, staffId, StaffRole);
        LostItemCaseStore.AppendVisibleAudit(db, staffId, StaffRole, "LOST_ITEM_FOUND", reportId,
            $"Đơn {report.Booking.BookingCode} · Đã tìm thấy · Nơi cất: {location}");
        AddCustomerNotice(report.Booking,
            $"Đã tìm thấy một món đồ khớp mô tả của bạn. Mở chi tiết đơn {report.Booking.BookingCode} để xem ảnh, xác nhận đúng đồ và chọn cách nhận lại.");
        await QueueEmailAsync(report, "FOUND", null,
            "Our staff found an item matching your description. Please open the booking page in SmartLocker to view the photo, "
            + "confirm that it is yours and choose how to collect it: from a locker with a one-time PIN, or at the station counter with a 6-digit handover code.", ct);
        _opsChanged = true;
        await db.SaveChangesAsync(ct);
        return Ok("Đã ghi nhận tìm thấy đồ và gửi ảnh cho khách xác nhận.");
    }, ct);

    public async Task<LostItemOpResult> StowInLockerAsync(Guid reportId, Guid staffId, LostItemStowRequest request, CancellationToken ct = default)
    {
        _pendingUnlock = null;
        var result = await RunAsync(() => StowCoreAsync(reportId, staffId, request, ct), ct);
        if (!result.IsOk || _pendingUnlock is not { } unlock || mqtt == null) return result;
        var sent = false;
        try { sent = await mqtt.PublishUnlockCommandAsync(unlock.DeviceCode, unlock.LockerId, unlock.LockerCode, "lf-stow-" + Guid.NewGuid().ToString("N")[..12]); }
        catch (Exception ex) { logger?.LogWarning(ex, "Lost-item stow unlock failed for locker {LockerCode}", unlock.LockerCode); }
        if (sent && notifications != null)
        {
            try { await notifications.NotifyLockerUnlockedAsync(unlock.StationId, unlock.LockerId, unlock.LockerCode); } catch { }
        }
        return result with
        {
            Message = sent
                ? $"Đã tạo tủ trả đồ và gửi lệnh mở ô {unlock.LockerCode}. Cất đồ vào tủ rồi đóng chặt cửa."
                : $"Đã tạo tủ trả đồ ở ô {unlock.LockerCode}. Thiết bị chưa nhận lệnh mở — dùng nút \"Mở khóa tủ\" hoặc chìa cơ để cất đồ."
        };
    }

    private async Task<LostItemOpResult> StowCoreAsync(Guid reportId, Guid staffId, LostItemStowRequest request, CancellationToken ct)
    {
        var report = await LoadReportAsync(reportId, ct);
        if (report == null) return Fail(LostItemOpStatus.NotFound, "Không tìm thấy yêu cầu tìm đồ.");
        var record = await LostItemCaseStore.LoadAsync(db, reportId, ct);
        if (record == null || LostItemCaseStore.ResolveStage(report.Status, record) != LostItemStages.AwaitingLockerStow)
            return Fail(LostItemOpStatus.Conflict, "Khách chưa chọn nhận đồ qua tủ hoặc đồ đã được cất vào tủ.");

        var original = report.Booking;
        var locker = await AvailableLockersQuery(original.StationId).FirstOrDefaultAsync(l => l.Id == request.LockerId, ct);
        if (locker == null)
            return Fail(LostItemOpStatus.Conflict, "Ô tủ không còn trống, cửa chưa đóng hoặc không thuộc trạm của đơn.");

        // Mã PIN 8 số duy nhất trong trạm (không trùng PIN đơn khác hay mã ủy quyền đang hiệu lực).
        string pin, hash;
        var attempts = 0;
        do
        {
            if (++attempts > 16) return Fail(LostItemOpStatus.Conflict, "Chưa cấp được mã PIN duy nhất. Vui lòng thử lại.");
            pin = RandomNumberGenerator.GetInt32(0, 100000000).ToString("D8");
            hash = OnlineTicket.HashPin(pin);
        } while (await db.AccessCredentials.AnyAsync(x => x.Booking.StationId == original.StationId && x.IsActive && x.RevokedAt == null && x.AccessCodeHash == hash, ct)
            || await db.PickupDelegations.AnyAsync(x => x.Booking.StationId == original.StationId && x.PinHash == hash && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow, ct));

        string code;
        attempts = 0;
        do
        {
            if (++attempts > 16) return Fail(LostItemOpStatus.Conflict, "Chưa tạo được mã đơn trả đồ. Vui lòng thử lại.");
            code = LostItemCaseStore.ReturnBookingPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        } while (await db.Bookings.AnyAsync(b => b.BookingCode == code, ct));

        var now = DateTime.UtcNow;
        var policyId = await db.PricingPolicies
            .Where(p => p.StationId == original.StationId && p.Size == locker.Size && p.EffectiveTo == null)
            .OrderByDescending(p => p.EffectiveFrom)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);
        var returnBooking = new Booking
        {
            Id = Guid.NewGuid(),
            BookingCode = code,
            UserId = original.UserId,
            StationId = original.StationId,
            LockerId = locker.Id,
            PricingPolicyId = policyId,
            Size = locker.Size,
            Status = BookingStatus.STORED,
            StartAt = now,
            EndAt = now.Add(PickupWindow),
            CheckedInAt = now,
            BaseAmount = 0,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Bookings.Add(returnBooking);

        var offlineNonce = Guid.NewGuid().ToString("N");
        var offlineExpiresAt = returnBooking.EndAt.AddHours(24);
        var credential = new AccessCredential
        {
            Id = Guid.NewGuid(),
            BookingId = returnBooking.Id,
            AccessCodeHash = hash,
            ProtectedAccessCode = pinProtector?.Protect(returnBooking.Id, pin),
            OfflinePayload = offlineTickets?.GenerateHmacToken(returnBooking, pin, offlineExpiresAt, offlineNonce),
            OfflineNonce = offlineNonce,
            OfflineExpiresAt = offlineExpiresAt,
            IsActive = true,
            IssuedAt = now
        };
        OnlineTicket.Rotate(credential, original.StationId, now);
        db.AccessCredentials.Add(credential);

        locker.BusinessStatus = LockerBusinessStatus.OCCUPIED;
        locker.Notes = "Lost item return: " + reportId;
        locker.UpdatedAt = now;

        record.Stage = LostItemStages.AwaitingPickupLocker;
        record.ReturnMethod = LostItemStages.MethodLocker;
        record.ReturnBookingId = returnBooking.Id;
        record.ReturnBookingCode = code;
        record.ReturnLockerId = locker.Id;
        record.ReturnLockerCode = locker.LockerCode;
        record.PickupDeadline = returnBooking.EndAt;
        LostItemCaseStore.Append(db, record, staffId, StaffRole);
        LostItemCaseStore.AppendVisibleAudit(db, staffId, StaffRole, "LOST_ITEM_RETURN_LOCKER", reportId,
            $"Đơn {original.BookingCode} · Cất đồ vào ô {locker.LockerCode} · Đơn trả đồ {code}");

        var stationName = await StationNameAsync(original.StationId, ct);
        AddCustomerNotice(original,
            $"Đồ của bạn đã được cất vào ô {locker.LockerCode} tại {stationName}. Mã PIN mở tủ (đơn {code}) hiện trong mục Tìm đồ thất lạc của đơn {original.BookingCode}. "
            + $"Vui lòng lấy đồ trước {FormatVn(returnBooking.EndAt)}.");
        await QueueEmailAsync(report, "FOUND", locker.LockerCode,
            $"Your item has been placed in locker {locker.LockerCode} at {stationName} under return booking #{code}. "
            + $"Open the Lost item section of booking #{original.BookingCode} in SmartLocker to see your one-time 8-digit PIN, then enter it at the station kiosk. "
            + $"Please collect it before {FormatVn(returnBooking.EndAt)} (Vietnam time); uncollected items are handled under the abandoned property policy.", ct);
        _usersChanged.Add(original.UserId);
        _opsChanged = true;
        await db.SaveChangesAsync(ct);

        var device = locker.IoTDeviceId == null ? null : await db.IoTDevices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == locker.IoTDeviceId && d.StationId == original.StationId, ct);
        if (device != null && device.ConnectivityStatus == "ONLINE" && device.LastSeenAt >= DateTime.UtcNow.AddSeconds(-60))
            _pendingUnlock = (device.DeviceCode, locker.Id, locker.LockerCode, original.StationId);
        return Ok($"Đã tạo tủ trả đồ ở ô {locker.LockerCode}.");
    }

    public Task<LostItemOpResult> ConfirmCounterHandoverAsync(Guid reportId, Guid staffId, LostItemHandoverRequest request, CancellationToken ct = default) => RunAsync(async () =>
    {
        var code = new string((request.Code ?? string.Empty).Where(char.IsDigit).ToArray());
        if (code.Length != 6) return Fail(LostItemOpStatus.BadRequest, "Mã bàn giao gồm 6 chữ số.");
        var report = await LoadReportAsync(reportId, ct);
        if (report == null) return Fail(LostItemOpStatus.NotFound, "Không tìm thấy yêu cầu tìm đồ.");
        var record = await LostItemCaseStore.LoadAsync(db, reportId, ct);
        var stage = LostItemCaseStore.ResolveStage(report.Status, record);
        if (record == null || stage is not (LostItemStages.AwaitingPickupCounter or LostItemStages.CounterExpired))
            return Fail(LostItemOpStatus.Conflict, "Yêu cầu không ở bước chờ nhận tại quầy.");
        if (record.HandoverCodeHash == null || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(HandoverHash(reportId, code)),
                System.Text.Encoding.UTF8.GetBytes(record.HandoverCodeHash)))
            return Fail(LostItemOpStatus.BadRequest, "Mã bàn giao không đúng. Kiểm tra lại mã khách đọc trong ứng dụng.");

        var staffName = await StaffNameAsync(staffId, ct);
        MarkReturned(report, record, staffId, "COUNTER", $"Đã bàn giao đồ cho khách tại quầy (nhân viên {staffName}).");
        LostItemCaseStore.Append(db, record, staffId, StaffRole);
        LostItemCaseStore.AppendVisibleAudit(db, staffId, StaffRole, "LOST_ITEM_HANDOVER", reportId,
            $"Đơn {report.Booking.BookingCode} · Bàn giao tại quầy · Nhân viên {staffName}");
        await QueueEmailAsync(report, "RETURNED", null, "Your item was handed over to you at the station counter after the 6-digit handover code was verified.", ct);
        await db.SaveChangesAsync(ct);
        return Ok("Đã xác nhận bàn giao đồ cho khách.");
    }, ct);

    // ===================== Khách hàng =====================

    public async Task<LostItemOpResult> CustomerDecideAsync(Guid userId, Guid bookingId, Guid reportId, LostItemDecisionRequest request, CancellationToken ct = default)
    {
        string? issuedCode = null;
        var result = await RunAsync(async () =>
        {
            issuedCode = null;
            var note = request.Note?.Trim();
            if (note?.Length > 500) return Fail(LostItemOpStatus.BadRequest, "Ghi chú tối đa 500 ký tự.");
            var method = request.Method?.Trim().ToUpperInvariant();
            if (request.Accept && method is not (LostItemStages.MethodLocker or LostItemStages.MethodCounter))
                return Fail(LostItemOpStatus.BadRequest, "Chọn cách nhận đồ: qua tủ hoặc tại quầy.");

            var report = await LoadReportAsync(reportId, ct);
            if (report == null || report.BookingId != bookingId || report.Booking.UserId != userId)
                return Fail(LostItemOpStatus.NotFound, "Không tìm thấy yêu cầu tìm đồ.");
            var record = await LostItemCaseStore.LoadAsync(db, reportId, ct) ?? new LostItemCaseRecord { ReportId = reportId };
            if (LostItemCaseStore.ResolveStage(report.Status, record) != LostItemStages.AwaitingCustomer)
                return Fail(LostItemOpStatus.Conflict, "Yêu cầu không ở bước chờ bạn xác nhận.");

            record.DecidedAt = DateTime.UtcNow;
            record.CustomerNote = string.IsNullOrWhiteSpace(note) ? null : note;
            if (!request.Accept)
            {
                record.CustomerDecision = "REJECTED";
                record.RejectCount++;
                record.Stage = record.AssignedStaffId != null ? LostItemStages.Searching : LostItemStages.Submitted;
                report.Status = "OPEN";
                report.StaffResponse = Limit("Khách báo đây không phải đồ của mình" + (string.IsNullOrWhiteSpace(note) ? "." : ": " + note), 2000);
                LostItemCaseStore.Append(db, record, userId, "CUSTOMER");
                LostItemCaseStore.AppendVisibleAudit(db, userId, "CUSTOMER", "LOST_ITEM_CUSTOMER_REJECT", reportId,
                    $"Đơn {report.Booking.BookingCode} · Khách báo không đúng đồ" + (string.IsNullOrWhiteSpace(note) ? "" : $" · {note}"));
                _opsChanged = true;
                await db.SaveChangesAsync(ct);
                return Ok("Đã báo nhân viên tiếp tục tìm đồ của bạn.");
            }

            record.CustomerDecision = "CONFIRMED";
            record.ReturnMethod = method;
            var stationName = await StationNameAsync(report.Booking.StationId, ct);
            if (method == LostItemStages.MethodLocker)
            {
                record.Stage = LostItemStages.AwaitingLockerStow;
                AddCustomerNotice(report.Booking, "Bạn đã chọn nhận đồ qua tủ. Nhân viên sẽ cất đồ vào một ô tủ tại trạm và gửi mã PIN mở tủ cho bạn.");
            }
            else
            {
                issuedCode = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
                record.Stage = LostItemStages.AwaitingPickupCounter;
                record.HandoverCodeHash = HandoverHash(reportId, issuedCode);
                record.HandoverCodeProtected = pinProtector?.Protect(reportId, issuedCode);
                record.PickupDeadline = DateTime.UtcNow.Add(PickupWindow);
                AddCustomerNotice(report.Booking,
                    $"Bạn đã chọn nhận đồ tại quầy {stationName}. Đọc mã bàn giao 6 số (trong mục Tìm đồ thất lạc) cho nhân viên trước {FormatVn(record.PickupDeadline.Value)}.");
                await QueueEmailAsync(report, "FOUND", null,
                    $"You chose to collect your item at the {stationName} counter. Show the 6-digit handover code from the Lost item section of booking #{report.Booking.BookingCode} "
                    + $"in SmartLocker to our staff before {FormatVn(record.PickupDeadline.Value)} (Vietnam time).", ct);
            }
            report.StaffResponse = Limit(method == LostItemStages.MethodLocker
                ? "Khách xác nhận đúng đồ, chọn nhận qua tủ."
                : "Khách xác nhận đúng đồ, chọn nhận tại quầy.", 2000);
            LostItemCaseStore.Append(db, record, userId, "CUSTOMER");
            LostItemCaseStore.AppendVisibleAudit(db, userId, "CUSTOMER", "LOST_ITEM_CUSTOMER_CONFIRM", reportId,
                $"Đơn {report.Booking.BookingCode} · Khách xác nhận đúng đồ · Nhận {(method == LostItemStages.MethodLocker ? "qua tủ" : "tại quầy")}");
            _opsChanged = true;
            await db.SaveChangesAsync(ct);
            return Ok(method == LostItemStages.MethodLocker
                ? "Đã xác nhận. Nhân viên sẽ cất đồ vào tủ và gửi mã PIN cho bạn."
                : "Đã xác nhận. Đọc mã bàn giao cho nhân viên khi đến quầy.");
        }, ct);

        if (!result.IsOk) return result;
        var cases = await GetCustomerCasesAsync(userId, bookingId, ct);
        var dto = cases?.FirstOrDefault(c => c.ReportId == reportId);
        if (dto != null && issuedCode != null) { dto.HandoverCode ??= issuedCode; dto.HandoverCodeIssued = true; }
        return result with { Case = dto };
    }

    // ===================== Đồng bộ / quá hạn =====================

    public async Task<int> SyncAsync(IReadOnlyCollection<Guid>? reportIds = null, CancellationToken ct = default)
    {
        var changed = 0;
        await RunAsync(async () =>
        {
            changed = 0;
            var query = db.LostItemReports.Include(r => r.Booking).Where(r => r.Status == "FOUND");
            if (reportIds != null) query = query.Where(r => reportIds.Contains(r.Id));
            var reports = await query.ToListAsync(ct);
            if (reports.Count == 0) return Ok("0");
            var records = await LostItemCaseStore.LoadManyAsync(db, reports.Select(r => r.Id), ct);
            var now = DateTime.UtcNow;
            foreach (var report in reports)
            {
                if (!records.TryGetValue(report.Id, out var record)) continue;
                var stage = LostItemCaseStore.ResolveStage(report.Status, record);
                if (stage is LostItemStages.AwaitingPickupLocker or LostItemStages.MovedToAbandoned && record.ReturnBookingId is { } returnId)
                {
                    var returnBooking = await db.Bookings.Include(b => b.AccessCredential).Include(b => b.Locker)
                        .FirstOrDefaultAsync(b => b.Id == returnId, ct);
                    if (returnBooking == null) continue;
                    if (returnBooking.Status is BookingStatus.COMPLETED or BookingStatus.COMPLETED_MANUAL)
                    {
                        var via = stage == LostItemStages.MovedToAbandoned ? "ABANDONED_RECORD" : "LOCKER";
                        if (returnBooking.Locker is { } usedLocker && usedLocker.Notes == "Lost item return: " + report.Id)
                            usedLocker.Notes = null;
                        MarkReturned(report, record, null, via, via == "LOCKER"
                            ? $"Khách đã mở ô {record.ReturnLockerCode} và lấy lại đồ."
                            : $"Đã bàn giao lại đồ theo biên bản {record.AbandonedRecordCode}.");
                        LostItemCaseStore.Append(db, record, null, "SYSTEM");
                        LostItemCaseStore.AppendVisibleAudit(db, null, "SYSTEM", "LOST_ITEM_RETURNED", report.Id,
                            $"Đơn {report.Booking.BookingCode} · Đã trả đồ ({(via == "LOCKER" ? "qua tủ " + record.ReturnLockerCode : "biên bản " + record.AbandonedRecordCode)})");
                        await QueueEmailAsync(report, "RETURNED", record.ReturnLockerCode,
                            via == "LOCKER"
                                ? $"Locker {record.ReturnLockerCode} was opened with your one-time PIN and the door was closed again, so we consider your item collected."
                                : "Your item was handed back to you under the abandoned property record.", ct);
                        changed++;
                    }
                    else if (returnBooking.Status == BookingStatus.ABANDONED && stage == LostItemStages.MovedToAbandoned)
                    {
                        record.Stage = LostItemStages.Disposed;
                        LostItemCaseStore.Append(db, record, null, "SYSTEM");
                        report.StaffResponse = Limit($"Đồ không được nhận lại đúng hạn và đã được xử lý theo biên bản {record.AbandonedRecordCode}.", 2000);
                        changed++;
                    }
                    else if (stage == LostItemStages.AwaitingPickupLocker && returnBooking.Status == BookingStatus.STORED
                        && returnBooking.CheckedOutAt == null && record.PickupDeadline is { } deadline && now > deadline)
                    {
                        if (await MoveToAbandonedAsync(report, record, returnBooking, ct)) changed++;
                    }
                }
                else if (stage == LostItemStages.AwaitingPickupCounter && record.PickupDeadline is { } counterDeadline && now > counterDeadline)
                {
                    record.Stage = LostItemStages.CounterExpired;
                    LostItemCaseStore.Append(db, record, null, "SYSTEM");
                    LostItemCaseStore.AppendVisibleAudit(db, null, "SYSTEM", "LOST_ITEM_COUNTER_EXPIRED", report.Id,
                        $"Đơn {report.Booking.BookingCode} · Quá hạn nhận tại quầy · Nơi cất: {record.StorageLocation}");
                    AddCustomerNotice(report.Booking,
                        "Đã quá hạn nhận đồ tại quầy. Vui lòng liên hệ bộ phận hỗ trợ SmartLocker sớm; đồ sẽ được xử lý theo quy định tài sản bỏ quên.");
                    _opsChanged = true;
                    changed++;
                }
            }
            if (changed > 0) await db.SaveChangesAsync(ct);
            return Ok(changed.ToString(CultureInfo.InvariantCulture));
        }, ct);
        return changed;
    }

    private async Task<bool> MoveToAbandonedAsync(LostItemReport report, LostItemCaseRecord record, Booking returnBooking, CancellationToken ct)
    {
        var witness = record.FoundBy ?? record.AssignedStaffId;
        if (witness == null || returnBooking.LockerId == null) return false;
        var marker = "LOST_ITEM:" + report.Id;
        var existing = await db.AbandonedPropertyRecords.FirstOrDefaultAsync(a => a.BookingId == returnBooking.Id, ct);
        if (existing == null)
        {
            existing = new AbandonedPropertyRecord
            {
                Id = Guid.NewGuid(),
                RecordCode = $"ABP-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}",
                BookingId = returnBooking.Id,
                LockerId = returnBooking.LockerId.Value,
                StationId = returnBooking.StationId,
                OverdueHours = (int)PickupWindow.TotalHours,
                ItemDescription = Limit("Đồ thất lạc chưa được khách nhận lại: " + report.Description, 2000),
                StaffWitnessId = witness.Value,
                Status = AbandonedPropertyStatus.PENDING_APPROVAL,
                Notes = $"{marker} · Đơn gốc {report.Booking.BookingCode} · Đơn trả đồ {returnBooking.BookingCode}",
                ReportedAt = DateTime.UtcNow
            };
            db.AbandonedPropertyRecords.Add(existing);
        }
        if (returnBooking.AccessCredential is { } credential && credential.IsActive)
        {
            credential.IsActive = false;
            credential.RevokedAt = DateTime.UtcNow;
            credential.RevokeReason = "Lost item pickup window expired";
        }
        record.Stage = LostItemStages.MovedToAbandoned;
        record.AbandonedRecordId = existing.Id;
        record.AbandonedRecordCode = existing.RecordCode;
        LostItemCaseStore.Append(db, record, null, "SYSTEM");
        LostItemCaseStore.AppendVisibleAudit(db, null, "SYSTEM", "LOST_ITEM_MOVED_TO_ABANDONED", report.Id,
            $"Đơn {report.Booking.BookingCode} · Quá hạn nhận qua tủ · Lập biên bản {existing.RecordCode}");
        report.StaffResponse = Limit($"Đã quá hạn nhận đồ qua tủ. Đồ được lập biên bản {existing.RecordCode} và chờ quản lý duyệt.", 2000);
        AddCustomerNotice(report.Booking,
            $"Đã quá hạn lấy đồ ở ô {record.ReturnLockerCode}. Mã PIN đã bị vô hiệu hóa và đồ được lập biên bản {existing.RecordCode}. Vui lòng liên hệ hỗ trợ để nhận lại.");
        _opsChanged = true;
        return true;
    }

    // ===================== Tiện ích =====================

    private async Task TrySyncAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        try { await SyncAsync(ids, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Lost-item sync failed; returning current state.");
            if (db is DbContext tracked) tracked.ChangeTracker.Clear();
        }
    }

    private IQueryable<Locker> AvailableLockersQuery(Guid stationId) => db.Lockers.Where(l => l.StationId == stationId
        && l.BusinessStatus == LockerBusinessStatus.AVAILABLE
        && l.HealthStatus == LockerHealthStatus.HEALTHY
        && l.DoorState == "CLOSED"
        && !l.Bookings.Any(b => b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED));

    private Task<LostItemReport?> LoadReportAsync(Guid reportId, CancellationToken ct) =>
        db.LostItemReports.Include(r => r.Booking).ThenInclude(b => b.Locker).FirstOrDefaultAsync(r => r.Id == reportId, ct);

    private async Task<string> StaffNameAsync(Guid staffId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == staffId).Select(u => u.FullName).FirstOrDefaultAsync(ct) ?? "SmartLocker";

    private async Task<string> StationNameAsync(Guid stationId, CancellationToken ct) =>
        await db.Stations.AsNoTracking().Where(s => s.Id == stationId).Select(s => s.Name).FirstOrDefaultAsync(ct) ?? "SmartLocker Station";

    private static string HandoverHash(Guid reportId, string code) => OnlineTicket.HashPin("LF-HANDOVER:" + reportId.ToString("N") + ":" + code);

    private void MarkReturned(LostItemReport report, LostItemCaseRecord record, Guid? actorId, string via, string response)
    {
        report.Status = "RETURNED";
        report.StaffResponse = Limit(response, 2000);
        record.Stage = LostItemStages.Returned;
        record.ReturnedAt = DateTime.UtcNow;
        record.ReturnedBy = actorId;
        record.ReturnedVia = via;
        AddCustomerNotice(report.Booking, "Đã hoàn tất trả đồ thất lạc. " + response);
        _opsChanged = true;
    }

    /// <summary>Gỡ khóa ô tủ đang bị giữ để kiểm tra và đóng sự cố LF- (cùng điều kiện như phản hồi cũ của nhân viên).</summary>
    private async Task ReleaseInspectionLockerAsync(LostItemReport report, Guid staffId, string note, CancellationToken ct)
    {
        var locker = report.Booking.Locker;
        if (locker?.BusinessStatus == LockerBusinessStatus.BLOCKED && locker.Notes == "Lost item inspection: " + report.Id
            && locker.HealthStatus == LockerHealthStatus.HEALTHY
            && !await db.Bookings.AnyAsync(b => b.Id != report.BookingId && b.LockerId == locker.Id
                && (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED), ct))
        {
            locker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
            locker.Notes = null;
        }
        var incidentCode = "LF-" + report.Id.ToString("N")[..20];
        var incident = await db.SecurityIncidents.FirstOrDefaultAsync(x => x.BookingId == report.BookingId && x.IncidentCode == incidentCode, ct);
        if (incident != null && incident.Status != IncidentStatus.RESOLVED)
        {
            incident.Status = IncidentStatus.RESOLVED;
            incident.ResolvedByUserId = staffId;
            incident.ResolvedAt = DateTime.UtcNow;
            incident.ResolutionNote = Limit(note, 1000);
        }
    }

    private void AddCustomerNotice(Booking original, string body)
    {
        db.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            UserId = original.UserId,
            BookingId = original.Id,
            Channel = "PUSH",
            NotificationType = "GENERIC",
            Title = CustomerNoticeTitle,
            Body = Limit(body, 1000),
            DeepLink = $"/booking-detail?bookingId={original.Id}",
            CreatedAt = DateTime.UtcNow
        });
        _usersChanged.Add(original.UserId);
    }

    private async Task QueueEmailAsync(LostItemReport report, string status, string? lockerCode, string staffResponseEn, CancellationToken ct)
    {
        if (lostItemEmail == null) return;
        var owner = await db.Users.AsNoTracking()
            .Where(u => u.Id == report.Booking.UserId && u.DeletedAt == null)
            .Select(u => new { u.Email, u.FullName })
            .FirstOrDefaultAsync(ct);
        if (owner == null || string.IsNullOrWhiteSpace(owner.Email)) return;
        _emails.Add(new LostItemEmailPayload(
            ReportId: report.Id,
            BookingId: report.BookingId,
            BookingCode: report.Booking.BookingCode,
            RecipientEmail: owner.Email,
            RecipientName: owner.FullName,
            StationName: await StationNameAsync(report.Booking.StationId, ct),
            LockerCode: lockerCode ?? report.Booking.Locker?.LockerCode,
            Description: report.Description,
            Status: status,
            StaffResponse: staffResponseEn,
            LockerHoldApplied: false,
            OccurredAtUtc: DateTime.UtcNow));
    }

    private async Task<LostItemOpResult> RunAsync(Func<Task<LostItemOpResult>> action, CancellationToken ct)
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            _emails.Clear();
            _usersChanged.Clear();
            _opsChanged = false;
            if (db.Database.IsRelational() && db is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct) : null;
            var outcome = await action();
            if (outcome.IsOk && transaction != null) await transaction.CommitAsync(ct);
            return outcome;
        });
        if (!result.IsOk)
        {
            if (db is DbContext dirty) dirty.ChangeTracker.Clear();
            return result;
        }

        // Gửi thư / tín hiệu realtime chỉ sau khi đã commit.
        foreach (var email in _emails.ToList())
        {
            try { await lostItemEmail!.SendReportResolvedAsync(email, ct); }
            catch (Exception ex) { logger?.LogWarning(ex, "Lost-item workflow email failed for report {ReportId}", email.ReportId); }
        }
        if (notifications != null)
        {
            foreach (var userId in _usersChanged.ToList())
            {
                try { await notifications.NotifyUserNotificationsChangedAsync(userId, ct); } catch { }
            }
            if (_opsChanged)
            {
                try { await notifications.NotifyOpsNotificationsChangedAsync(ct); } catch { }
            }
        }
        _emails.Clear();
        _usersChanged.Clear();
        _opsChanged = false;
        return result;
    }

    private async Task<List<LostItemCaseDto>> BuildDtosAsync(List<LostItemReport> reports, bool forOwner, CancellationToken ct)
    {
        if (reports.Count == 0) return new();
        var ids = reports.Select(r => r.Id).ToList();
        var records = await LostItemCaseStore.LoadManyAsync(db, ids, ct);
        var photos = await LostItemCaseStore.LoadPhotosAsync(db, ids, ct);
        var stationIds = reports.Select(r => r.Booking.StationId).Distinct().ToList();
        var stations = await db.Stations.AsNoTracking().Where(s => stationIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.Address }).ToListAsync(ct);
        var returnIds = records.Values.Where(r => r.ReturnBookingId != null).Select(r => r.ReturnBookingId!.Value).ToList();
        var credentials = forOwner && returnIds.Count > 0
            ? await db.AccessCredentials.AsNoTracking().Where(c => returnIds.Contains(c.BookingId)).ToListAsync(ct)
            : new List<AccessCredential>();

        return reports.Select(report =>
        {
            records.TryGetValue(report.Id, out var record);
            var station = stations.FirstOrDefault(s => s.Id == report.Booking.StationId);
            var stage = LostItemCaseStore.ResolveStage(report.Status, record);
            var dto = new LostItemCaseDto
            {
                ReportId = report.Id,
                BookingId = report.BookingId,
                Status = report.Status,
                Stage = stage,
                AssignedStaffName = record?.AssignedStaffName,
                AssignedAt = record?.AssignedAt,
                FoundPhoto = photos.GetValueOrDefault(report.Id),
                StorageLocation = record?.StorageLocation,
                FoundNote = record?.FoundNote,
                FoundAt = record?.FoundAt,
                CustomerDecision = record?.CustomerDecision,
                CustomerNote = record?.CustomerNote,
                DecidedAt = record?.DecidedAt,
                RejectCount = record?.RejectCount ?? 0,
                ReturnMethod = record?.ReturnMethod,
                ReturnBookingId = record?.ReturnBookingId,
                ReturnBookingCode = record?.ReturnBookingCode,
                ReturnLockerCode = record?.ReturnLockerCode,
                StationName = station?.Name,
                StationAddress = station?.Address,
                PickupDeadline = record?.PickupDeadline,
                ReturnedAt = record?.ReturnedAt,
                AbandonedRecordCode = record?.AbandonedRecordCode,
                HandoverCodeIssued = record?.HandoverCodeHash != null
            };
            if (forOwner && record != null)
            {
                if (stage == LostItemStages.AwaitingPickupLocker && record.ReturnBookingId is { } rid)
                {
                    var credential = credentials.FirstOrDefault(c => c.BookingId == rid && c.IsActive && c.RevokedAt == null);
                    dto.PickupPin = OnlineTicket.GetDisplayPin(credential, pinProtector);
                }
                if (stage is LostItemStages.AwaitingPickupCounter or LostItemStages.CounterExpired && record.HandoverCodeProtected != null)
                    dto.HandoverCode = pinProtector?.Unprotect(report.Id, record.HandoverCodeProtected);
            }
            return dto;
        }).ToList();
    }

    private static string FormatVn(DateTime utc) => utc.AddHours(7).ToString("HH:mm dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string Limit(string value, int max) => value.Length > max ? value[..max] : value;

    private static LostItemOpResult Ok(string message) => new(LostItemOpStatus.Ok, message);

    private static LostItemOpResult Fail(LostItemOpStatus status, string message) => new(status, message);
}
