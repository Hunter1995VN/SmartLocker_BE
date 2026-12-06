namespace Infrastructure.Services;

using System.Collections.Concurrent;
using Application.DTOs.Booking;
using Application.DTOs.Common;
using Application.DTOs.Payment;
using Application.DTOs.Refund;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

public class BookingService : IBookingService
{
    private const string DefaultFrontendBaseUrl = "https://www.smartlocker.id.vn";
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> _bookingLocks = new();
    private readonly ISmartLockerDbContext _context;
    private readonly IPricingService _pricingService;
    private readonly IPaymentGatewayService _paymentGateway;
    private readonly IPaymentService _paymentService;
    private readonly IOfflineTicketService _offlineTicketService;
    private readonly IAccessPinProtector? _pinProtector;
    private readonly IPromotionVoucherService? _promotionService;
    private readonly IUserAlertService? _userAlertService;
    private readonly ILockerNotificationService? _notifications;
    private readonly ILogger<BookingService> _logger;
    private readonly string _frontendBaseUrl;

    public BookingService(
        ISmartLockerDbContext context,
        IPricingService pricingService,
        IPaymentGatewayService paymentGateway,
        IPaymentService paymentService,
        IOfflineTicketService offlineTicketService,
        ILogger<BookingService> logger,
        IPromotionVoucherService? promotionService = null,
        IAccessPinProtector? pinProtector = null,
        IUserAlertService? userAlertService = null,
        ILockerNotificationService? notifications = null,
        IConfiguration? configuration = null)
    {
        _context = context;
        _pricingService = pricingService;
        _paymentGateway = paymentGateway;
        _paymentService = paymentService;
        _offlineTicketService = offlineTicketService;
        _logger = logger;
        _promotionService = promotionService;
        _pinProtector = pinProtector;
        _userAlertService = userAlertService;
        _notifications = notifications;

        var configuredBase = configuration?["PayOS:FrontendBaseUrl"];
        _frontendBaseUrl = string.IsNullOrWhiteSpace(configuredBase)
            ? DefaultFrontendBaseUrl
            : configuredBase.Trim().TrimEnd('/');
    }

    /// <summary>
    /// UC-T02: Tạo booking mới (kèm kiểm tra & khấu trừ ngân sách mã Voucher nếu có) → tạo payment → trả link thanh toán PayOS
    /// </summary>
    public async Task<ApiResponse<CreateBookingResponse>> CreateBookingAsync(Guid userId, CreateBookingRequest request)
    {
        // Validate size
        if (!Enum.TryParse<LockerSize>(request.Size, true, out var lockerSize) || !Enum.IsDefined(lockerSize))
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Kích thước không hợp lệ. Chọn S, M, hoặc L.");

        if (request.StartAt >= request.EndAt)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Thời gian kết thúc phải lớn hơn thời gian bắt đầu.");

        if (request.StartAt < DateTime.UtcNow.AddMinutes(-2))
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Thời gian bắt đầu không được ở trong quá khứ. Vui lòng chọn lại giờ hiện tại hoặc trong tương lai.");

        if (request.StartAt > DateTime.UtcNow.AddDays(30).AddMinutes(5))
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Chỉ hỗ trợ đặt trước tối đa 30 ngày kể từ hôm nay.");

        var durationHours = (request.EndAt - request.StartAt).TotalHours;

        // Check user eligibility (BR-P08: OverdueDebt > 0 → blocked)
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null || user.Status != UserStatus.ACTIVE)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Tài khoản không hợp lệ hoặc chưa được kích hoạt.");
        var hasActiveOverdue = await _context.Bookings.AnyAsync(b =>
            b.UserId == userId &&
            b.Status == BookingStatus.STORED &&
            (b.IsOverdue || b.EndAt.AddMinutes(15) < DateTime.UtcNow));

        if (user.OverdueDebt > 0 || hasActiveOverdue)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Bạn có khoản nợ hoặc đơn tủ quá hạn chưa thanh toán. Vui lòng thanh toán trước khi đặt đơn mới.");

        // Check station
        var station = await _context.Stations.FirstOrDefaultAsync(s => s.Id == request.StationId);
        if (station == null || station.Status != StationStatus.ACTIVE)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Trạm không hoạt động.");

        // Validate station operating hours (GMT+7)
        var vnStartTime = TimeOnly.FromDateTime(DateTime.SpecifyKind(request.StartAt, DateTimeKind.Utc).AddHours(7));
        var is24hStation = station.OpensAt == TimeOnly.MinValue && station.ClosesAt >= new TimeOnly(23, 59);
        if (!is24hStation && station.OpensAt != station.ClosesAt)
        {
            var withinHours = station.OpensAt < station.ClosesAt
                ? (vnStartTime >= station.OpensAt && vnStartTime <= station.ClosesAt)
                : (vnStartTime >= station.OpensAt || vnStartTime <= station.ClosesAt);
            if (!withinHours)
                return ApiResponse<CreateBookingResponse>.ErrorResponse(
                    $"Giờ đến ({vnStartTime:HH:mm}) nằm ngoài giờ hoạt động của trạm ({station.OpensAt:HH:mm} - {station.ClosesAt:HH:mm}).");
        }

        // Get pricing policy
        var policy = await _pricingService.GetActivePolicyAsync(request.StationId, lockerSize);
        if (policy == null)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Không có chính sách giá phù hợp.");
        if (policy.BlockHours <= 0 || policy.PricePerBlock < 0)
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Chính sách giá chưa được cấu hình hợp lệ.");

        if (durationHours < policy.MinHours || durationHours > policy.MaxHours)
            return ApiResponse<CreateBookingResponse>.ErrorResponse($"Thời gian đặt phải từ {policy.MinHours} đến {policy.MaxHours} giờ.");

