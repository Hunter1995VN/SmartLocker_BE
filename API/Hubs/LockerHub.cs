namespace API.Hubs;

using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

public class LockerHub : Hub
{
    private readonly ILogger<LockerHub> _logger;

    public LockerHub(ILogger<LockerHub> logger)
    {
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        var uid = Context.User?.FindFirstValue("uid")
            ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? Context.User?.FindFirstValue("sub");

        if (Guid.TryParse(uid, out var userId) && userId != Guid.Empty)
        {
            var userGroup = $"user_{userId:N}";
            await Groups.AddToGroupAsync(Context.ConnectionId, userGroup);

            var role = Context.User?.FindFirstValue(ClaimTypes.Role)
                ?? Context.User?.FindFirstValue("role");
            if (Context.User?.IsInRole("ADMIN") == true
                || Context.User?.IsInRole("STAFF") == true
                || string.Equals(role, "ADMIN", StringComparison.OrdinalIgnoreCase)
                || string.Equals(role, "STAFF", StringComparison.OrdinalIgnoreCase))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, "ops_notifications");
            }
        }

        await base.OnConnectedAsync();
    }

    /// <summary>
    /// Kiosk hoặc Admin đăng ký lắng nghe sự kiện của một Station cụ thể.
    /// </summary>
    public async Task JoinStation(string stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return;
        var groupName = $"station_{stationId.ToLower()}";
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("SignalR: Client {ConnectionId} joined {GroupName}", Context.ConnectionId, groupName);
    }

    /// <summary>
    /// Rời khỏi nhóm lắng nghe của trạm.
    /// </summary>
    public async Task LeaveStation(string stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId)) return;
        var groupName = $"station_{stationId.ToLower()}";
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("SignalR: Client {ConnectionId} left {GroupName}", Context.ConnectionId, groupName);
    }
}
