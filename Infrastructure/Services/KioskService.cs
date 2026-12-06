namespace Infrastructure.Services;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Application.DTOs.Common;
using Application.DTOs.Kiosk;
using Application.DTOs.Booking;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

public class KioskService : IKioskService
{
    private readonly ISmartLockerDbContext _context;
    private readonly IMqttPublishService _mqttPublishService;
    private readonly ILockerNotificationService _notificationService;
    private readonly IPricingService _pricingService;
    private readonly IPaymentGatewayService? _paymentGateway;
    private readonly IBookingService? _bookingService;
    private readonly IOfflineTicketService? _offlineTicketService;
    private readonly ILogger<KioskService> _logger;

    public KioskService(
        ISmartLockerDbContext context,
        IMqttPublishService mqttPublishService,
        ILockerNotificationService notificationService,
        IPricingService pricingService,
        ILogger<KioskService> logger,
        IBookingService? bookingService = null,
        IPaymentGatewayService? paymentGateway = null,
        IOfflineTicketService? offlineTicketService = null)
    {
        _context = context;
        _mqttPublishService = mqttPublishService;
        _notificationService = notificationService;
        _pricingService = pricingService;
        _logger = logger;
        _bookingService = bookingService;
        _paymentGateway = paymentGateway;
        _offlineTicketService = offlineTicketService;
    }

    private static string FeeSessionHash(string? type, string payload, string token) =>
        OnlineTicket.HashPin($"CHECKOUT_FEE:{type?.ToUpperInvariant()}:{OnlineTicket.HashPin(payload.Trim())}:{token}");

    public async Task<ApiResponse<CreateBookingResponse>> PayOverdueAsync(KioskFeePaymentRequest request)
    {
        if (_bookingService == null || request.SessionToken?.Length != 64 || string.IsNullOrWhiteSpace(request.Payload))
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Phiên thanh toán Kiosk không hợp lệ.");
        var hash = FeeSessionHash(request.CredentialType, request.Payload, request.SessionToken);
        var booking = await _context.Bookings.Include(b => b.Locker).FirstOrDefaultAsync(b => b.Id == request.BookingId
            && b.StationId == request.StationId && b.Status == BookingStatus.STORED && b.KioskSessionHash == hash
            && b.KioskSessionExpiresAt > DateTime.UtcNow && b.AccessCredential != null
            && b.AccessCredential.IsActive && b.AccessCredential.RevokedAt == null);
        if (booking?.Locker == null) return ApiResponse<CreateBookingResponse>.ErrorResponse("Phiên thanh toán đã hết hạn. Vui lòng xác thực lại.");
        var online = await _context.IoTDevices.AnyAsync(d => d.Id == booking.Locker.IoTDeviceId && d.StationId == request.StationId
            && d.ConnectivityStatus == "ONLINE" && d.LastSeenAt >= DateTime.UtcNow.AddSeconds(-60));
        if (!online) return ApiResponse<CreateBookingResponse>.ErrorResponse("Thiết bị tại trạm chưa kết nối. Vui lòng liên hệ nhân viên trước khi thanh toán.");
        return await _bookingService.PayOverdueFeeAsync(booking.UserId, booking.Id);
    }

