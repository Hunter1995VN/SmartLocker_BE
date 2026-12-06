namespace Infrastructure.Services;

using Application.DTOs.Common;
using Application.DTOs.Payment;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PayOS.Models.Webhooks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public class PaymentService : IPaymentService
{
    private readonly ISmartLockerDbContext _context;
    private readonly IPaymentGatewayService _paymentGateway;
    private readonly IOfflineTicketService _offlineTicketService;
    private readonly IAccessPinProtector _pinProtector;
    private readonly ILogger<PaymentService> _logger;
    private readonly IUserAlertService? _alertService;

    public PaymentService(
        ISmartLockerDbContext context,
        IPaymentGatewayService paymentGateway,
        IOfflineTicketService offlineTicketService,
        ILogger<PaymentService> logger,
        IAccessPinProtector pinProtector,
        IUserAlertService? alertService = null)
    {
        _context = context;
        _paymentGateway = paymentGateway;
        _offlineTicketService = offlineTicketService;
        _logger = logger;
        _pinProtector = pinProtector;
        _alertService = alertService;
    }

    public async Task<ApiResponse<PaymentResultDto>> ProcessPayOSWebhookAsync(object webhookData)
    {
        try
        {
            Webhook? webhook = webhookData as Webhook;
            if (webhook == null)
                return ApiResponse<PaymentResultDto>.ErrorResponse("Dữ liệu webhook không hợp lệ.");

            var (orderCode, isSuccess) = await _paymentGateway.VerifyWebhookAsync(webhook);

            if (orderCode == 0)
                return ApiResponse<PaymentResultDto>.ErrorResponse("Không thể xác thực webhook.");

            var payment = await _context.Payments
                .Include(p => p.Booking)
                .FirstOrDefaultAsync(p => p.OrderCode == orderCode.ToString());

            if (payment == null)
                return ApiResponse<PaymentResultDto>.ErrorResponse($"Không tìm thấy giao dịch OrderCode={orderCode}.");

            // Idempotent check
            if (payment.Status == PaymentStatus.PAID)
            {
                return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
                {
                    PaymentId = payment.Id,
                    BookingId = payment.BookingId,
                    OrderCode = payment.OrderCode,
                    Status = payment.Status.ToString(),
                    IsSuccess = true,
                    Message = "Giao dịch đã được xử lý trước đó."
                });
            }

            if (isSuccess && payment.Status == PaymentStatus.PENDING)
            {
                await ProcessSuccessfulPaymentAsync(payment);
            }
            else if (!isSuccess && payment.Status == PaymentStatus.PENDING)
            {
                payment.Status = PaymentStatus.FAILED;
                await _context.SaveChangesAsync();
            }

            return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
            {
                PaymentId = payment.Id,
                BookingId = payment.BookingId,
                BookingCode = payment.Booking.BookingCode,
                OrderCode = payment.OrderCode,
                Amount = payment.Amount,
                Status = payment.Status.ToString(),
                IsSuccess = payment.Status == PaymentStatus.PAID,
                Message = payment.Status == PaymentStatus.PAID ? "Thanh toán thành công" : "Thanh toán thất bại"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing PayOS webhook");
            return ApiResponse<PaymentResultDto>.ErrorResponse("Lỗi xử lý webhook.");
        }
    }

    public async Task<ApiResponse<PaymentResultDto>> ProcessPayOSReturnAsync(long orderCode, string status)
    {
        var payment = await _context.Payments
            .Include(p => p.Booking)
            .FirstOrDefaultAsync(p => p.OrderCode == orderCode.ToString());

        if (payment == null)
            return ApiResponse<PaymentResultDto>.ErrorResponse("Không tìm thấy giao dịch.");

        return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
        {
            PaymentId = payment.Id,
            BookingId = payment.BookingId,
            BookingCode = payment.Booking.BookingCode,
            OrderCode = payment.OrderCode,
            Amount = payment.Amount,
            Status = payment.Status.ToString(),
            IsSuccess = payment.Status == PaymentStatus.PAID,
            Message = payment.Status == PaymentStatus.PAID ? "Thanh toán thành công" : "Đang chờ xác nhận"
        });
    }

    public async Task<ApiResponse<PaymentDto>> GetPaymentByIdAsync(Guid paymentId)
    {
        var payment = await _context.Payments.FindAsync(paymentId);
        if (payment == null)
            return ApiResponse<PaymentDto>.ErrorResponse("Không tìm thấy giao dịch.");

        return ApiResponse<PaymentDto>.SuccessResponse(new PaymentDto
        {
            Id = payment.Id,
            BookingId = payment.BookingId,
            Amount = payment.Amount,
            Status = payment.Status.ToString(),
            Kind = payment.Kind.ToString(),
            Currency = payment.Currency,
            OrderCode = payment.OrderCode,
            Gateway = payment.Gateway,
            PaymentLink = payment.PaymentLink,
            PaidAt = payment.PaidAt,
            RefundAmount = payment.RefundAmount,
            RefundedAt = payment.RefundedAt,
            CreatedAt = payment.CreatedAt
        });
    }

    /// <summary>
    /// Chủ động đối soát trực tiếp với PayOS và cập nhật DB nếu đã thanh toán
    /// </summary>
    public async Task<ApiResponse<PaymentResultDto>> SyncPaymentStatusAsync(long orderCode)
    {
        var payment = await _context.Payments
            .Include(p => p.Booking)
            .FirstOrDefaultAsync(p => p.OrderCode == orderCode.ToString());

        if (payment == null)
            return ApiResponse<PaymentResultDto>.ErrorResponse($"Không tìm thấy giao dịch OrderCode={orderCode}.");

        if (payment.Status == PaymentStatus.PAID)
        {
            return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
            {
                PaymentId = payment.Id,
                BookingId = payment.BookingId,
                BookingCode = payment.Booking?.BookingCode,
                OrderCode = payment.OrderCode,
                Amount = payment.Amount,
                Status = payment.Status.ToString(),
                IsSuccess = true,
                Message = "Giao dịch đã được thanh toán thành công."
            });
        }

        // Gọi trực tiếp PayOS API để đối soát trạng thái thực tế
        var payosStatus = await _paymentGateway.GetPaymentStatusAsync(orderCode);
        _logger.LogInformation("SyncPaymentStatusAsync for OrderCode={OrderCode}: PayOS status={Status}", orderCode, payosStatus);

        if (string.Equals(payosStatus, "PAID", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessSuccessfulPaymentAsync(payment);
            await _context.SaveChangesAsync();

            return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
            {
                PaymentId = payment.Id,
                BookingId = payment.BookingId,
                BookingCode = payment.Booking?.BookingCode,
                OrderCode = payment.OrderCode,
                Amount = payment.Amount,
                Status = payment.Status.ToString(),
                IsSuccess = true,
                Message = "Xác nhận thanh toán thành công từ cổng PayOS!"
            });
        }
        else if (string.Equals(payosStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(payosStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                 (payment.ExpiresAt.HasValue && payment.ExpiresAt.Value < DateTime.UtcNow) ||
                 payment.CreatedAt < DateTime.UtcNow.AddMinutes(-30))
        {
            payment.Status = PaymentStatus.EXPIRED;
            payment.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
            {
                PaymentId = payment.Id,
                BookingId = payment.BookingId,
                BookingCode = payment.Booking?.BookingCode,
                OrderCode = payment.OrderCode,
                Amount = payment.Amount,
                Status = payment.Status.ToString(),
                IsSuccess = false,
                Message = $"Giao dịch đã hết hạn thanh toán trên cổng PayOS ({payosStatus ?? "EXPIRED"})."
            });
        }

        return ApiResponse<PaymentResultDto>.SuccessResponse(new PaymentResultDto
        {
            PaymentId = payment.Id,
            BookingId = payment.BookingId,
            BookingCode = payment.Booking?.BookingCode,
            OrderCode = payment.OrderCode,
            Amount = payment.Amount,
            Status = payment.Status.ToString(),
            IsSuccess = false,
            Message = $"Giao dịch đang ở trạng thái {payosStatus ?? "PENDING"} trên cổng PayOS."
        });
    }

    // === Private ===

    private async Task ProcessSuccessfulPaymentAsync(Payment payment)
    {
        payment.Status = PaymentStatus.PAID;
        payment.PaidAt = DateTime.UtcNow;
        payment.Gateway = "PAYOS";
        payment.WebhookReceivedAt = DateTime.UtcNow;

        string? issuedPin = null;
        DateTime? extendedNewEndAt = null;
        DateTime? extendedOldEndAt = null;

        if (payment.Kind == PaymentKind.BASE)
        {
            payment.Booking.Status = BookingStatus.CONFIRMED;

            var randomCode = RandomNumberGenerator.GetInt32(0, 100000000).ToString("D8");
            issuedPin = randomCode;
            var hashString = OnlineTicket.HashPin(randomCode);

            var offlineNonce = Guid.NewGuid().ToString("N");
            var offlineExpiresAt = payment.Booking.EndAt > DateTime.UtcNow
                ? payment.Booking.EndAt.AddHours(24)
                : DateTime.UtcNow.AddHours(24);

            var hmacToken = _offlineTicketService.GenerateHmacToken(payment.Booking, randomCode, offlineExpiresAt, offlineNonce);

            var credential = new AccessCredential
            {
                BookingId = payment.BookingId,
                AccessCodeHash = hashString,
                ProtectedAccessCode = _pinProtector.Protect(payment.BookingId, randomCode),
                OfflinePayload = hmacToken,
                OfflineNonce = offlineNonce,
                OfflineExpiresAt = offlineExpiresAt,
                IsActive = true,
                IssuedAt = DateTime.UtcNow
            };
            OnlineTicket.Rotate(credential, payment.Booking.StationId, DateTime.UtcNow);
            _context.AccessCredentials.Add(credential);

            _logger.LogInformation("Booking {Code} confirmed and access tickets issued", payment.Booking.BookingCode);
        }
        else if (payment.Kind == PaymentKind.EXTENSION)
        {
            if (!string.IsNullOrEmpty(payment.WebhookPayload))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<JsonElement>(payment.WebhookPayload);
                    if (payload.TryGetProperty("NewEndAt", out var prop))
                    {
                        var newEndAt = prop.GetDateTime();
                        extendedNewEndAt = newEndAt;
                        var oldEndAt = payment.Booking.EndAt;
                        extendedOldEndAt = oldEndAt;
                        payment.Booking.EndAt = newEndAt;
                        payment.Booking.IsOverdue = false;
                        payment.Booking.OverdueSince = null;
                        var bookingUser = await _context.Users.FirstOrDefaultAsync(u => u.Id == payment.Booking.UserId);
                        if (bookingUser != null && bookingUser.OverdueDebt > 0)
                        {
                            bookingUser.OverdueDebt = Math.Max(0, bookingUser.OverdueDebt - payment.Amount);
                            bookingUser.UpdatedAt = DateTime.UtcNow;
                        }
                        payment.Booking.ExtensionCount++;

                        _context.BookingExtensions.Add(new BookingExtension
                        {
                            BookingId = payment.BookingId,
                            PaymentId = payment.Id,
                            OldEndAt = oldEndAt,
                            NewEndAt = newEndAt,
                            ExtendedAt = DateTime.UtcNow
                        });

                        var cred = await _context.AccessCredentials
                            .FirstOrDefaultAsync(ac => ac.BookingId == payment.BookingId && ac.IsActive);
                        if (cred != null)
                        {
                            var newExpires = newEndAt.AddHours(24);
                            cred.OfflineExpiresAt = newExpires;
                            cred.QrExpiresAt = newEndAt;

                            var pin = _offlineTicketService.ExtractPinFromCredential(cred);
                            var nonce = Guid.NewGuid().ToString("N");
                            if (!string.IsNullOrEmpty(pin))
                            {
                                cred.OfflinePayload = _offlineTicketService.GenerateHmacToken(payment.Booking, pin, newExpires, nonce);
                                cred.OfflineNonce = nonce;
                            }
                            OnlineTicket.Rotate(cred, payment.Booking.StationId, DateTime.UtcNow);
                        }
                    }
                }
                catch (Exception ex) { _logger.LogError(ex, "Error parsing extension payload"); }
            }
        }
        else if (payment.Kind == PaymentKind.OVERDUE)
        {
            payment.Booking.IsOverdue = false;
            payment.Booking.OverdueSince = null;
            // Cấp cửa sổ ân hạn 15 phút kể từ thời điểm thanh toán phụ phí để khách lấy đồ mà không bị đánh dấu quá hạn lại
            if (payment.Booking.EndAt < DateTime.UtcNow.AddMinutes(15))
            {
                payment.Booking.EndAt = DateTime.UtcNow.AddMinutes(15);
            }
            payment.Booking.UpdatedAt = DateTime.UtcNow;

            var bookingUser = await _context.Users.FirstOrDefaultAsync(u => u.Id == payment.Booking.UserId);
            if (bookingUser != null && bookingUser.OverdueDebt > 0)
            {
                bookingUser.OverdueDebt = Math.Max(0, bookingUser.OverdueDebt - payment.Amount);
                bookingUser.UpdatedAt = DateTime.UtcNow;
            }
        }

        await _context.SaveChangesAsync();

        if (payment.Kind == PaymentKind.BASE && _alertService != null)
        {
            var stationName = await _context.Stations.AsNoTracking()
                .Where(s => s.Id == payment.Booking.StationId)
                .Select(s => s.Name)
                .FirstOrDefaultAsync() ?? "SmartLocker";

            var pinDisplay = string.IsNullOrEmpty(issuedPin) ? "available in Booking Detail" : issuedPin;
            await _alertService.NotifyUserAsync(
                payment.Booking.UserId,
                UserAlertCategory.BookingConfirm,
                "BOOKING_CONFIRMED",
                $"Đặt tủ {payment.Booking.BookingCode} thành công",
                $"Đã xác nhận tủ cỡ {payment.Booking.Size} tại {stationName}. Mã PIN mở tủ: {pinDisplay}. Vui lòng check-in trong thời gian giữ chỗ.",
                $"Booking Confirmed: #{payment.Booking.BookingCode}",
                $"Your size {payment.Booking.Size} locker at {stationName} is confirmed. Access PIN: {pinDisplay}. Please check in within your 30-minute hold window.",
                bookingId: payment.BookingId,
                deepLink: $"/booking-detail?bookingId={payment.BookingId}");
        }
        else if (payment.Kind == PaymentKind.EXTENSION && extendedNewEndAt.HasValue && _alertService != null)
        {
            // UC-T07: gửi biên nhận gia hạn (chuông thông báo + email Gmail) đúng một lần cho giao dịch này
            var station = await _context.Stations.AsNoTracking()
                .Where(s => s.Id == payment.Booking.StationId)
                .Select(s => new { s.Name, s.Address })
                .FirstOrDefaultAsync();
            var lockerCode = payment.Booking.LockerId == null ? null : await _context.Lockers.AsNoTracking()
                .Where(l => l.Id == payment.Booking.LockerId)
                .Select(l => l.LockerCode)
                .FirstOrDefaultAsync();

            await _alertService.SendExtensionReceiptAsync(new ExtensionReceipt(
                UserId: payment.Booking.UserId,
                BookingId: payment.BookingId,
                PaymentId: payment.Id,
                BookingCode: payment.Booking.BookingCode,
                OrderCode: payment.OrderCode,
                StationName: station?.Name ?? "SmartLocker",
                StationAddress: station?.Address,
                LockerCode: lockerCode,
                Size: payment.Booking.Size.ToString(),
                OldEndAtUtc: extendedOldEndAt ?? extendedNewEndAt.Value,
                NewEndAtUtc: extendedNewEndAt.Value,
                Amount: payment.Amount,
                PaidAtUtc: payment.PaidAt ?? DateTime.UtcNow));
        }
        else if (payment.Kind == PaymentKind.OVERDUE && _alertService != null)
        {
            var stationName = await _context.Stations.AsNoTracking()
                .Where(s => s.Id == payment.Booking.StationId)
                .Select(s => s.Name)
                .FirstOrDefaultAsync() ?? "SmartLocker";
            var vnDeadline = payment.Booking.EndAt.AddHours(7).ToString("HH:mm dd/MM/yyyy");

            await _alertService.NotifyUserAsync(
                payment.Booking.UserId,
                UserAlertCategory.OverduePenalty,
                "OVERDUE_SETTLED",
                $"Đã thanh toán phụ phí quá hạn đơn {payment.Booking.BookingCode}",
                $"Phụ phí quá hạn tại {stationName} đã được thanh toán. Vui lòng đến nhận hành lý trước {vnDeadline}.",
                $"Overdue Surcharge Settled: #{payment.Booking.BookingCode}",
                $"Your overdue surcharge at {stationName} has been settled. Please pick up your luggage before {vnDeadline} (GMT+7).",
                bookingId: payment.BookingId,
                deepLink: $"/booking-detail?bookingId={payment.BookingId}");
        }
    }
}
