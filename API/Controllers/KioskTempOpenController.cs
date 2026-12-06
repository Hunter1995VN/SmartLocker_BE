namespace API.Controllers;

using System.Security.Claims;
using Application.DTOs.Kiosk;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// Mở tạm ô tủ tại kiosk (lấy / bỏ thêm đồ giữa chừng, đơn vẫn tiếp tục). Cùng giới hạn tần suất với các API kiosk khác.
/// </summary>
[ApiController]
[Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("kiosk")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/kiosk/temp-open")]
public class KioskTempOpenController(IKioskTempOpenService tempOpen) : ControllerBase
{
    private CancellationToken Ct => HttpContext?.RequestAborted ?? default;

    /// <summary>POST /api/kiosk/temp-open: xác thực PIN/QR của chủ đơn và mở tạm ô tủ.</summary>
    [HttpPost]
    public async Task<IActionResult> Open([FromBody] KioskTempOpenRequest request)
    {
        var result = await tempOpen.OpenAsync(request, Ct);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>POST /api/kiosk/temp-open/status: trạng thái cửa trong phiên mở tạm.</summary>
    [HttpPost("status")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("kiosk-read")]
    public async Task<IActionResult> Status([FromBody] KioskTempOpenStatusRequest request)
    {
        var result = await tempOpen.GetStatusAsync(request, Ct);
        return result.Success ? Ok(result) : BadRequest(result);
    }
}

/// <summary>Khách xem số lần mở tạm còn lại của đơn.</summary>
[ApiController, Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/bookings/{bookingId:guid}/temp-open")]
public class BookingTempOpenController(IKioskTempOpenService tempOpen) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue("uid") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : Guid.Empty;

    [HttpGet]
    public async Task<IActionResult> Summary(Guid bookingId)
    {
        var summary = await tempOpen.GetSummaryAsync(UserId, bookingId, HttpContext?.RequestAborted ?? default);
        return summary == null ? NotFound() : Ok(summary);
    }
}
