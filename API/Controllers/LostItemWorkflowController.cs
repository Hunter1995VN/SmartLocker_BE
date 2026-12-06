using System.Security.Claims;
using API.Controllers.Admin;
using Application.DTOs.Support;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace API.Controllers;

/// <summary>Khách hàng theo dõi yêu cầu tìm đồ, xác nhận đúng đồ và chọn cách nhận lại.</summary>
[ApiController, Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/bookings/{bookingId:guid}/support/lost-cases")]
public class LostItemWorkflowController(ILostItemWorkflowService workflow) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue("uid") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private CancellationToken Ct => HttpContext?.RequestAborted ?? default;

    [HttpGet]
    public async Task<IActionResult> Cases(Guid bookingId)
    {
        var cases = await workflow.GetCustomerCasesAsync(UserId, bookingId, Ct);
        if (cases == null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok(cases);
    }

    [HttpPost("{reportId:guid}/decision")]
    public async Task<IActionResult> Decide(Guid bookingId, Guid reportId, LostItemDecisionRequest request)
    {
        if (UserId == Guid.Empty) return Unauthorized();
        var result = await workflow.CustomerDecideAsync(UserId, bookingId, reportId, request, Ct);
        Response.Headers.CacheControl = "no-store";
        return LostItemWorkflowAdminController.Map(this, result);
    }
}
