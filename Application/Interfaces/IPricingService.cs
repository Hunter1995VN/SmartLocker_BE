namespace Application.Interfaces;

using System;
using System.Linq;
using Domain.Entities;
using Domain.Enums;

public interface IPricingService
{
    Task<decimal> CalculateBookingPriceAsync(Guid stationId, LockerSize size, DateTime startAt, DateTime endAt);
    Task<decimal> CalculateExtensionPriceAsync(Booking booking, DateTime newEndAt);
    decimal CalculateOverdueFee(Booking booking, PricingPolicy policy);
    decimal CalculateRefundAmount(Booking booking);
    Task<PricingPolicy?> GetActivePolicyAsync(Guid stationId, LockerSize size);
}

public static class PricingServiceExtensions
{
    /// <summary>
    /// Tính phụ phí quá hạn còn phải nộp (đã khấu trừ các giao dịch OVERDUE PAID thuộc chu kỳ quá hạn hiện tại).
    /// </summary>
    public static decimal CalculateNetOverdueFee(this IPricingService pricingService, Booking booking, PricingPolicy policy)
    {
        var grossFee = pricingService.CalculateOverdueFee(booking, policy);
        if (grossFee <= 0m) return 0m;

        var paidSinceCurrentEndAt = booking.Payments?
            .Where(p => p.Kind == PaymentKind.OVERDUE
                     && p.Status == PaymentStatus.PAID
                     && (p.PaidAt == null || p.PaidAt > booking.EndAt))
            .Sum(p => p.Amount) ?? 0m;

        return Math.Max(0m, grossFee - paidSinceCurrentEndAt);
    }
}
