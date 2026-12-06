using System.Text.Json;
using Application.DTOs.Admin;
using Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Mqtt;

public sealed class DiagnosticsEventHandler(
    ISmartLockerDbContext db,
    ILockerNotificationService notifications,
    PendingSelfTests pendingSelfTests,
    ILogger<DiagnosticsEventHandler> logger)
{
    public async Task HandleAsync(string topic, string payload, bool retained, CancellationToken ct)
    {
        if (retained || string.IsNullOrWhiteSpace(payload) || payload.Length > 4096)
            return;

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            var deviceCode = GetStringOrNull(root, "deviceCode") ?? "";
            if (string.IsNullOrWhiteSpace(deviceCode) || topic != $"smartlocker/devices/{deviceCode}/diagnostics")
                return;

            var requestId = GetStringOrNull(root, "requestId");
            var status = GetStringOrNull(root, "status") ?? "UNKNOWN";
            if (string.IsNullOrWhiteSpace(status))
                status = "UNKNOWN";

            var durationMs = GetInt32OrDefault(root, "durationMs", -1);
            var simulated = root.TryGetProperty("simulated", out var sim) && sim.ValueKind == JsonValueKind.True;
            var wifiRssi = GetInt16OrDefault(root, "wifiRssi", -50);
            var freeHeapBytes = GetInt64OrDefault(root, "freeHeapBytes", 0);
            var uptimeSeconds = GetInt64OrDefault(root, "uptimeSeconds", 0);
            var timestampRaw = GetStringOrNull(root, "timestamp");
            var timestamp = !string.IsNullOrWhiteSpace(timestampRaw)
                ? timestampRaw
                : DateTime.UtcNow.ToString("O");

            var relays = new Dictionary<string, string>();
            if (root.TryGetProperty("relays", out var relaysObj) && relaysObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in relaysObj.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        relays[prop.Name] = prop.Value.GetString()!;
                }
            }

            var doors = new Dictionary<string, string>();
            if (root.TryGetProperty("doors", out var doorsObj) && doorsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doorsObj.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        doors[prop.Name] = prop.Value.GetString()!;
                }
            }

            var device = await db.IoTDevices.FirstOrDefaultAsync(d => d.DeviceCode == deviceCode, ct);
            if (device == null)
                return;

            var stationId = device.StationId;
            device.ConnectivityStatus = "ONLINE";
            device.LastSeenAt = DateTime.UtcNow;
            device.WifiRssi = wifiRssi;
            device.UptimeSeconds = uptimeSeconds;
            device.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            logger.LogInformation("Diagnostics result processed for device {DeviceCode}: Status={Status}, Duration={DurationMs}ms, Station={StationId}",
                deviceCode, status, durationMs, stationId);

            var resultDto = new DiagnosticsResultDto
            {
                SchemaVersion = 1,
                DeviceCode = deviceCode,
                RequestId = requestId,
                Simulated = simulated,
                Status = status,
                DurationMs = durationMs,
                Relays = relays,
                Doors = doors,
                WifiRssi = wifiRssi,
                FreeHeapBytes = freeHeapBytes,
                UptimeSeconds = uptimeSeconds,
                Timestamp = timestamp
            };

            if (stationId != Guid.Empty)
            {
                if (doors.Count > 0)
                {
                    var stationLockers = await db.Lockers
                        .Where(l => l.StationId == stationId)
                        .ToListAsync(ct);

                    var anyDoorUpdated = false;
                    foreach (var kvp in doors)
                    {
                        var normalizedDoor = kvp.Value.Trim().ToUpperInvariant();
                        if (normalizedDoor is not ("OPEN" or "CLOSED"))
                            continue;

                        if (Enum.TryParse<Domain.Enums.LockerSize>(kvp.Key, true, out var size) && Enum.IsDefined(size))
                        {
                            var locker = stationLockers.FirstOrDefault(l => l.IoTDeviceId == device.Id && l.Size == size)
                                         ?? stationLockers.FirstOrDefault(l => l.Size == size);

                            if (locker != null && !string.Equals(locker.DoorState, normalizedDoor, StringComparison.OrdinalIgnoreCase))
                            {
                                locker.DoorState = normalizedDoor;
                                locker.UpdatedAt = DateTime.UtcNow;
                                anyDoorUpdated = true;
                                await notifications.NotifyDoorStatusChangedAsync(stationId, locker.Id, locker.LockerCode, normalizedDoor, DateTimeOffset.UtcNow);
                            }
                        }
                    }

                    if (anyDoorUpdated)
                        await db.SaveChangesAsync(ct);
                }

                await notifications.NotifySelfTestResultAsync(stationId, deviceCode, resultDto);
            }

            if (!string.IsNullOrEmpty(requestId) && durationMs >= 0)
                pendingSelfTests.Complete(deviceCode, requestId, resultDto);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse or process diagnostics payload from topic {Topic}", topic);
        }
    }

    private static string? GetStringOrNull(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int GetInt32OrDefault(JsonElement root, string propertyName, int fallback) =>
        root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : fallback;

    private static short GetInt16OrDefault(JsonElement root, string propertyName, short fallback) =>
        root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt16(out var val)
            ? val
            : fallback;

    private static long GetInt64OrDefault(JsonElement root, string propertyName, long fallback) =>
        root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : fallback;
}
