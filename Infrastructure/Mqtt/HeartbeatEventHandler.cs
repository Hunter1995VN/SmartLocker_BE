using System.Text.Json;
using Application.Interfaces;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
namespace Infrastructure.Mqtt;

public sealed class HeartbeatEventHandler(ISmartLockerDbContext db, ILockerNotificationService notifications, ILogger<HeartbeatEventHandler>? logger = null)
{
    public async Task HandleAsync(string topic, string payload, bool retained, CancellationToken ct)
    {
        if (retained || payload.Length > 4096) return;
        string code; long uptime; short rssi;
        string? bssid = null, ssid = null;
        var doors = new Dictionary<LockerSize, string>();
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            code = root.GetProperty("deviceCode").GetString() ?? "";
            if (code.Length is < 1 or > 100 || code.IndexOfAny(['/', '+', '#']) >= 0
                || topic != $"smartlocker/devices/{code}/heartbeat" || root.GetProperty("status").GetString() != "ONLINE"
                || !root.GetProperty("uptime").TryGetInt64(out uptime) || uptime < 0
                || !root.GetProperty("rssi").TryGetInt16(out rssi) || rssi is < -127 or > 0) return;
            foreach (var size in Enum.GetValues<LockerSize>())
                if (root.TryGetProperty("door" + size, out var state) && state.ValueKind == JsonValueKind.String
                    && state.GetString() is "OPEN" or "CLOSED") doors[size] = state.GetString()!;
            // Optional: the router the ESP32 is associated with (firmware >= router-location).
            if (root.TryGetProperty("bssid", out var b) && b.ValueKind == JsonValueKind.String)
                bssid = NormalizeBssid(b.GetString());
            if (root.TryGetProperty("ssid", out var s) && s.ValueKind == JsonValueKind.String)
                ssid = s.GetString() is { Length: > 0 and <= 64 } v ? v : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return; }
        var device = await db.IoTDevices.SingleOrDefaultAsync(x => x.DeviceCode == code, ct);
        if (device == null) return;
        var now = DateTime.UtcNow;
        var changed = device.ConnectivityStatus != "ONLINE" || device.LastSeenAt == null || device.LastSeenAt < now.AddSeconds(-60);
        var wasOffline = changed && device.LastSeenAt != null;
        var locationChanged = await UpdateRouterLocationAsync(device, bssid, ssid, wasOffline, now, ct);
        device.ConnectivityStatus = "ONLINE";
        device.LastSeenAt = now;
        device.UpdatedAt = now;
        device.UptimeSeconds = uptime;
        device.WifiRssi = rssi;
        // Recover the current empty-door view after the API missed transient events.
        // Snapshots cannot participate in a deposit/pickup: only update idle compartments,
        // and never advance the real transition timestamp or any booking status.
        var mapped = await db.Lockers.Where(l => l.IoTDeviceId == device.Id && l.StationId == device.StationId).ToListAsync(ct);
        var activeLockerIds = await db.Bookings.Where(b => b.StationId == device.StationId && b.LockerId != null &&
            (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED))
            .Select(b => b.LockerId!.Value).ToListAsync(ct);
        var snapshotsChanged = false;
        foreach (var group in mapped.GroupBy(l => l.Size))
        {
            // This firmware identifies one physical bay per size; never choose among duplicates.
            if (group.Count() != 1 || !doors.TryGetValue(group.Key, out var state)) continue;
            var locker = group.Single();
            if (activeLockerIds.Contains(locker.Id) || locker.BusinessStatus != LockerBusinessStatus.AVAILABLE || locker.DoorState == state) continue;
            locker.DoorState = state;
            locker.UpdatedAt = now;
            snapshotsChanged = true;
            try
            {
                await notifications.NotifyDoorStatusChangedAsync(locker.StationId, locker.Id, locker.LockerCode, state, new DateTimeOffset(now));
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to broadcast snapshot door status for {LockerCode}", locker.LockerCode);
            }
        }
        await db.SaveChangesAsync(ct);
        if (changed || snapshotsChanged || locationChanged)
            await notifications.NotifyStationStatusChangedAsync(device.StationId, "ONLINE", new DateTimeOffset(now));
    }

    /// <summary>Upper-case colon-separated MAC, or null when the value is not a valid BSSID.</summary>
    public static string? NormalizeBssid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim().Replace('-', ':').ToUpperInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(v, "^([0-9A-F]{2}:){5}[0-9A-F]{2}$") ? v : null;
    }

    /// <summary>Resolve the router to a registered place. Returns true when the device's place changed.</summary>
    private async Task<bool> UpdateRouterLocationAsync(Domain.Entities.IoTDevice device, string? bssid, string? ssid,
        bool wasOffline, DateTime now, CancellationToken ct)
    {
        if (bssid == null) return false; // old firmware: keep whatever was known
        var previous = device.LastBssid;
        var moved = previous != null && previous != bssid;
        device.LastSsid = ssid;
        if (wasOffline) device.LocationChangedWhileOffline = moved; // reconnected via a different router
        var ap = await db.WifiAccessPoints.AsNoTracking().FirstOrDefaultAsync(x => x.Bssid == bssid, ct);
        var placeChanged = previous != bssid || device.LocationName != ap?.Name
            || device.LocationLatitude != ap?.Latitude || device.LocationLongitude != ap?.Longitude;
        device.LastBssid = bssid;
        device.LocationName = ap?.Name;            // null => unregistered router, place unknown
        device.LocationLatitude = ap?.Latitude;
        device.LocationLongitude = ap?.Longitude;
        if (placeChanged || ap != null) device.LocationUpdatedAt = now;
        // The router is registered at a station: the lockers now belong to (and can be booked at) that station.
        var stationMoved = ap?.StationId is { } target && target != device.StationId
            && await MoveToStationAsync(device, target, now, ct);
        return placeChanged || stationMoved;
    }

    /// <summary>
    /// Re-home the device and all its lockers to the station of the router it is connected to, so customers see
    /// the real current location. Never moves lockers that have an active booking or would clash with an
    /// existing locker code at the destination.
    /// </summary>
    private async Task<bool> MoveToStationAsync(Domain.Entities.IoTDevice device, Guid target, DateTime now, CancellationToken ct)
    {
        if (!await db.Stations.AnyAsync(s => s.Id == target, ct)) return false;
        var lockers = await db.Lockers.Where(l => l.IoTDeviceId == device.Id).ToListAsync(ct);
        var ids = lockers.Select(l => l.Id).ToList();
        var busy = await db.Bookings.AnyAsync(b => b.LockerId != null && ids.Contains(b.LockerId.Value)
            && (b.Status == BookingStatus.PENDING_PAYMENT || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED), ct);
        var codes = lockers.Select(l => l.LockerCode).ToList();
        var clash = await db.Lockers.AnyAsync(l => l.StationId == target && l.IoTDeviceId != device.Id && codes.Contains(l.LockerCode), ct);
        if (busy || clash)
        {
            logger?.LogWarning("Device {DeviceCode} is at a router of station {Target} but was not moved: {Reason}",
                device.DeviceCode, target, busy ? "active booking on its lockers" : "locker code already used at the destination");
            return false;
        }
        var previousStation = device.StationId;
        device.StationId = target;
        foreach (var l in lockers) { l.StationId = target; l.UpdatedAt = now; }
        await db.SaveChangesAsync(ct); // persist before the door-snapshot step filters lockers by the new station
        try
        {
            await notifications.NotifyStationStatusChangedAsync(previousStation, "ONLINE", new DateTimeOffset(now));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to broadcast station change for {Station}", previousStation);
        }
        return true;
    }
}
