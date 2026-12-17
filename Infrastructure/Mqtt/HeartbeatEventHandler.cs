using System.Text.Json;
using Application.Interfaces;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
namespace Infrastructure.Mqtt;

public sealed class HeartbeatEventHandler(ISmartLockerDbContext db, ILockerNotificationService notifications,
    ILogger<HeartbeatEventHandler>? logger = null, IWifiGeolocationService? geolocation = null)
{
    private const int MaxScanAps = 8;
    public async Task HandleAsync(string topic, string payload, bool retained, CancellationToken ct)
    {
        if (retained || payload.Length > 4096) return;
        string code; long uptime; short rssi;
        string? bssid = null, ssid = null;
        var scan = new List<WifiScanAp>();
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
            // Optional: access points the ESP32 scanned around itself, strongest first -> automatic location.
            if (root.TryGetProperty("aps", out var aps) && aps.ValueKind == JsonValueKind.Array)
                foreach (var item in aps.EnumerateArray().Take(MaxScanAps))
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("m", out var m) && m.ValueKind == JsonValueKind.String
                        && item.TryGetProperty("r", out var r) && r.TryGetInt32(out var dbm) && dbm is >= -127 and <= 0
                        && NormalizeBssid(m.GetString()) is { } mac && scan.All(x => x.Bssid != mac))
                        scan.Add(new WifiScanAp(mac, dbm));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return; }
        var device = await db.IoTDevices.SingleOrDefaultAsync(x => x.DeviceCode == code, ct);
        if (device == null) return;
        var now = DateTime.UtcNow;
        var changed = device.ConnectivityStatus != "ONLINE" || device.LastSeenAt == null || device.LastSeenAt < now.AddSeconds(-60);
        var wasOffline = changed && device.LastSeenAt != null;
        var locationChanged = await UpdateRouterLocationAsync(device, bssid, ssid, scan, wasOffline, now, ct);
        locationChanged |= await FollowDeviceLocationAsync(device, ct);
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
        var leftOpenReleased = false;
        foreach (var group in mapped.GroupBy(l => l.Size))
        {
            // This firmware identifies one physical bay per size; never choose among duplicates.
            if (group.Count() != 1 || !doors.TryGetValue(group.Key, out var state)) continue;
            var locker = group.Single();
            // Ô bị khóa vì "cửa để mở" vẫn nhận ảnh chụp trạng thái, để không kẹt mãi khi lỡ mất sự kiện đóng cửa.
            var leftOpenBlock = Infrastructure.Services.DoorLeftOpenService.IsLeftOpenBlock(locker);
            if (activeLockerIds.Contains(locker.Id) || (locker.BusinessStatus != LockerBusinessStatus.AVAILABLE && !leftOpenBlock)
                || locker.DoorState == state) continue;
            locker.DoorState = state;
            locker.UpdatedAt = now;
            snapshotsChanged = true;
            if (state == "CLOSED"
                && await Infrastructure.Services.DoorLeftOpenService.ReleaseOnDoorClosedAsync(db, locker, false, now, "heartbeat", ct))
                leftOpenReleased = true;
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
        if (leftOpenReleased)
        {
            try { await notifications.NotifyOpsNotificationsChangedAsync(ct); }
            catch (Exception ex) { logger?.LogWarning(ex, "Failed to broadcast door-left-open release."); }
        }
        if (changed)
            await notifications.NotifyOpsNotificationsChangedAsync(ct);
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
        IReadOnlyList<WifiScanAp> scan, bool wasOffline, DateTime now, CancellationToken ct)
    {
        if (bssid == null) return false; // old firmware: keep whatever was known
        var previous = device.LastBssid;
        var moved = previous != null && previous != bssid;
        device.LastSsid = ssid;
        if (wasOffline) device.LocationChangedWhileOffline = moved; // reconnected via a different router
        device.LastBssid = bssid;

        // 1) A router an admin registered always wins (manual override).
        var ap = await db.WifiAccessPoints.AsNoTracking().FirstOrDefaultAsync(x => x.Bssid == bssid, ct);
        if (ap != null)
        {
            var changedPlace = device.LocationSource != "ROUTER" || device.LocationName != ap.Name
                || device.LocationLatitude != ap.Latitude || device.LocationLongitude != ap.Longitude;
            device.LocationName = ap.Name;
            device.LocationLatitude = ap.Latitude;
            device.LocationLongitude = ap.Longitude;
            device.LocationSource = "ROUTER";
            device.LocationAccuracyMeters = null;
            device.LocationUpdatedAt = now;
            var movedToStation = ap.StationId is { } target && target != device.StationId
                && await MoveToStationAsync(device, target, now, ct);
            return changedPlace || movedToStation;
        }

        // 2) Unregistered router: estimate the position from the access points around the locker.
        //    Only when the firmware sent a scan (after boot / router change), never on every heartbeat.
        if (scan.Count >= 2 && geolocation != null)
        {
            var fix = await geolocation.LocateAsync(scan, ct);
            if (fix != null)
            {
                device.LocationName = "Tự động theo WiFi";
                device.LocationLatitude = fix.Latitude;
                device.LocationLongitude = fix.Longitude;
                device.LocationSource = "AUTO";
                device.LocationAccuracyMeters = fix.AccuracyMeters;
                device.LocationUpdatedAt = now;
                // At (or next to) a fixed station: lockers belong to that station and become bookable there.
                // A mobile station follows the device instead, so the device never jumps to a nearby fixed one.
                var onMobileStation = await db.Stations.AnyAsync(s => s.Id == device.StationId && s.IsMobile, ct);
                var nearest = onMobileStation ? null : await NearestStationAsync(fix, geolocation.StationRadiusMeters, ct);
                if (nearest is { } stationId && stationId != device.StationId)
                    await MoveToStationAsync(device, stationId, now, ct);
                return true;
            }
        }

        // 3) No way to place the router: when it changed, the old position is no longer valid.
        if (moved || device.LocationSource == "ROUTER")
        {
            device.LocationName = null; device.LocationLatitude = null; device.LocationLongitude = null;
            device.LocationSource = null; device.LocationAccuracyMeters = null;
            device.LocationUpdatedAt = now;
            return true;
        }
        return false;
    }

    /// <summary>
    /// A mobile station takes the device's current coordinates, so the map pin and distances follow the lockers.
    /// Returns true when the station moved.
    /// </summary>
    private async Task<bool> FollowDeviceLocationAsync(Domain.Entities.IoTDevice device, CancellationToken ct)
    {
        if (device.LocationLatitude is not { } lat || device.LocationLongitude is not { } lng) return false;
        var station = await db.Stations.FirstOrDefaultAsync(s => s.Id == device.StationId && s.IsMobile, ct);
        if (station == null || (station.Latitude == lat && station.Longitude == lng)) return false;
        station.Latitude = lat;
        station.Longitude = lng;
        station.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    /// <summary>Closest active station within <paramref name="radiusMeters"/> of the fix, else null.</summary>
    private async Task<Guid?> NearestStationAsync(GeoFix fix, int radiusMeters, CancellationToken ct)
    {
        var stations = await db.Stations.AsNoTracking()
            .Where(s => s.Status == StationStatus.ACTIVE || s.Status == StationStatus.MAINTENANCE)
            .Select(s => new { s.Id, s.Latitude, s.Longitude }).ToListAsync(ct);
        Guid? best = null; var bestMeters = double.MaxValue;
        foreach (var s in stations)
        {
            var meters = DistanceMeters((double)fix.Latitude, (double)fix.Longitude, (double)s.Latitude, (double)s.Longitude);
            if (meters <= radiusMeters && meters < bestMeters) { best = s.Id; bestMeters = meters; }
        }
        return best;
    }

    private static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadius = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return earthRadius * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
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