    public async Task<ApiResponse<KioskOperationStatusResponse>> GetOperationStatusAsync(KioskOperationStatusRequest request)
    {
        if (request.SessionToken?.Length != 64) return ApiResponse<KioskOperationStatusResponse>.ErrorResponse("Phiên thao tác không hợp lệ.");
        var hash = OnlineTicket.HashPin(request.SessionToken);
        var booking = await _context.Bookings.Include(b => b.Locker).FirstOrDefaultAsync(b => b.Id == request.BookingId
            && b.StationId == request.StationId && b.KioskSessionHash == hash && b.KioskSessionExpiresAt > DateTime.UtcNow);
        if (booking == null) return ApiResponse<KioskOperationStatusResponse>.ErrorResponse("Phiên thao tác đã hết hạn.");
        var pickup = booking.CheckedOutAt != null;
        return ApiResponse<KioskOperationStatusResponse>.SuccessResponse(new() {
            BookingStatus = booking.Status.ToString(), Operation = pickup ? "CHECK_OUT" : "CHECK_IN",
            DoorState = booking.Locker?.DoorState ?? "UNKNOWN",
            Complete = pickup ? booking.Status is BookingStatus.COMPLETED or BookingStatus.COMPLETED_MANUAL : booking.Status == BookingStatus.STORED,
            ManualReviewPending = booking.Status == BookingStatus.STORED && !string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl)
        });
    }

    private static string NormalizeAccessCode(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private async Task<Booking?> FindAuthorizedBookingAsync(Guid stationId, string? type, string payload, bool sensorReport = false)
    {
        var now = DateTime.UtcNow;
        var query = _context.Bookings.Include(b => b.AccessCredential).Include(b => b.Locker)
            .Include(b => b.Station).Include(b => b.Payments)
            .Where(b => b.StationId == stationId && b.AccessCredential != null
                && b.AccessCredential.IsActive && b.AccessCredential.RevokedAt == null
                && (b.AccessCredential.AuthLockUntil == null || b.AccessCredential.AuthLockUntil <= now));
        if (string.Equals(type, "QR", StringComparison.OrdinalIgnoreCase))
        {
            var matched = await query.FirstOrDefaultAsync(b => (b.AccessCredential!.QrPayload == payload || b.AccessCredential.OfflinePayload == payload)
                && (b.AccessCredential.QrExpiresAt > now || (sensorReport && b.CheckedOutAt > now.AddMinutes(-15))));
            if (matched != null) return matched;

            if (_offlineTicketService != null && payload.Contains('.'))
            {
                var (isValid, ticket, _) = _offlineTicketService.VerifyHmacToken(payload);
                if (isValid && ticket != null && ticket.StationId == stationId)
                {
                    return await query.FirstOrDefaultAsync(b => b.Id == ticket.BookingId);
                }
            }
            return null;
        }
        var cleanPin = NormalizeAccessCode(payload);
        if (!string.Equals(type, "ACCESS_CODE", StringComparison.OrdinalIgnoreCase)
            || cleanPin.Length != 8 || cleanPin.Any(c => c < '0' || c > '9')) return null;
        var hash = OnlineTicket.HashPin(cleanPin);
        // A PIN shared by owner and delegation namespaces is ambiguous; never pick an arbitrary booking.
        if (await _context.PickupDelegations.AnyAsync(x => x.Booking.StationId == stationId && x.PinHash == hash
            && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > now)) return null;
        // Reject ambiguous PINs rather than selecting an arbitrary booking.
        var matches = await query.Where(b => b.AccessCredential!.AccessCodeHash == hash
            && (b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)).Take(2).ToListAsync();
        return matches.Count == 1 ? matches[0] : null;
    }

    public async Task<ApiResponse<KioskCheckInResponse>> CheckInAsync(KioskCheckInRequest request)
    {
        var commandId = Guid.NewGuid().ToString("N");
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (_context.Database.IsRelational() && _context is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            var result = await CheckInCoreAsync(request, commandId);
            if (result.Success && transaction != null) await transaction.CommitAsync();
            return result;
        });
    }

    private async Task<ApiResponse<KioskCheckInResponse>> CheckInCoreAsync(KioskCheckInRequest request, string commandId)
    {
        if (request.StationId == Guid.Empty || string.IsNullOrWhiteSpace(request.Payload))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Dữ liệu xác thực không hợp lệ.");

        var booking = await FindAuthorizedBookingAsync(request.StationId, request.CredentialType, request.Payload.Trim());

        if (booking == null)
        {
            var cleanPin = NormalizeAccessCode(request.Payload);
            if (string.Equals(request.CredentialType, "ACCESS_CODE", StringComparison.OrdinalIgnoreCase)
                && cleanPin.Length == 8 && cleanPin.All(c => c >= '0' && c <= '9'))
            {
                var pinHash = OnlineTicket.HashPin(cleanPin);
                var isDelegationPin = await _context.PickupDelegations.AnyAsync(x =>
                    x.Booking.StationId == request.StationId
                    && x.PinHash == pinHash
                    && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow);
                if (isDelegationPin)
                    return ApiResponse<KioskCheckInResponse>.ErrorResponse(
                        "Đây là mã ủy quyền lấy đồ hộ. Vui lòng chọn chức năng 'Lấy đồ' (Check-out) tại màn hình chính của Kiosk.");
            }
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Không tìm thấy thông tin đơn đặt chỗ tương ứng. Vui lòng kiểm tra lại mã PIN hoặc mã đặt chỗ.");
        }

        if (booking.Status != BookingStatus.CONFIRMED)
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Chỉ có thể gửi đồ với đơn đã thanh toán và được xác nhận.");
        if (booking.Station.Status != StationStatus.ACTIVE)
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Trạm hiện không hoạt động.");

        var now = DateTime.UtcNow;
        if (booking.CheckedInAt > now.AddSeconds(-30))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Đang chờ thiết bị phản hồi. Không gửi lại lệnh mở tủ.");
        var paidAt = booking.Payments.Where(p => p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID)
            .Select(p => p.PaidAt).Max();
        if (paidAt == null)
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Đơn chưa thanh toán.");
        if (now < booking.StartAt)
        {
            var startVn = booking.StartAt.AddHours(7);
            return ApiResponse<KioskCheckInResponse>.ErrorResponse(
                $"Chưa đến giờ mở tủ. Vui lòng quay lại từ {startVn:HH:mm dd/MM/yyyy} để nhận tủ.");
        }
        var holdStart = booking.StartAt > paidAt.Value ? booking.StartAt : paidAt.Value;
        if (now > holdStart.AddMinutes(30))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Đơn đã hết thời gian nhận tủ 30 phút kể từ giờ bắt đầu.");

        // Dynamic Allocation (Gán tủ động nếu chưa có)
        Locker? assignedLocker = booking.Locker;
        if (assignedLocker == null)
        {
            assignedLocker = await LockerAvailability.ReadyLockers(_context, request.StationId, DateTime.UtcNow)
                .Where(l => l.Size == booking.Size)
                .OrderBy(l => l.LockerCode).FirstOrDefaultAsync();

            if (assignedLocker == null)
                return ApiResponse<KioskCheckInResponse>.ErrorResponse($"Hiện trạm không còn ô tủ cỡ {booking.Size} khả dụng.");

            booking.LockerId = assignedLocker.Id;
            booking.Locker = assignedLocker;
            assignedLocker.BusinessStatus = LockerBusinessStatus.RESERVED;
        }

        // A staff-approved spare can be larger than the purchased size.
        if (assignedLocker.StationId != request.StationId || assignedLocker.Size < booking.Size
            || assignedLocker.HealthStatus != LockerHealthStatus.HEALTHY
            || assignedLocker.DoorState != "CLOSED"
            || assignedLocker.BusinessStatus is not (LockerBusinessStatus.RESERVED or LockerBusinessStatus.AVAILABLE))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Ô tủ được gán không khả dụng.");
        if (await _context.Bookings.AnyAsync(b => b.Id != booking.Id && b.LockerId == assignedLocker.Id
            && (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Ô tủ đang được sử dụng bởi đơn khác. Vui lòng liên hệ nhân viên.");
        booking.CheckedInAt = DateTime.UtcNow;

        // Find device code to send command
        var iotDevice = await _context.IoTDevices
            .FirstOrDefaultAsync(d => d.Id == assignedLocker.IoTDeviceId && d.StationId == request.StationId);
        if (iotDevice == null)
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Ô tủ chưa được ánh xạ thiết bị tại trạm.");
        if (iotDevice.ConnectivityStatus != "ONLINE" || iotDevice.LastSeenAt == null || iotDevice.LastSeenAt < DateTime.UtcNow.AddSeconds(-60))
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Thiết bị tại ô tủ chưa kết nối. Vui lòng liên hệ nhân viên.");
        var deviceCode = iotDevice.DeviceCode;
        var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        booking.KioskSessionHash = OnlineTicket.HashPin(sessionToken);
        booking.KioskSessionExpiresAt = DateTime.UtcNow.AddMinutes(15);

        if (request.ProhibitedItemsAccepted)
        {
            _context.AuditLogs.Add(new AuditLog
            {
                UserId = booking.UserId,
                Action = "KIOSK_PROHIBITED_ITEMS_CONSENT",
                TargetEntity = "Booking",
                TargetId = booking.Id.ToString(),
                Details = $"Traveler confirmed prohibited items commitment (v1.0) at Kiosk check-in (Station {request.StationId}, Locker {assignedLocker.LockerCode}).",
                CreatedAt = DateTime.UtcNow
            });
        }

        // Save state
        await _context.SaveChangesAsync();

        // Dispatch MQTT Unlock command
        if (!await _mqttPublishService.PublishUnlockCommandAsync(deviceCode, assignedLocker.Id, assignedLocker.LockerCode, commandId))
        {
            booking.CheckedInAt = null;
            await _context.SaveChangesAsync();
            return ApiResponse<KioskCheckInResponse>.ErrorResponse("Không gửi được lệnh mở tủ. Vui lòng thử lại hoặc liên hệ nhân viên.");
        }

        // Dispatch SignalR
        try { await _notificationService.NotifyLockerUnlockedAsync(request.StationId, assignedLocker.Id, assignedLocker.LockerCode); }
        catch (Exception ex) { _logger.LogWarning("Unlock notification failed ({ErrorType}); operation remains pending sensor confirmation.", ex.GetType().Name); }

        return ApiResponse<KioskCheckInResponse>.SuccessResponse(new KioskCheckInResponse
        {
            SessionToken = sessionToken,
            BookingId = booking.Id,
            BookingCode = booking.BookingCode,
            LockerId = assignedLocker.Id,
            LockerCode = assignedLocker.LockerCode,
            LockerSize = assignedLocker.Size.ToString(),
            DoorState = assignedLocker.DoorState,
            Message = $"Xác thực thành công! Đã gửi lệnh mở ô tủ {assignedLocker.LockerCode}. Vui lòng đặt đồ và đóng chặt cửa."
        }, "Check-in thành công");
    }

    public async Task<ApiResponse<KioskCheckOutResponse>> CheckOutAsync(KioskCheckOutRequest request)
    {
        var commandId = Guid.NewGuid().ToString("N");
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (_context.Database.IsRelational() && _context is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            var result = await CheckOutCoreAsync(request, commandId);
            if (result.Success && transaction != null) await transaction.CommitAsync();
            return result;
        });
    }

    private async Task<ApiResponse<KioskCheckOutResponse>> CheckOutCoreAsync(KioskCheckOutRequest request, string commandId)
    {
        if (request.StationId == Guid.Empty || string.IsNullOrWhiteSpace(request.Payload))
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Dữ liệu xác thực không hợp lệ.");

        PickupDelegation? delegation = null;
        var cleanPin = NormalizeAccessCode(request.Payload);
        var booking = await FindAuthorizedBookingAsync(request.StationId, request.CredentialType, request.Payload.Trim());
        if (booking == null && string.Equals(request.CredentialType, "ACCESS_CODE", StringComparison.OrdinalIgnoreCase)
            && cleanPin.Length == 8 && cleanPin.All(c => c >= '0' && c <= '9'))
        {
            var hash = OnlineTicket.HashPin(cleanPin);
            var grants = await _context.PickupDelegations.Include(x => x.Booking).ThenInclude(b => b.Locker)
                .Include(x => x.Booking).ThenInclude(b => b.Payments)
                .Include(x => x.Booking).ThenInclude(b => b.AccessCredential)
                .Where(x => x.Booking.StationId == request.StationId && x.Booking.Status == BookingStatus.STORED
                    && x.PinHash == hash && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow)
                .Take(2).ToListAsync();
            var ownerCollision = await _context.AccessCredentials.AnyAsync(x => x.Booking.StationId == request.StationId && x.IsActive && x.RevokedAt == null && x.AccessCodeHash == hash);
            if (!ownerCollision && grants.Count == 1 && grants[0].Booking.AccessCredential is { IsActive: true, RevokedAt: null }) { delegation = grants[0]; booking = delegation.Booking; }
        }

        if (booking == null && string.Equals(request.CredentialType, "QR", StringComparison.OrdinalIgnoreCase) && request.SessionToken?.Length == 64)
        {
            var sessionHash = FeeSessionHash(request.CredentialType, request.Payload, request.SessionToken);
            booking = await _context.Bookings.Include(b => b.AccessCredential).Include(b => b.Locker).Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.StationId == request.StationId && b.Status == BookingStatus.STORED
                    && b.KioskSessionHash == sessionHash && b.KioskSessionExpiresAt > DateTime.UtcNow
                    && b.AccessCredential != null && b.AccessCredential.IsActive && b.AccessCredential.RevokedAt == null);
        }

        if (booking == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Không tìm thấy thông tin đơn đặt chỗ tương ứng.");

        if (!string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl))
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Đang chờ nhân viên duyệt ảnh. Không mở lại tủ.");
        if (booking.Status != BookingStatus.STORED)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Chỉ có thể lấy đồ với đơn đang lưu trữ.");

        if (booking.Locker == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Không tìm thấy thông tin ô tủ của đơn đặt.");

        if (booking.Locker.StationId != request.StationId || booking.Locker.Size < booking.Size
            || booking.Locker.BusinessStatus != LockerBusinessStatus.OCCUPIED)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Ô tủ không khớp trạng thái lưu trữ.");
        if (booking.Locker.DoorState != "CLOSED")
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Cửa tủ đang mở hoặc chưa xác định. Vui lòng đóng cửa trước khi xác thực lấy đồ; nếu cảm biến lỗi hãy liên hệ nhân viên.");
        if (booking.CheckedOutAt > DateTime.UtcNow.AddSeconds(-30))
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Đang chờ thiết bị phản hồi. Không gửi lại lệnh mở tủ.");

        // Check overdue
        var now = DateTime.UtcNow;
        var policy = booking.PricingPolicyId.HasValue
            ? await _context.PricingPolicies.FindAsync(booking.PricingPolicyId.Value)
            : await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
        if (policy == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Chưa có chính sách tính phí cho đơn.");
        var paidOverdue = booking.Payments.Where(p => p.Kind == PaymentKind.OVERDUE && p.Status == PaymentStatus.PAID).Sum(p => p.Amount);
        var outstanding = Math.Max(0, _pricingService.CalculateOverdueFee(booking, policy) - paidOverdue);
        if (outstanding > 0)
        {
            var feeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            booking.KioskSessionHash = FeeSessionHash(request.CredentialType, request.Payload, feeToken);
            booking.KioskSessionExpiresAt = DateTime.UtcNow.AddMinutes(15);
            await _context.SaveChangesAsync();
            return ApiResponse<KioskCheckOutResponse>.SuccessResponse(new KioskCheckOutResponse
            {
                SessionToken = feeToken,
                BookingId = booking.Id,
                BookingCode = booking.BookingCode,
                LockerId = booking.Locker.Id,
                LockerCode = booking.Locker.LockerCode,
                LockerSize = booking.Locker.Size.ToString(),
                IsOverdue = true,
                OverdueFee = outstanding,
                Message = "Đơn của bạn đã quá hạn thuê. Vui lòng thanh toán phụ phí trước khi lấy đồ."
            }, "Đơn đặt bị quá hạn.");
        }

        booking.CheckedOutAt = DateTime.UtcNow;
        var locker = booking.Locker;

        // Find device
        var iotDevice = await _context.IoTDevices
            .FirstOrDefaultAsync(d => d.Id == locker.IoTDeviceId && d.StationId == request.StationId);
        if (iotDevice == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Ô tủ chưa được ánh xạ thiết bị tại trạm.");
        if (iotDevice.ConnectivityStatus != "ONLINE" || iotDevice.LastSeenAt == null || iotDevice.LastSeenAt < DateTime.UtcNow.AddSeconds(-60))
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Thiết bị tại ô tủ chưa kết nối. Vui lòng liên hệ nhân viên.");
        var deviceCode = iotDevice.DeviceCode;
        var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        booking.KioskSessionHash = OnlineTicket.HashPin(sessionToken);
        booking.KioskSessionExpiresAt = DateTime.UtcNow.AddMinutes(15);

        await _context.SaveChangesAsync();

        // Dispatch MQTT Unlock command
        if (!await _mqttPublishService.PublishUnlockCommandAsync(deviceCode, locker.Id, locker.LockerCode, commandId))
        {
            booking.CheckedOutAt = null;
            await _context.SaveChangesAsync();
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Không gửi được lệnh mở tủ. Vui lòng thử lại hoặc liên hệ nhân viên.");
        }

        if (delegation != null)
        {
            delegation.UsedAt = DateTime.UtcNow;
            _context.AuditLogs.Add(new AuditLog { Action = "DELEGATE_PICKUP", TargetEntity = "Booking", TargetId = booking.Id.ToString(), Details = "Delegate " + delegation.Id });
            await _context.SaveChangesAsync();
        }
        // Dispatch SignalR
        try { await _notificationService.NotifyLockerUnlockedAsync(request.StationId, locker.Id, locker.LockerCode); }
        catch (Exception ex) { _logger.LogWarning("Unlock notification failed ({ErrorType}); operation remains pending sensor confirmation.", ex.GetType().Name); }

        return ApiResponse<KioskCheckOutResponse>.SuccessResponse(new KioskCheckOutResponse
        {
            SessionToken = sessionToken,
            BookingId = booking.Id,
            BookingCode = booking.BookingCode,
            LockerId = locker.Id,
            LockerCode = locker.LockerCode,
            LockerSize = locker.Size.ToString(),
            DoorState = locker.DoorState,
            IsOverdue = false,
            Message = $"Mở khóa thành công! Đã gửi lệnh mở ô tủ {locker.LockerCode}. Vui lòng lấy toàn bộ hành lý và đóng chặt cửa."
        }, "Check-out thành công");
    }

    public Task<ApiResponse<bool>> ManualConfirmAsync(KioskManualConfirmRequest request) =>
        _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (_context.Database.IsRelational() && _context is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            var result = await ManualConfirmCoreAsync(request);
            if (result.Success && transaction != null) await transaction.CommitAsync();
            return result;
        });

    private async Task<ApiResponse<bool>> ManualConfirmCoreAsync(KioskManualConfirmRequest request)
    {
        if (string.IsNullOrEmpty(request.SessionToken) || request.SessionToken.Length != 64)
            return ApiResponse<bool>.ErrorResponse("Phiên kiosk không hợp lệ.");
        var sessionHash = OnlineTicket.HashPin(request.SessionToken);
        var booking = await _context.Bookings.Include(b => b.Locker).FirstOrDefaultAsync(b => b.Id == request.BookingId
            && b.StationId == request.StationId && b.LockerId == request.LockerId && b.KioskSessionHash == sessionHash
            && b.KioskSessionExpiresAt > DateTime.UtcNow);
        if (booking == null || booking.Status != BookingStatus.STORED || booking.CheckedOutAt == null
            || booking.CheckedOutAt > DateTime.UtcNow.AddSeconds(-30))
            return ApiResponse<bool>.ErrorResponse("Yêu cầu không hợp lệ hoặc chưa đến thời gian báo lỗi cảm biến.");
        if (request.Notes?.Length > 500) return ApiResponse<bool>.ErrorResponse("Ghi chú tối đa 500 ký tự.");
        if (!SupportInput.IsJpeg(request.PhotoBase64, 2_000_000))
            return ApiResponse<bool>.ErrorResponse("Cần ảnh JPEG bằng chứng, tối đa 2 MB.");
        byte[] photo;
        try { photo = Convert.FromBase64String(request.PhotoBase64!.Split(',')[1]); }
        catch (FormatException) { return ApiResponse<bool>.ErrorResponse("Ảnh không hợp lệ."); }
        if (photo.Length < 4 || photo.Length > 2_000_000 || photo[0] != 0xff || photo[1] != 0xd8
            || photo[^2] != 0xff || photo[^1] != 0xd9)
            return ApiResponse<bool>.ErrorResponse("Ảnh JPEG không hợp lệ.");
        if (!string.IsNullOrEmpty(booking.ManualConfirmPhotoUrl))
            return ApiResponse<bool>.SuccessResponse(true, "Yêu cầu đã được gửi, đang chờ nhân viên duyệt.");
        var name = Guid.NewGuid().ToString("N") + ".jpg";
        var folder = Path.Combine(AppContext.BaseDirectory, "App_Data", "manual-confirm");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, name), photo);
        booking.ManualConfirmPhotoUrl = name;
        _context.SecurityIncidents.Add(new SecurityIncident
        {
            Id = Guid.NewGuid(), IncidentCode = "MC-" + Guid.NewGuid().ToString("N")[..12],
            StationId = booking.StationId, LockerId = request.LockerId, BookingId = booking.Id,
            ReportedByUserId = booking.UserId, Type = IncidentType.DOOR_JAMMED,
            Severity = "HIGH", Status = IncidentStatus.OPEN,
            Description = "UC-S08: Khách gửi ảnh báo lỗi cảm biến. Cần nhân viên duyệt trước khi đóng đơn.",
            CreatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync();
        try { await _notificationService.NotifyOpsNotificationsChangedAsync(); } catch { }
        return ApiResponse<bool>.SuccessResponse(true, "Đã gửi ảnh. Vui lòng chờ nhân viên xác nhận.");
    }

    public async Task<ApiResponse<KioskStationStatusResponse>> GetStationStatusAsync(Guid stationId)
    {
        var station = await _context.Stations
            .Include(s => s.Lockers)
            .FirstOrDefaultAsync(s => s.Id == stationId);

        if (station == null)
            return ApiResponse<KioskStationStatusResponse>.ErrorResponse("Không tìm thấy trạm.");

        var devices = await _context.IoTDevices.Where(d => d.StationId == stationId)
            .Select(d => new { d.Id, d.ConnectivityStatus, d.LastSeenAt }).ToListAsync();
        var cutoff = DateTime.UtcNow.AddSeconds(-60);
        var onlineCount = devices.Count(d => d.ConnectivityStatus == "ONLINE" && d.LastSeenAt >= cutoff);
        var connectivity = devices.Count == 0 || onlineCount == 0 ? "OFFLINE"
            : onlineCount == devices.Count ? "ONLINE" : "DEGRADED";

        var response = new KioskStationStatusResponse
        {
            StationId = station.Id,
            Reservations = await StationReservationCounts.ReadAsync(_context, stationId),
            StationName = station.Name,
            StationAddress = station.Address,
            ConnectivityStatus = connectivity,
            Lockers = station.Lockers.Where(l => devices.Any(d => d.Id == l.IoTDeviceId)).Select(l => new KioskLockerItemDto
            {
                LockerId = l.Id,
                LockerCode = l.LockerCode,
                Size = l.Size.ToString(),
                BusinessStatus = l.BusinessStatus.ToString(),
                HealthStatus = l.HealthStatus.ToString(),
                DoorState = l.DoorState,
                LastDoorEventAt = l.LastDoorEventAt,
                ConnectivityStatus = devices.Any(d => d.Id == l.IoTDeviceId && d.ConnectivityStatus == "ONLINE" && d.LastSeenAt >= cutoff) ? "ONLINE" : "OFFLINE"
            }).OrderBy(l => l.LockerCode).ToList()
        };

        return ApiResponse<KioskStationStatusResponse>.SuccessResponse(response);
    }

    private class ParsedQr
    {
        public Guid? BookingId { get; set; }
        public string? BookingCode { get; set; }
        public Guid? StationId { get; set; }
        public string? AccessCode { get; set; }
        public string? Nonce { get; set; }
    }

    private ParsedQr? ParseQrPayload(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        try
        {
            if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                return new ParsedQr
                {
                    BookingId = root.TryGetProperty("bookingId", out var bId) && bId.TryGetGuid(out var gid) ? gid : null,
                    BookingCode = root.TryGetProperty("bookingCode", out var bCode) ? bCode.GetString() : null,
                    StationId = root.TryGetProperty("stationId", out var sId) && sId.TryGetGuid(out var sid) ? sid : null,
                    AccessCode = root.TryGetProperty("accessCode", out var ac) ? ac.GetString() : null,
                    Nonce = root.TryGetProperty("nonce", out var n) ? n.GetString() : null
                };
            }
            var bytes = Convert.FromBase64String(trimmed);
            var json = System.Text.Encoding.UTF8.GetString(bytes);
            return ParseQrPayload(json);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ApiResponse<KioskOverduePaymentResponse>> CreateOverduePaymentAsync(KioskOverduePaymentRequest request)
    {
        if (!request.BookingId.HasValue || !request.StationId.HasValue
            || request.SessionToken?.Length != 64 || string.IsNullOrWhiteSpace(request.Payload))
            return ApiResponse<KioskOverduePaymentResponse>.ErrorResponse("Vui lòng xác thực QR/PIN tại Kiosk để nhận phiên thanh toán. Mã đơn không thay thế quyền truy cập.");
        var payment = await PayOverdueAsync(new KioskFeePaymentRequest {
            BookingId = request.BookingId.Value, StationId = request.StationId.Value,
            CredentialType = request.CredentialType, Payload = request.Payload, SessionToken = request.SessionToken
        });
        if (!payment.Success || payment.Data == null)
            return ApiResponse<KioskOverduePaymentResponse>.ErrorResponse(payment.Message ?? "Không thể tạo thanh toán phụ phí.");
        var booking = await _context.Bookings.Include(b => b.PricingPolicy).FirstOrDefaultAsync(b => b.Id == request.BookingId.Value);
        if (booking == null) return ApiResponse<KioskOverduePaymentResponse>.ErrorResponse("Không tìm thấy đơn.");
        var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
        if (policy == null) return ApiResponse<KioskOverduePaymentResponse>.ErrorResponse("Không có chính sách phụ phí hợp lệ.");
        var data = payment.Data;
        return ApiResponse<KioskOverduePaymentResponse>.SuccessResponse(new() {
            BookingId = data.BookingId, BookingCode = data.BookingCode,
            OverdueHours = (int)Math.Max(0, Math.Ceiling(((DateTime.UtcNow - booking.EndAt).TotalMinutes - policy.GracePeriodMinutes) / 60)),
            OverdueFeePerHour = policy.OverdueFeePerHour, Amount = data.Amount,
            PaymentUrl = data.PaymentUrl, PaymentExpiresAt = data.PaymentExpiresAt,
            QrCode = data.QrCode, AccountNumber = data.AccountNumber, AccountName = data.AccountName,
            Bin = data.Bin, OrderCode = data.OrderCode
        });
    }

    public Task<ApiResponse<bool>> ConfirmOverduePaymentDemoAsync(KioskOverduePaymentRequest request) =>
        Task.FromResult(ApiResponse<bool>.ErrorResponse("Không hỗ trợ xác nhận thanh toán giả. Trạng thái chỉ được cập nhật qua đối soát PayOS thật."));

    /// <summary>
    /// UC-T13: Lấy hành lý ở chế độ ngoại tuyến khi mất Internet (Offline Mode)
    /// </summary>
    public async Task<ApiResponse<KioskCheckOutResponse>> OfflineCheckOutAsync(KioskCheckOutRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Payload))
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Mã vé ngoại tuyến không hợp lệ.");

        if (_offlineTicketService == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Dịch vụ xác thực vé ngoại tuyến không khả dụng.");

        var (isValid, ticket, error) = _offlineTicketService.VerifyHmacToken(request.Payload.Trim());
        if (!isValid || ticket == null)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse(error ?? "Chữ ký mật mã HMAC-SHA256 của vé ngoại tuyến không hợp lệ.");

        if (request.StationId != Guid.Empty && ticket.StationId != request.StationId)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Vé mở khóa ngoại tuyến này thuộc về trạm khác.");

        if (ticket.ExpiresAt < DateTime.UtcNow)
            return ApiResponse<KioskCheckOutResponse>.ErrorResponse("Vé mở khóa ngoại tuyến đã hết hạn hiệu lực.");

        // Phát lệnh mở chốt Solenoid trực tiếp qua MQTT cục bộ
        if (ticket.LockerId.HasValue && !string.IsNullOrEmpty(ticket.LockerCode))
        {
            var device = await _context.IoTDevices.FirstOrDefaultAsync(d => d.StationId == ticket.StationId);
            var deviceCode = device?.DeviceCode ?? "SIM-MQTT-001";
            await _mqttPublishService.PublishUnlockCommandAsync(deviceCode, ticket.LockerId.Value, ticket.LockerCode);
        }

        // Cập nhật trạng thái booking và hộc tủ nếu có thể
        try
        {
            var booking = await _context.Bookings.Include(b => b.Locker).FirstOrDefaultAsync(b => b.Id == ticket.BookingId);
            if (booking != null)
            {
                booking.Status = BookingStatus.COMPLETED;
                booking.CheckedOutAt = DateTime.UtcNow;
                if (booking.Locker != null)
                {
                    booking.Locker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
                    booking.Locker.UpdatedAt = DateTime.UtcNow;
                }
                await _context.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể cập nhật CSDL trong chế độ offline (sẽ đồng bộ sau).");
        }

        return ApiResponse<KioskCheckOutResponse>.SuccessResponse(new KioskCheckOutResponse
        {
            BookingId = ticket.BookingId,
            BookingCode = ticket.BookingCode,
            LockerId = ticket.LockerId,
            LockerCode = ticket.LockerCode,
            LockerSize = ticket.LockerSize,
            DoorState = "OPEN",
            IsOverdue = false,
            OverdueFee = 0,
            Message = $"[XÁC THỰC NGOẠI TUYẾN THÀNH CÔNG] Chữ ký số HMAC-SHA256 hợp lệ. Ô tủ {ticket.LockerCode} (Size {ticket.LockerSize}) đã mở chốt cơ học."
        });
    }
}
