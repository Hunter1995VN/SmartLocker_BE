namespace API.Controllers;

using Application.DTOs.Refund;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

/// <summary>Khách xem tình trạng hoàn tiền và khai báo tài khoản nhận tiền cho đơn đã hủy.</summary>
[ApiController]
[Authorize]
[Route("api/bookings")]
public class CustomerRefundsController : ControllerBase
{
    private readonly ICustomerRefundService _refunds;

    public CustomerRefundsController(ICustomerRefundService refunds) => _refunds = refunds;

    /// <summary>GET /api/bookings/{bookingId}/refund — tình trạng hoàn tiền (số tài khoản đã che).</summary>
    [HttpGet("{bookingId:guid}/refund")]
    public async Task<IActionResult> GetRefund(Guid bookingId)
    {
        var userId = GetUserId();
        if (userId == Guid.Empty) return Unauthorized();
        var result = await _refunds.GetRefundStatusAsync(userId, bookingId);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>PUT /api/bookings/{bookingId}/refund/destination — khai báo/bổ sung tài khoản nhận tiền.</summary>
    [HttpPut("{bookingId:guid}/refund/destination")]
    public async Task<IActionResult> SubmitDestination(Guid bookingId, [FromBody] RefundDestinationInput input)
    {
        var userId = GetUserId();
        if (userId == Guid.Empty) return Unauthorized();
        var result = await _refunds.SubmitDestinationAsync(userId, bookingId, input);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>GET /api/bookings/refund-account — tài khoản nhận tiền đã lưu của chính khách.</summary>
    [HttpGet("refund-account")]
    public async Task<IActionResult> GetSavedAccount()
    {
        var userId = GetUserId();
        if (userId == Guid.Empty) return Unauthorized();
        return Ok(await _refunds.GetSavedAccountAsync(userId));
    }

    private Guid GetUserId()
    {
        var claim = User.FindFirstValue("uid")
                    ?? User.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? User.FindFirstValue("sub");
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }
}
