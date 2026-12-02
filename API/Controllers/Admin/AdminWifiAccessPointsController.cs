namespace API.Controllers.Admin;

using Application.DTOs.Common;
using Application.Interfaces;
using Domain.Entities;
using Infrastructure.Mqtt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

/// <summary>Register the Wi-Fi routers whose BSSID tells where a locker's ESP32 currently is.</summary>
[ApiController]
[Route("api/admin/wifi-access-points")]
[Authorize(Roles = "ADMIN,STAFF")]
public class AdminWifiAccessPointsController(ISmartLockerDbContext db) : ControllerBase
{
    public record WifiAccessPointRequest(string Bssid, string Name, decimal Latitude, decimal Longitude, Guid? StationId);
    public record WifiAccessPointDto(Guid Id, string Bssid, string Name, decimal Latitude, decimal Longitude, Guid? StationId);

    private static WifiAccessPointDto ToDto(WifiAccessPoint x) => new(x.Id, x.Bssid, x.Name, x.Latitude, x.Longitude, x.StationId);

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var items = await db.WifiAccessPoints.AsNoTracking().OrderBy(x => x.Name).ToListAsync();
        return Ok(ApiResponse<List<WifiAccessPointDto>>.SuccessResponse(items.Select(ToDto).ToList()));
    }

    [HttpPost]
    public async Task<IActionResult> Create(WifiAccessPointRequest request)
    {
        var error = Validate(request, out var bssid) ?? await ValidateStationAsync(request.StationId);
        if (error != null) return BadRequest(ApiResponse<object>.ErrorResponse(error));
        if (await db.WifiAccessPoints.AnyAsync(x => x.Bssid == bssid))
            return Conflict(ApiResponse<object>.ErrorResponse("BSSID này đã được đăng ký."));
        var ap = new WifiAccessPoint { Id = Guid.NewGuid(), Bssid = bssid!, Name = request.Name.Trim(),
            Latitude = request.Latitude, Longitude = request.Longitude, StationId = request.StationId, CreatedAt = DateTime.UtcNow };
        db.WifiAccessPoints.Add(ap);
        await db.SaveChangesAsync();
        return Ok(ApiResponse<WifiAccessPointDto>.SuccessResponse(ToDto(ap), "Đã đăng ký router."));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, WifiAccessPointRequest request)
    {
        var error = Validate(request, out var bssid) ?? await ValidateStationAsync(request.StationId);
        if (error != null) return BadRequest(ApiResponse<object>.ErrorResponse(error));
        var ap = await db.WifiAccessPoints.FirstOrDefaultAsync(x => x.Id == id);
        if (ap == null) return NotFound(ApiResponse<object>.ErrorResponse("Không tìm thấy router."));
        if (await db.WifiAccessPoints.AnyAsync(x => x.Bssid == bssid && x.Id != id))
            return Conflict(ApiResponse<object>.ErrorResponse("BSSID này đã được đăng ký."));
        ap.Bssid = bssid!; ap.Name = request.Name.Trim();
        ap.Latitude = request.Latitude; ap.Longitude = request.Longitude; ap.StationId = request.StationId;
        await db.SaveChangesAsync();
        return Ok(ApiResponse<WifiAccessPointDto>.SuccessResponse(ToDto(ap), "Đã cập nhật router."));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var ap = await db.WifiAccessPoints.FirstOrDefaultAsync(x => x.Id == id);
        if (ap == null) return NotFound(ApiResponse<object>.ErrorResponse("Không tìm thấy router."));
        db.WifiAccessPoints.Remove(ap);
        await db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>A router's station is where lockers connected to it are placed and bookable.</summary>
    private async Task<string?> ValidateStationAsync(Guid? stationId) =>
        stationId.HasValue && !await db.Stations.AnyAsync(s => s.Id == stationId.Value) ? "Trạm không tồn tại." : null;

    private static string? Validate(WifiAccessPointRequest request, out string? bssid)
    {
        bssid = HeartbeatEventHandler.NormalizeBssid(request.Bssid);
        if (bssid == null) return "BSSID không hợp lệ (dạng AA:BB:CC:DD:EE:FF).";
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200) return "Tên địa điểm bắt buộc, tối đa 200 ký tự.";
        if (request.Latitude is < -90 or > 90 || request.Longitude is < -180 or > 180) return "Tọa độ không hợp lệ.";
        return null;
    }
}