        // Transaction with UPDLOCK for slot availability (15-minute hold blocks other users)
        var strategy = _context.Database.CreateExecutionStrategy();
        var createResponse = await strategy.ExecuteAsync(async () =>
        {
            using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;
            try
            {
                // Count bookable lockers
                var now = DateTime.UtcNow;
                var totalLockers = await LockerAvailability.ReadyLockers(_context, request.StationId, now)
                    .Where(l => l.Size == lockerSize)
                    .CountAsync();

                // Count overlapping active bookings with lock (including active 15-minute PENDING_PAYMENT holds)
                var activeCount = _context.Database.IsRelational()
                    ? await _context.Bookings
                        .FromSqlRaw(@"SELECT * FROM Bookings WITH (UPDLOCK, HOLDLOCK) 
                                      WHERE StationId = {0} AND Size = {1} 
                                      AND LockerId IS NULL
                                      AND (Status = 'CONFIRMED' OR (Status = 'PENDING_PAYMENT' AND PaymentExpiresAt > {4}))
                                      AND StartAt < {2} AND EndAt > {3}",
                                      request.StationId, lockerSize.ToString(), request.EndAt, request.StartAt, now)
                        .CountAsync()
                    : await _context.Bookings
                        .CountAsync(b => b.StationId == request.StationId && b.Size == lockerSize
                            && b.LockerId == null
                            && (b.Status == BookingStatus.CONFIRMED
                                || (b.Status == BookingStatus.PENDING_PAYMENT && b.PaymentExpiresAt > now))
                            && b.StartAt < request.EndAt && b.EndAt > request.StartAt);

                if (totalLockers - activeCount <= 0)
                    return ApiResponse<CreateBookingResponse>.ErrorResponse("Không còn tủ trống cho kích thước này (tủ có thể đang được khách hàng khác giữ chỗ).");

                // Generate booking & base amount (giữ chỗ 15 phút)
                var bookingCode = "BK-" + now.ToString("yyyyMMdd") + "-" + new Random().Next(1000, 9999);
                var originalAmount = await _pricingService.CalculateBookingPriceAsync(request.StationId, lockerSize, request.StartAt, request.EndAt);
                var finalAmount = originalAmount;
                var discountAmount = 0m;
                string? appliedVoucherCode = null;
                var expiresAt = now.AddMinutes(15);

                // PayOS orderCode phải là long — dùng timestamp + random
                var orderCode = long.Parse(now.ToString("yyMMddHHmm") + new Random().Next(1000, 9999).ToString());

                var booking = new Booking
                {
                    BookingCode = bookingCode,
                    UserId = userId,
                    StationId = request.StationId,
                    PricingPolicyId = policy.Id,
                    Size = lockerSize,
                    Status = BookingStatus.PENDING_PAYMENT,
                    StartAt = request.StartAt,
                    EndAt = request.EndAt,
                    PaymentExpiresAt = expiresAt,
                    BaseAmount = originalAmount
                };
                _context.Bookings.Add(booking);

                // Áp dụng mã Voucher & kiểm soát ngân sách chiết khấu 3 tầng (nếu khách có chọn/nhập mã)
                if (!string.IsNullOrWhiteSpace(request.VoucherCode) && _promotionService != null)
                {
                    var redeemRes = await _promotionService.RedeemVoucherForBookingAsync(
                        userId,
                        booking.Id,
                        bookingCode,
                        request.StationId,
                        lockerSize.ToString(),
                        originalAmount,
                        request.VoucherCode);

                    if (!redeemRes.Success || redeemRes.Data == null)
                    {
                        if (transaction != null) await transaction.RollbackAsync();
                        return ApiResponse<CreateBookingResponse>.ErrorResponse(
                            redeemRes.Message ?? "Không thể áp dụng mã giảm giá cho đơn đặt tủ này.");
                    }

                    finalAmount = redeemRes.Data.FinalPayableAmount;
                    discountAmount = redeemRes.Data.DiscountAmount;
                    appliedVoucherCode = redeemRes.Data.Code;
                    booking.BaseAmount = finalAmount;
                }

                var payment = new Payment
                {
                    BookingId = booking.Id,
                    Kind = PaymentKind.BASE,
                    Status = PaymentStatus.PENDING,
                    Amount = finalAmount,
                    OrderCode = orderCode.ToString(),
                    ExpiresAt = expiresAt,
                    Gateway = "PAYOS"
                };
                _context.Payments.Add(payment);
                await _context.SaveChangesAsync();

                // Create PayOS payment link
                var returnUrl = $"{_frontendBaseUrl}/booking-payment?bookingId={booking.Id}";
                var cancelUrl = $"{_frontendBaseUrl}/station-booking?stationId={booking.StationId}";
                var paymentResult = await _paymentGateway.CreatePaymentLinkAsync(
                    orderCode, (int)finalAmount, $"Dat tu {bookingCode}", returnUrl, cancelUrl);

                payment.PaymentLink = paymentResult.CheckoutUrl;
                payment.GatewayTxnId = paymentResult.PaymentLinkId;
                await _context.SaveChangesAsync();

                if (transaction != null) await transaction.CommitAsync();

                return ApiResponse<CreateBookingResponse>.SuccessResponse(new CreateBookingResponse
                {
                    BookingId = booking.Id,
                    BookingCode = booking.BookingCode,
                    OriginalAmount = originalAmount,
                    DiscountAmount = discountAmount,
                    AppliedVoucherCode = appliedVoucherCode,
                    Amount = finalAmount,
                    PaymentUrl = paymentResult.CheckoutUrl,
                    PaymentExpiresAt = expiresAt,
                    QrCode = paymentResult.QrCode,
                    AccountNumber = paymentResult.AccountNumber,
                    AccountName = paymentResult.AccountName,
                    Bin = paymentResult.Bin,
                    OrderCode = orderCode
                }, appliedVoucherCode != null
                    ? $"Đặt tủ thành công (đã áp mã {appliedVoucherCode} giảm {discountAmount:N0}đ). Hệ thống sẽ giữ trạng thái đặt tủ trong vòng 15 phút, vui lòng hoàn thành thanh toán để sử dụng dịch vụ."
                    : "Hệ thống sẽ giữ trạng thái đặt tủ trong vòng 15 phút, và yêu cầu khách hàng phải hoàn thành nghiệp vụ thanh toán thì mới sử dụng được dịch vụ.");
            }
            catch (Exception ex)
            {
                if (transaction != null) await transaction.RollbackAsync();
                _logger.LogError(ex, "Error creating booking");
                return ApiResponse<CreateBookingResponse>.ErrorResponse("Lỗi hệ thống khi tạo đặt tủ.");
            }
        });

        // Gửi Notification & Gmail giữ chỗ 15 phút sau khi transaction đã commit thành công
        if (createResponse.Success && createResponse.Data != null && _userAlertService != null)
        {
            var data = createResponse.Data;
            var expiresVn = DateTime.SpecifyKind(data.PaymentExpiresAt, DateTimeKind.Utc).AddHours(7).ToString("HH:mm dd/MM/yyyy");
            await _userAlertService.NotifyUserAsync(
                userId,
                UserAlertCategory.BookingConfirm,
                "BOOKING_HOLD_15M",
                $"Giữ chỗ tủ 15 phút – Đơn {data.BookingCode}",
                $"Hệ thống sẽ giữ trạng thái đặt tủ trong vòng 15 phút (đến {expiresVn}), và yêu cầu khách hàng phải hoàn thành nghiệp vụ thanh toán ({data.Amount:N0} VNĐ) thì mới sử dụng được dịch vụ. Trạm: {station.Name} (Cỡ {lockerSize}). Trong thời gian giữ chỗ, người dùng khác không thể đặt tủ này.",
                $"15-Minute Locker Hold – #{data.BookingCode}",
                $"Your size {lockerSize} locker at {station.Name} is reserved exclusively for 15 minutes (until {expiresVn} GMT+7). Please complete payment ({data.Amount:N0} VND) to activate your booking.",
                bookingId: data.BookingId,
                deepLink: $"/booking-payment?bookingId={data.BookingId}");
        }

