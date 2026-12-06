using System.Security.Claims;
using Application.DTOs.Support;
using Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace API.Controllers.Admin;

/// <summary>
/// Quy trình tìm đồ thất lạc giai đoạn 1 cho nhân viên: nhận việc, ghi kết quả có ảnh, cất đồ vào tủ trả đồ,
/// xác nhận bàn giao tại quầy. Các endpoint cũ (api/admin/traveler-support/lost-items) giữ nguyên.
/// </summary>
[ApiController, Authorize(Roles = "ADMIN,STAFF"), Route("api/admin/traveler-support/lost-cases")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class LostItemWorkflowAdminController(ILostItemWorkflowService workflow) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue("uid") ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private CancellationToken Ct => HttpContext?.RequestAborted ?? default;

    [HttpGet]
    public async Task<IActionResult> Cases() => Ok(await workflow.GetStaffCasesAsync(Ct));

    [HttpGet("{id:guid}/return-lockers")]
    public async Task<IActionResult> ReturnLockers(Guid id)
    {
        var lockers = await workflow.GetReturnLockersAsync(id, Ct);
        return lockers == null ? NotFound(new { message = "Không tìm thấy yêu cầu tìm đồ." }) : Ok(lockers);
    }

    [HttpPost("{id:guid}/claim")]
    public async Task<IActionResult> Claim(Guid id) =>
        UserId == Guid.Empty ? Unauthorized() : ToResult(await workflow.ClaimAsync(id, UserId, Ct));

    [HttpPost("{id:guid}/found")]
    public async Task<IActionResult> Found(Guid id, LostItemFoundRequest request) =>
        UserId == Guid.Empty ? Unauthorized() : ToResult(await workflow.RecordFoundAsync(id, UserId, request, Ct));

    [HttpPost("{id:guid}/stow")]
    public async Task<IActionResult> Stow(Guid id, LostItemStowRequest request) =>
        UserId == Guid.Empty ? Unauthorized() : ToResult(await workflow.StowInLockerAsync(id, UserId, request, Ct));

    [HttpPost("{id:guid}/handover")]
    public async Task<IActionResult> Handover(Guid id, LostItemHandoverRequest request) =>
        UserId == Guid.Empty ? Unauthorized() : ToResult(await workflow.ConfirmCounterHandoverAsync(id, UserId, request, Ct));

    internal static IActionResult Map(ControllerBase c, LostItemOpResult result) => result.Status switch
    {
        LostItemOpStatus.Ok => c.Ok(new { message = result.Message, @case = result.Case }),
        LostItemOpStatus.NotFound => c.NotFound(new { message = result.Message }),
        LostItemOpStatus.Conflict => c.Conflict(new { message = result.Message }),
        _ => c.BadRequest(new { message = result.Message })
    };

    private IActionResult ToResult(LostItemOpResult result) => Map(this, result);
}