        return createResponse;
    }

    /// <summary>
    /// UC-T05: Xem chi tiết booking
    /// Tự động đối soát trực tiếp với PayOS nếu đơn hàng đang ở trạng thái PENDING_PAYMENT
    /// </summary>
    public async Task<ApiResponse<BookingDto>> GetBookingByIdAsync(Guid userId, Guid bookingId)
    {
        var booking = await _context.Bookings
            .Include(b => b.Station)
            .Include(b => b.Locker)
            .Include(b => b.PricingPolicy)
            .Include(b => b.Payments)
            .Include(b => b.AccessCredential)
            .FirstOrDefaultAsync(b => b.Id == bookingId);

        if (booking == null) return ApiResponse<BookingDto>.ErrorResponse("Không tìm thấy đặt tủ.");
        if (booking.UserId != userId) return ApiResponse<BookingDto>.ErrorResponse("Không có quyền truy cập.");

        // Tự động đối soát với PayOS nếu đơn hàng vẫn đang ở trạng thái PENDING_PAYMENT
        if (booking.Status == BookingStatus.PENDING_PAYMENT)
        {
            var pendingPayment = booking.Payments
                .FirstOrDefault(p => p.Status == PaymentStatus.PENDING && p.Kind == PaymentKind.BASE);

            if (pendingPayment != null && long.TryParse(pendingPayment.OrderCode, out var orderCode))
            {
                var payosStatus = await _paymentGateway.GetPaymentStatusAsync(orderCode);
                _logger.LogInformation("GetBookingByIdAsync: Checking PayOS status for booking {BookingCode}, orderCode {OrderCode}. Status: {PayOSStatus}", 
                    booking.BookingCode, orderCode, payosStatus);

                if (string.Equals(payosStatus, "PAID", StringComparison.OrdinalIgnoreCase))
                {
                    await _paymentService.SyncPaymentStatusAsync(orderCode);

                    // Reload booking đã được cập nhật thành CONFIRMED cùng AccessCredential
                    booking = await _context.Bookings
                        .Include(b => b.Station)
                        .Include(b => b.Locker)
                        .Include(b => b.PricingPolicy)
                        .Include(b => b.Payments)
                        .Include(b => b.AccessCredential)
                        .FirstOrDefaultAsync(b => b.Id == bookingId) ?? booking;
                }
            }
        }

        if (booking.Status is BookingStatus.CONFIRMED or BookingStatus.STORED
            && booking.AccessCredential is { IsActive: true, RevokedAt: null } credential
            && OnlineTicket.NeedsRotation(credential, booking.StationId, DateTime.UtcNow))
        {
            OnlineTicket.Rotate(credential, booking.StationId, DateTime.UtcNow);
            await _context.SaveChangesAsync();
        }

        var dto = MapToBookingDto(booking);

        // Calculate derived fields
        var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
        if (policy != null)
        {
            dto.HourlyRate = policy.PricePerBlock;
            dto.MaxHours = policy.MaxHours;
            dto.OverdueFeePerHour = policy.OverdueFeePerHour;
            dto.GracePeriodMinutes = policy.GracePeriodMinutes;

            var now = DateTime.UtcNow;
            var overdueLimit = booking.EndAt.AddMinutes(policy.GracePeriodMinutes);
            var isOverdue = booking.IsOverdue
                || (booking.Status == BookingStatus.STORED
                    && !LostItemCaseStore.IsReturnBookingCode(booking.BookingCode)
                    && now > overdueLimit);

            dto.IsOverdue = isOverdue;
            if (isOverdue)
            {
                dto.OverdueSince = booking.OverdueSince ?? overdueLimit;
                var overdueMinutes = ((booking.CheckedOutAt ?? now) - booking.EndAt).TotalMinutes - policy.GracePeriodMinutes;
                dto.OverdueHours = overdueMinutes > 0 ? (int)Math.Ceiling(overdueMinutes / 60.0) : 0;
                dto.CurrentOverdueFee = _pricingService.CalculateNetOverdueFee(booking, policy);
            }
        }

        if (dto.CanCancel)
        {
            if (booking.PricingPolicy == null && booking.PricingPolicyId != null)
                booking.PricingPolicy = await _context.PricingPolicies.FindAsync(booking.PricingPolicyId);
            dto.EstimatedRefundAmount = _pricingService.CalculateRefundAmount(booking);
        }

        return ApiResponse<BookingDto>.SuccessResponse(dto);
    }

    /// <summary>
    /// UC-T06: Danh sách booking của user (phân trang, filter theo status)
    /// </summary>
    public async Task<ApiResponse<PagedResult<BookingListItemDto>>> GetUserBookingsAsync(
        Guid userId, string? status, int page = 1, int pageSize = 20)
    {
        var query = _context.Bookings.Include(b => b.Station).Where(b => b.UserId == userId);

        if (!string.IsNullOrEmpty(status) && Enum.TryParse<BookingStatus>(status, true, out var parsedStatus))
        {
            query = query.Where(b => b.Status == parsedStatus);
        }

        var total = await query.CountAsync();
        var entities = await query.OrderByDescending(b => b.CreatedAt)
            .Include(b => b.Locker)
            .Include(b => b.PricingPolicy)
            .Include(b => b.AccessCredential)
            .Include(b => b.Payments)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var missingPolicyStationIds = entities
            .Where(b => b.PricingPolicy == null)
            .Select(b => b.StationId)
            .Distinct()
            .ToList();

        var activePolicies = missingPolicyStationIds.Count > 0
            ? await _context.PricingPolicies
                .Where(p => missingPolicyStationIds.Contains(p.StationId)
                         && p.EffectiveFrom <= now
                         && (p.EffectiveTo == null || p.EffectiveTo > now))
                .OrderByDescending(p => p.EffectiveFrom)
                .ToListAsync()
            : new List<PricingPolicy>();

        var items = entities.Select(b =>
        {
            var basePayment = b.Payments.FirstOrDefault(p => p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID);
            var confirmedAt = basePayment?.PaidAt ?? b.CreatedAt;
            var holdStart = b.StartAt > confirmedAt ? b.StartAt : confirmedAt;
            var holdExpiresAt = b.Status == BookingStatus.CONFIRMED ? (DateTime?)holdStart.AddMinutes(30) : null;
            var duration = Math.Max(1, Math.Round((b.EndAt - b.StartAt).TotalHours, 1));
            var isAccessOpen = b.Status == BookingStatus.STORED
                || (b.Status == BookingStatus.CONFIRMED && now >= b.StartAt);

            var policy = b.PricingPolicy
                ?? activePolicies.FirstOrDefault(p => p.StationId == b.StationId && p.Size == b.Size);
            var graceMinutes = policy?.GracePeriodMinutes ?? 15;
            var overdueLimit = b.EndAt.AddMinutes(graceMinutes);
            var isOverdue = b.IsOverdue
                || (b.Status == BookingStatus.STORED
                    && !LostItemCaseStore.IsReturnBookingCode(b.BookingCode)
                    && now > overdueLimit);

            DateTime? overdueSince = null;
            int? overdueHours = null;
            decimal? currentOverdueFee = null;
            if (isOverdue)
            {
                overdueSince = b.OverdueSince ?? overdueLimit;
                var overdueMinutes = ((b.CheckedOutAt ?? now) - b.EndAt).TotalMinutes - graceMinutes;
                overdueHours = overdueMinutes > 0 ? (int)Math.Ceiling(overdueMinutes / 60.0) : 0;
                if (policy != null)
                {
                    currentOverdueFee = _pricingService.CalculateNetOverdueFee(b, policy);
                }
            }

            return new BookingListItemDto
            {
                Id = b.Id,
                BookingCode = b.BookingCode,
                StationId = b.StationId,
                StationName = b.Station.Name,
                StationAddress = b.Station.Address,
                StationLatitude = b.Station.Latitude,
                StationLongitude = b.Station.Longitude,
                Size = b.Size.ToString(),
                Status = b.Status.ToString(),
                StartAt = b.StartAt,
                EndAt = b.EndAt,
                CheckedInAt = b.CheckedInAt,
                HoldExpiresAt = holdExpiresAt,
                DurationHours = duration,
                LockerCode = b.Locker != null ? b.Locker.LockerCode : null,
                AccessCode = isAccessOpen
                    && b.AccessCredential is { IsActive: true, RevokedAt: null }
                    ? OnlineTicket.GetDisplayPin(b.AccessCredential, _pinProtector) : null,
                BaseAmount = b.BaseAmount,
                HourlyRate = policy?.PricePerBlock,
                MaxHours = policy?.MaxHours,
                GracePeriodMinutes = policy?.GracePeriodMinutes,
                OverdueFeePerHour = policy?.OverdueFeePerHour,
                IsOverdue = isOverdue,
                OverdueSince = overdueSince,
                OverdueHours = overdueHours,
                CurrentOverdueFee = currentOverdueFee,
                CanExtend = b.Status == BookingStatus.STORED,
                CanCancel = b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED,
                CreatedAt = b.CreatedAt
            };
        }).ToList();

        return ApiResponse<PagedResult<BookingListItemDto>>.SuccessResponse(new PagedResult<BookingListItemDto>
        {
            Items = items,
            TotalCount = total,
            PageSize = pageSize,
            Page = page
        });
    }

    /// <summary>
    /// UC-T07: Gia hạn booking → tạo payment gia hạn → trả link PayOS
    /// Bảo vệ chống concurrency double-click (TC_BKO_20) bằng SemaphoreSlim lock & Idempotency check.
    /// </summary>
    public async Task<ApiResponse<CreateBookingResponse>> ExtendBookingAsync(Guid userId, Guid bookingId, ExtendBookingRequest request)
    {
        var semaphore = _bookingLocks.GetOrAdd(bookingId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();
        try
        {
            var booking = await _context.Bookings
                .Include(b => b.PricingPolicy)
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == bookingId);
            if (booking == null) return ApiResponse<CreateBookingResponse>.ErrorResponse("Không tìm thấy đặt tủ.");
            if (booking.UserId != userId) return ApiResponse<CreateBookingResponse>.ErrorResponse("Không có quyền.");
            if (booking.Status != BookingStatus.STORED) return ApiResponse<CreateBookingResponse>.ErrorResponse("Chỉ có thể gia hạn khi đang gửi đồ (trạng thái STORED).");
            if (LostItemCaseStore.IsReturnBookingCode(booking.BookingCode)) return ApiResponse<CreateBookingResponse>.ErrorResponse("Đơn trả đồ thất lạc không thể gia hạn. Vui lòng lấy đồ trước hạn hoặc liên hệ nhân viên.");
            if (request.NewEndAt <= booking.EndAt) return ApiResponse<CreateBookingResponse>.ErrorResponse("Thời gian gia hạn phải lớn hơn thời gian kết thúc hiện tại.");

            var existingPendingPayment = await _context.Payments
                .Where(p => p.BookingId == booking.Id 
                         && p.Kind == PaymentKind.EXTENSION 
                         && p.Status == PaymentStatus.PENDING)
                .OrderByDescending(p => p.CreatedAt)
                .FirstOrDefaultAsync();

            if (existingPendingPayment != null)
            {
                string? cachedQr = null;
                string? cachedAccNum = null;
                string? cachedAccName = null;
                string? cachedBin = null;
                if (!string.IsNullOrEmpty(existingPendingPayment.WebhookPayload))
                {
                    try
                    {
                        var cachedJson = System.Text.Json.JsonDocument.Parse(existingPendingPayment.WebhookPayload).RootElement;
                        if (cachedJson.TryGetProperty("QrCode", out var qrEl)) cachedQr = qrEl.GetString();
                        if (cachedJson.TryGetProperty("AccountNumber", out var anEl)) cachedAccNum = anEl.GetString();
                        if (cachedJson.TryGetProperty("AccountName", out var anmEl)) cachedAccName = anmEl.GetString();
                        if (cachedJson.TryGetProperty("Bin", out var binEl)) cachedBin = binEl.GetString();
                    }
                    catch { /* ignore malformed payload */ }
                }

                if (existingPendingPayment.CreatedAt >= DateTime.UtcNow.AddMinutes(-15)
                    && !string.IsNullOrEmpty(existingPendingPayment.PaymentLink))
                {
                    long.TryParse(existingPendingPayment.OrderCode, out var existingOrderCode);
                    _logger.LogInformation("TC_BKO_20: Reusing existing pending extension payment for booking {BookingId}, orderCode {OrderCode}", 
                        booking.Id, existingPendingPayment.OrderCode);
                    return ApiResponse<CreateBookingResponse>.SuccessResponse(new CreateBookingResponse
                    {
                        BookingId = booking.Id,
                        BookingCode = booking.BookingCode,
                        Amount = existingPendingPayment.Amount,
                        PaymentUrl = existingPendingPayment.PaymentLink,
                        PaymentExpiresAt = existingPendingPayment.ExpiresAt ?? existingPendingPayment.CreatedAt.AddMinutes(15),
                        QrCode = cachedQr,
                        AccountNumber = cachedAccNum,
                        AccountName = cachedAccName,
                        Bin = cachedBin,
                        OrderCode = existingOrderCode
                    }, "Đã có yêu cầu thanh toán gia hạn đang chờ xử lý. Đang chuyển hướng...");
                }
                else
                {
                    if (long.TryParse(existingPendingPayment.OrderCode, out var staleCode))
                    {
                        await _paymentGateway.CancelPaymentLinkAsync(staleCode, "Replaced stale extension payment");
                    }
                    existingPendingPayment.Status = PaymentStatus.EXPIRED;
                    await _context.SaveChangesAsync();
                }
            }

            var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
            if (policy == null) return ApiResponse<CreateBookingResponse>.ErrorResponse("Không có chính sách giá.");

            var totalDuration = (request.NewEndAt - booking.StartAt).TotalHours;
            if (totalDuration > policy.MaxHours)
                return ApiResponse<CreateBookingResponse>.ErrorResponse($"Tổng thời gian không được vượt quá {policy.MaxHours} giờ.");

            var amount = await _pricingService.CalculateExtensionPriceAsync(booking, request.NewEndAt);
            var isExtendOverdue = booking.IsOverdue
                || (booking.Status == BookingStatus.STORED
                    && !LostItemCaseStore.IsReturnBookingCode(booking.BookingCode)
                    && DateTime.UtcNow > booking.EndAt.AddMinutes(policy.GracePeriodMinutes));
            if (isExtendOverdue) amount += _pricingService.CalculateNetOverdueFee(booking, policy);

            var now = DateTime.UtcNow;
            var expiresAt = now.AddMinutes(15);
            var orderCode = long.Parse(now.ToString("yyMMddHHmm") + new Random().Next(1000, 9999).ToString());
            var payment = new Payment
            {
                BookingId = booking.Id,
                Kind = PaymentKind.EXTENSION,
                Status = PaymentStatus.PENDING,
                Amount = amount,
                OrderCode = orderCode.ToString(),
                ExpiresAt = expiresAt,
                CreatedAt = now,
                Gateway = "PAYOS",
                WebhookPayload = System.Text.Json.JsonSerializer.Serialize(new { NewEndAt = request.NewEndAt })
            };
            _context.Payments.Add(payment);
            await _context.SaveChangesAsync();

            var extendReturnUrl = $"{_frontendBaseUrl}/?paymentFlow=extension&bookingId={booking.Id}";
            var extendCancelUrl = $"{_frontendBaseUrl}/?paymentFlow=extension&paymentCancelled=1&bookingId={booking.Id}";
            var paymentResult = await _paymentGateway.CreatePaymentLinkAsync(
                orderCode, (int)amount, $"Gia han {booking.BookingCode}", extendReturnUrl, extendCancelUrl);

            payment.PaymentLink = paymentResult.CheckoutUrl;
            payment.GatewayTxnId = paymentResult.PaymentLinkId;
            payment.WebhookPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                NewEndAt = request.NewEndAt,
                paymentResult.QrCode,
                paymentResult.AccountNumber,
                paymentResult.AccountName,
                paymentResult.Bin
            });
            await _context.SaveChangesAsync();

            return ApiResponse<CreateBookingResponse>.SuccessResponse(new CreateBookingResponse
            {
                BookingId = booking.Id,
                BookingCode = booking.BookingCode,
                Amount = amount,
                PaymentUrl = paymentResult.CheckoutUrl,
                PaymentExpiresAt = expiresAt,
                QrCode = paymentResult.QrCode,
                AccountNumber = paymentResult.AccountNumber,
                AccountName = paymentResult.AccountName,
                Bin = paymentResult.Bin,
                OrderCode = orderCode
            }, "Tạo link thanh toán gia hạn thành công.");
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>
    /// UC-T08: Hủy booking + tính hoàn tiền theo BR-T06 + hoàn trả lượt Voucher nếu hủy trước khi sử dụng
    /// </summary>
    public async Task<ApiResponse<BookingDto>> CancelBookingAsync(Guid userId, Guid bookingId, CancelBookingRequest request)
    {
        var booking = await _context.Bookings
            .Include(b => b.Station)
            .Include(b => b.Locker)
            .Include(b => b.AccessCredential)
            .Include(b => b.PricingPolicy)
            .Include(b => b.Payments)
            .FirstOrDefaultAsync(b => b.Id == bookingId);

        if (booking == null) return ApiResponse<BookingDto>.ErrorResponse("Không tìm thấy đặt tủ.");
        if (booking.UserId != userId) return ApiResponse<BookingDto>.ErrorResponse("Bạn không có quyền thực hiện thao tác trên đơn này.");
        if (booking.Status != BookingStatus.PENDING_PAYMENT && booking.Status != BookingStatus.CONFIRMED)
            return ApiResponse<BookingDto>.ErrorResponse("Không thể hủy đặt tủ ở trạng thái hiện tại. Chỉ hủy được khi PENDING_PAYMENT hoặc CONFIRMED.");

        var wasPendingPayment = booking.Status == BookingStatus.PENDING_PAYMENT;
        var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
        var basePayment = booking.Payments.FirstOrDefault(p => p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID);
        var paidAmount = basePayment?.Amount ?? 0m;

        var now = DateTime.UtcNow;
        var todayStart = now.Date;
        var dailyCancelledCount = await _context.Bookings
            .CountAsync(b => b.UserId == userId && b.Status == BookingStatus.CANCELLED && b.UpdatedAt >= todayStart);

        decimal refundRate;
        decimal refundAmount;
        if (dailyCancelledCount >= 2)
        {
            refundRate = 0m;
            refundAmount = 0m;
        }
        else
        {
            var cutoffHours = policy?.RefundCutoffHours ?? 2;
            var hoursUntilStart = (booking.StartAt - now).TotalHours;
            if (hoursUntilStart >= cutoffHours)
                refundRate = policy?.RefundRateEarly ?? 1.00m;
            else if (hoursUntilStart > 0)
                refundRate = policy?.RefundRateLate ?? 0.50m;
            else
                refundRate = 0m;

            refundAmount = Math.Round(paidAmount * refundRate, 0);
        }

        // Tài khoản nhận tiền hoàn: nếu khách có nhập thì phải hợp lệ (báo lỗi trước khi hủy, không hủy dở dang).
        // Không nhập thì vẫn hủy được, phiếu hoàn tiền chờ khách bổ sung tài khoản.
        SavedRefundAccountDto? refundAccount = null;
        if (refundAmount > 0 && RefundCaseStore.HasAnyValue(request?.RefundDestination))
        {
            var (accountOk, accountError, account) = RefundCaseStore.Validate(request!.RefundDestination);
            if (!accountOk) return ApiResponse<BookingDto>.ErrorResponse(accountError!);
            refundAccount = account;
        }

        booking.Status = BookingStatus.CANCELLED;
        booking.CancellationReason = request?.Reason;
        booking.CancelPolicyRate = refundRate;
        booking.UpdatedAt = now;

        if (booking.AccessCredential is { IsActive: true } credential)
        {
            credential.IsActive = false;
            credential.RevokedAt = now;
            credential.RevokeReason = "Booking cancelled";
        }

        if (booking.Locker is { BusinessStatus: LockerBusinessStatus.RESERVED } reservedLocker
            && reservedLocker.HealthStatus == LockerHealthStatus.HEALTHY
            && !string.Equals(reservedLocker.DoorState, "OPEN", StringComparison.OrdinalIgnoreCase)
            && !await _context.Bookings.AnyAsync(b => b.Id != bookingId && b.LockerId == reservedLocker.Id
                && (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED)))
        {
            reservedLocker.BusinessStatus = LockerBusinessStatus.AVAILABLE;
            reservedLocker.UpdatedAt = now;
        }

        if (refundAmount > 0)
        {
            var refundPaymentId = Guid.NewGuid();
            _context.Payments.Add(new Payment
            {
                Id = refundPaymentId,
                BookingId = booking.Id,
                Kind = PaymentKind.REFUND,
                Status = PaymentStatus.PENDING,
                Amount = refundAmount,
                OrderCode = "REF-" + Guid.NewGuid().ToString("N")[..12].ToUpper(),
                CreatedAt = now,
                Gateway = "PAYOS"
            });

            RefundCaseStore.Append(_context, new RefundCaseRecord
            {
                PaymentId = refundPaymentId,
                BookingId = booking.Id,
                UserId = userId,
                Stage = refundAccount != null ? RefundStages.AwaitingApproval : RefundStages.AwaitingInfo,
                BankBin = refundAccount?.BankBin,
                BankName = refundAccount?.BankName,
                AccountNumber = refundAccount?.AccountNumber,
                AccountHolder = refundAccount?.AccountHolder
            }, userId, "TRAVELER");
            if (refundAccount != null && request!.RefundDestination!.SaveForNextTime)
                RefundCaseStore.AppendSavedAccount(_context, userId, refundAccount);
        }

        var pendingPayments = await _context.Payments
            .Where(p => p.BookingId == booking.Id && p.Status == PaymentStatus.PENDING)
            .ToListAsync();
        foreach (var p in pendingPayments)
        {
            p.Status = PaymentStatus.EXPIRED;
            if (long.TryParse(p.OrderCode, out var code))
                await _paymentGateway.CancelPaymentLinkAsync(code, "Booking cancelled");
        }

        await _context.SaveChangesAsync();

        if (_notifications != null)
        {
            try { await _notifications.NotifyUserNotificationsChangedAsync(userId); } catch { }
            if (refundAmount > 0)
            {
                try { await _notifications.NotifyOpsNotificationsChangedAsync(); } catch { }
            }
        }

        if (_promotionService != null && (wasPendingPayment || booking.CancelPolicyRate == 1.00m))
        {
            await _promotionService.ReleaseVoucherForBookingAsync(booking.Id, "Khách hàng hủy đơn đặt tủ");
        }

        if (_userAlertService != null)
        {
            var cancelledVn = DateTime.SpecifyKind(now, DateTimeKind.Utc).AddHours(7).ToString("HH:mm:ss dd/MM/yyyy");
            var stationName = booking.Station?.Name ?? "SmartLocker";
            var reasonText = string.IsNullOrWhiteSpace(request.Reason) ? "Khách hàng chủ động hủy đơn" : request.Reason.Trim();
            var refundTextVi = refundAmount > 0
                ? $"Số tiền hoàn dự kiến: {refundAmount:N0} VNĐ (tỷ lệ {refundRate * 100:0.#}%)."
                : "Không phát sinh hoàn tiền (đơn chưa thanh toán hoặc quá điều kiện hoàn).";
            var refundTextEn = refundAmount > 0
                ? $"Estimated refund: {refundAmount:N0} VND ({refundRate * 100:0.#}%)."
                : "No refund applicable.";

            await _userAlertService.NotifyUserAsync(
                userId,
                UserAlertCategory.BookingConfirm,
                "BOOKING_CANCELLED",
                $"Xác nhận hủy đơn đặt tủ – {booking.BookingCode}",
                $"Đơn đặt tủ {booking.BookingCode} (Cỡ {booking.Size}) tại {stationName} đã được hủy thành công lúc {cancelledVn} (GMT+7). Lý do: {reasonText}. {refundTextVi}",
                $"Booking Cancelled – #{booking.BookingCode}",
                $"Your booking #{booking.BookingCode} (Size {booking.Size}) at {stationName} was cancelled at {cancelledVn} (GMT+7). Reason: {reasonText}. {refundTextEn}",
                bookingId: booking.Id,
                deepLink: $"/booking-detail?bookingId={booking.Id}");
        }

        return await GetBookingByIdAsync(userId, bookingId);
    }


    public async Task<ApiResponse<CancelPreviewDto>> GetCancelPreviewAsync(Guid userId, Guid bookingId)
    {
        var booking = await _context.Bookings
            .Include(b => b.Station)
            .Include(b => b.Locker)
            .Include(b => b.AccessCredential)
            .Include(b => b.PricingPolicy)
            .Include(b => b.Payments)
            .FirstOrDefaultAsync(b => b.Id == bookingId);

        if (booking == null) return ApiResponse<CancelPreviewDto>.ErrorResponse("Không tìm thấy đơn đặt tủ.");
        if (booking.UserId != userId) return ApiResponse<CancelPreviewDto>.ErrorResponse("Bạn không có quyền thực hiện trên đơn này.");

        var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
        var basePayment = booking.Payments.FirstOrDefault(p => p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID);
        var paidAmount = basePayment?.Amount ?? 0m;

        var now = DateTime.UtcNow;
        var todayStart = now.Date;
        var dailyCancelledCount = await _context.Bookings
            .CountAsync(b => b.UserId == userId && b.Status == BookingStatus.CANCELLED && b.UpdatedAt >= todayStart);

        decimal refundRate;
        decimal refundAmount;
        string policyTier;
        string policyDesc;

        if (dailyCancelledCount >= 2)
        {
            refundRate = 0m;
            refundAmount = 0m;
            policyTier = "DAILY_LIMIT_EXCEEDED";
            policyDesc = $"Bạn đã thực hiện {dailyCancelledCount} lần hủy trong ngày hôm nay. Theo quy định chống lạm dụng vị trí tủ, từ lần hủy thứ 3 trong ngày mức hoàn tiền là 0%.";
        }
        else
        {
            var cutoffHours = policy?.RefundCutoffHours ?? 2;
            var hoursUntilStart = (booking.StartAt - now).TotalHours;

            if (hoursUntilStart >= cutoffHours)
            {
                refundRate = policy?.RefundRateEarly ?? 1.00m;
                policyTier = "EARLY";
                policyDesc = $"Hủy trước giờ nhận tủ trên {cutoffHours} tiếng: Hoàn lại {(refundRate * 100):0.#}% số tiền đã thanh toán.";
            }
            else if (hoursUntilStart > 0)
            {
                refundRate = policy?.RefundRateLate ?? 0.50m;
                policyTier = "LATE";
                policyDesc = $"Hủy sát giờ nhận tủ (dưới {cutoffHours} tiếng): Hoàn lại {(refundRate * 100):0.#}% số tiền đã thanh toán.";
            }
            else
            {
                refundRate = 0m;
                policyTier = "AFTER_START";
                policyDesc = "Đã quá thời gian bắt đầu sử dụng tủ: Không hỗ trợ hoàn tiền.";
            }

            refundAmount = Math.Round(paidAmount * refundRate, 0);
        }

        var preview = new CancelPreviewDto
        {
            BookingId = booking.Id,
            BookingCode = booking.BookingCode,
            StationName = booking.Station?.Name ?? "Trạm tủ",
            StartAt = booking.StartAt,
            Status = booking.Status.ToString(),
            CanCancel = booking.Status is BookingStatus.PENDING_PAYMENT or BookingStatus.CONFIRMED,
            PaidAmount = paidAmount,
            RefundRate = refundRate,
            RefundAmount = refundAmount,
            PolicyTier = policyTier,
            PolicyDescription = policyDesc,
            DailyCancellationCount = dailyCancelledCount,
            IsDailyLimitExceeded = dailyCancelledCount >= 2
        };

        return ApiResponse<CancelPreviewDto>.SuccessResponse(preview);
    }

    public Task<ApiResponse<BookingDto>> SimulateOverdueAsync(Guid userId, Guid bookingId, int hoursOverdue = 2) =>
        Task.FromResult(ApiResponse<BookingDto>.ErrorResponse("Không hỗ trợ thay đổi thời gian giả trên đơn thật. Phụ phí được tính từ thời gian sử dụng và thanh toán đã xác minh."));
    /// <summary>
    /// UC-T09: Thanh toán phụ phí quá hạn
    /// Bảo vệ chống concurrency double-click (TC_BKO_20) bằng SemaphoreSlim lock & Idempotency check.
    /// </summary>
    public async Task<ApiResponse<CreateBookingResponse>> PayOverdueFeeAsync(Guid userId, Guid bookingId)
    {
        var semaphore = _bookingLocks.GetOrAdd(bookingId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();
        try
        {
            var booking = await _context.Bookings
                .Include(b => b.PricingPolicy)
                .Include(b => b.Payments)
                .FirstOrDefaultAsync(b => b.Id == bookingId);
            if (booking == null || booking.UserId != userId)
                return ApiResponse<CreateBookingResponse>.ErrorResponse("Không tìm thấy đơn hoặc không có quyền.");
            if (booking.Status != BookingStatus.STORED)
                return ApiResponse<CreateBookingResponse>.ErrorResponse("Chỉ thanh toán phụ phí khi đơn đang lưu trữ.");
            var policy = booking.PricingPolicy ?? await _pricingService.GetActivePolicyAsync(booking.StationId, booking.Size);
            if (policy == null) return ApiResponse<CreateBookingResponse>.ErrorResponse("Không có chính sách giá.");
            var pending = await _context.Payments.Where(p => p.BookingId == bookingId && p.Kind == PaymentKind.OVERDUE && p.Status == PaymentStatus.PENDING)
                .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync();
            if (pending != null && long.TryParse(pending.OrderCode, out var pendingCode))
            {
                await _paymentService.SyncPaymentStatusAsync(pendingCode);
                booking = await _context.Bookings
                    .Include(b => b.PricingPolicy)
                    .Include(b => b.Payments)
                    .FirstOrDefaultAsync(b => b.Id == bookingId) ?? booking;
            }
            var amount = _pricingService.CalculateNetOverdueFee(booking, policy);
            if (amount <= 0) return ApiResponse<CreateBookingResponse>.ErrorResponse("Không còn phụ phí cần thanh toán. Vui lòng xác thực lại để lấy đồ.");
            if (amount != decimal.Truncate(amount) || amount > int.MaxValue)
                return ApiResponse<CreateBookingResponse>.ErrorResponse("Số tiền không phù hợp định dạng VND của cổng thanh toán.");
            if (pending?.Status == PaymentStatus.PENDING)
            {
                string? cachedQr = null;
                string? cachedAccNum = null;
                string? cachedAccName = null;
                string? cachedBin = null;
                if (!string.IsNullOrEmpty(pending.WebhookPayload))
                {
                    try
                    {
                        using var document = System.Text.Json.JsonDocument.Parse(pending.WebhookPayload);
                        var cachedJson = document.RootElement;
                        if (cachedJson.TryGetProperty("QrCode", out var qrEl)) cachedQr = qrEl.GetString();
                        if (cachedJson.TryGetProperty("AccountNumber", out var anEl)) cachedAccNum = anEl.GetString();
                        if (cachedJson.TryGetProperty("AccountName", out var anmEl)) cachedAccName = anmEl.GetString();
                        if (cachedJson.TryGetProperty("Bin", out var binEl)) cachedBin = binEl.GetString();
                    }
                    catch { /* ignore malformed payload */ }
                }

                if (pending.Amount == amount
                    && (pending.ExpiresAt ?? pending.CreatedAt.AddMinutes(15)) > DateTime.UtcNow
                    && !string.IsNullOrEmpty(pending.PaymentLink)
                    && long.TryParse(pending.OrderCode, out var existingOrderCode))
                    return ApiResponse<CreateBookingResponse>.SuccessResponse(new() {
                        BookingId = booking.Id, BookingCode = booking.BookingCode, Amount = amount,
                        PaymentUrl = pending.PaymentLink, OrderCode = existingOrderCode,
                        PaymentExpiresAt = pending.ExpiresAt ?? pending.CreatedAt.AddMinutes(15),
                        QrCode = cachedQr,
                        AccountNumber = cachedAccNum,
                        AccountName = cachedAccName,
                        Bin = cachedBin
                    }, "Tiếp tục giao dịch phụ phí đang chờ.");
                // A legacy row without gateway details never exposed a checkout link to the customer.
                if ((!string.IsNullOrEmpty(pending.PaymentLink) || !string.IsNullOrEmpty(pending.GatewayTxnId))
                    && (!long.TryParse(pending.OrderCode, out var oldCode)
                        || !await _paymentGateway.CancelPaymentLinkAsync(oldCode, "Overdue amount updated")))
                    return ApiResponse<CreateBookingResponse>.ErrorResponse("Chưa thay thế được giao dịch cũ. Vui lòng kiểm tra lại thanh toán trước khi tiếp tục.");
                pending.Status = PaymentStatus.EXPIRED;
                await _context.SaveChangesAsync();
            }
            var now = DateTime.UtcNow;
            var orderCode = long.Parse(now.ToString("yyMMddHHmm") + System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000, 10000));
            var payment = new Payment { BookingId = bookingId, Kind = PaymentKind.OVERDUE, Status = PaymentStatus.PENDING,
                Amount = amount, OrderCode = orderCode.ToString(), Gateway = "PAYOS", ExpiresAt = now.AddMinutes(15) };
            var overdueReturnUrl = $"{_frontendBaseUrl}/?paymentFlow=overdue&bookingId={booking.Id}";
            var overdueCancelUrl = $"{_frontendBaseUrl}/?paymentFlow=overdue&paymentCancelled=1&bookingId={booking.Id}";
            var link = await _paymentGateway.CreatePaymentLinkAsync(orderCode, (int)amount, $"Qua han {booking.BookingCode}", overdueReturnUrl, overdueCancelUrl);
            payment.PaymentLink = link.CheckoutUrl; payment.GatewayTxnId = link.PaymentLinkId;
            payment.WebhookPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                link.QrCode,
                link.AccountNumber,
                link.AccountName,
                link.Bin
            });
            _context.Payments.Add(payment);
            await _context.SaveChangesAsync();
            return ApiResponse<CreateBookingResponse>.SuccessResponse(new() {
                BookingId = bookingId, BookingCode = booking.BookingCode, Amount = amount, OrderCode = orderCode,
                PaymentUrl = link.CheckoutUrl, PaymentExpiresAt = payment.ExpiresAt!.Value, QrCode = link.QrCode,
                AccountNumber = link.AccountNumber, AccountName = link.AccountName, Bin = link.Bin
            }, "Đã tạo giao dịch phụ phí. Chỉ mở tủ sau khi máy chủ xác minh thanh toán.");
        }
        catch (Exception ex)
        {
            _logger.LogError("Overdue payment creation failed ({ErrorType}) for {BookingId}", ex.GetType().Name, bookingId);
            return ApiResponse<CreateBookingResponse>.ErrorResponse("Chưa tạo được giao dịch phụ phí. Vui lòng thử lại hoặc liên hệ nhân viên.");
        }
        finally { semaphore.Release(); }
    }
    /// <summary>
    /// UC-T04 / Check-in: Khách đến trạm mở tủ nhận chỗ.
    /// </summary>
    public async Task<ApiResponse<BookingDto>> CheckInBookingAsync(Guid userId, Guid bookingId)
    {
        if (!await _context.Bookings.AnyAsync(b => b.Id == bookingId && b.UserId == userId))
            return ApiResponse<BookingDto>.ErrorResponse("Không tìm thấy đơn hoặc bạn không có quyền truy cập.");
        return ApiResponse<BookingDto>.ErrorResponse("Vui lòng xác thực vé tại Kiosk. Chỉ sự kiện mở rồi đóng cửa thật mới xác nhận gửi đồ.");
    }

    /// <summary>
    /// Check-out: Khách mở tủ lấy đồ và hoàn tất lưu trữ
    /// </summary>
    public async Task<ApiResponse<BookingDto>> CheckOutBookingAsync(Guid userId, Guid bookingId)
    {
        if (!await _context.Bookings.AnyAsync(b => b.Id == bookingId && b.UserId == userId))
            return ApiResponse<BookingDto>.ErrorResponse("Không tìm thấy đơn hoặc bạn không có quyền truy cập.");
        return ApiResponse<BookingDto>.ErrorResponse("Vui lòng xác thực vé tại Kiosk, thanh toán phụ phí nếu có và đóng cửa tủ để hoàn tất lấy đồ.");
    }

    private BookingDto MapToBookingDto(Booking booking)
    {
        var basePayment = booking.Payments.FirstOrDefault(p => p.Kind == PaymentKind.BASE && p.Status == PaymentStatus.PAID);
        var confirmedAt = basePayment?.PaidAt ?? booking.CreatedAt;
        var holdStart = booking.StartAt > confirmedAt ? booking.StartAt : confirmedAt;
        var holdExpiresAt = booking.Status == BookingStatus.CONFIRMED ? (DateTime?)holdStart.AddMinutes(30) : null;
        var duration = Math.Max(1, Math.Round((booking.EndAt - booking.StartAt).TotalHours, 1));

        string? pin = null;
        string? hmacToken = null;
        DateTime? offlineExpiresAt = null;
        bool isOfflineReady = false;

        var isAccessOpen = booking.Status == BookingStatus.STORED
            || (booking.Status == BookingStatus.CONFIRMED && DateTime.UtcNow >= booking.StartAt);
        var ticketVisible = isAccessOpen
            && booking.AccessCredential is { IsActive: true, RevokedAt: null };
        if (ticketVisible)
        {
            pin = OnlineTicket.GetDisplayPin(booking.AccessCredential, _pinProtector);
            offlineExpiresAt = booking.AccessCredential.OfflineExpiresAt ?? booking.EndAt.AddHours(24);

            if (!string.IsNullOrWhiteSpace(booking.AccessCredential.OfflinePayload) && booking.AccessCredential.OfflinePayload.Contains('.'))
            {
                hmacToken = booking.AccessCredential.OfflinePayload;
                isOfflineReady = true;
            }
            else if (!string.IsNullOrWhiteSpace(booking.AccessCredential.QrPayload) && booking.AccessCredential.QrPayload.Contains('.'))
            {
                hmacToken = booking.AccessCredential.QrPayload;
                isOfflineReady = true;
            }
        }

        return new()
        {
            Id = booking.Id,
            BookingCode = booking.BookingCode,
            UserId = booking.UserId,
            StationId = booking.StationId,
            StationName = booking.Station?.Name ?? string.Empty,
            StationAddress = booking.Station?.Address ?? string.Empty,
            StationLatitude = booking.Station?.Latitude,
            StationLongitude = booking.Station?.Longitude,
            LockerCode = booking.Locker?.LockerCode,
            HourlyRate = booking.PricingPolicy?.PricePerBlock,
            MaxHours = booking.PricingPolicy?.MaxHours,
            OverdueFeePerHour = booking.PricingPolicy?.OverdueFeePerHour,
            GracePeriodMinutes = booking.PricingPolicy?.GracePeriodMinutes,
            AccessCode = pin,
            QrPayload = ticketVisible ? booking.AccessCredential?.QrPayload : null,
            OfflineHmacToken = hmacToken,
            OfflineExpiresAt = offlineExpiresAt,
            IsOfflineReady = isOfflineReady,
            Size = booking.Size.ToString(),
            Status = booking.Status.ToString(),
            StartAt = booking.StartAt,
            EndAt = booking.EndAt,
            CheckedInAt = booking.CheckedInAt,
            CheckedOutAt = booking.CheckedOutAt,
            HoldExpiresAt = holdExpiresAt,
            DurationHours = duration,
            BaseAmount = booking.BaseAmount,
            IsOverdue = booking.IsOverdue,
            OverdueSince = booking.OverdueSince,
            ExtensionCount = booking.ExtensionCount,
            CancellationReason = booking.CancellationReason,
            CancelPolicyRate = booking.CancelPolicyRate,
            CreatedAt = booking.CreatedAt,
            Payments = booking.Payments.Select(p => new PaymentDto
            {
                Id = p.Id,
                BookingId = p.BookingId,
                Amount = p.Amount,
                Status = p.Status.ToString(),
                Kind = p.Kind.ToString(),
                Currency = p.Currency,
                OrderCode = p.OrderCode,
                Gateway = p.Gateway,
                PaymentLink = p.PaymentLink,
                PaidAt = p.PaidAt,
                RefundAmount = p.RefundAmount,
                RefundedAt = p.RefundedAt,
                CreatedAt = p.CreatedAt
            }).ToList(),
            CanExtend = booking.Status == BookingStatus.STORED,
            CanCancel = booking.Status == BookingStatus.PENDING_PAYMENT || booking.Status == BookingStatus.CONFIRMED
        };
    }
}
