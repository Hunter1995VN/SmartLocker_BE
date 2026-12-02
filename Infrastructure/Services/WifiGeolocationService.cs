namespace Infrastructure.Services;

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class GeolocationOptions
{
    /// <summary>"beacondb" (free, no key) or "google" (needs GoogleApiKey, more accurate).</summary>
    public string Provider { get; set; } = "beacondb";
    public string GoogleApiKey { get; set; } = "";
    public int StationRadiusMeters { get; set; } = 300;
    public bool Enabled { get; set; } = true;
}

/// <summary>Both providers speak the same "geolocate" JSON: wifiAccessPoints in, location + accuracy out.</summary>
public sealed class WifiGeolocationService(HttpClient http, IOptions<GeolocationOptions> options,
    ILogger<WifiGeolocationService> logger) : IWifiGeolocationService
{
    private readonly GeolocationOptions opt = options.Value;
    public int StationRadiusMeters => opt.StationRadiusMeters;

    public async Task<GeoFix?> LocateAsync(IReadOnlyList<WifiScanAp> accessPoints, CancellationToken ct)
    {
        if (!opt.Enabled || accessPoints.Count < 2) return null; // providers need at least two access points
        var google = string.Equals(opt.Provider, "google", StringComparison.OrdinalIgnoreCase);
        if (google && string.IsNullOrWhiteSpace(opt.GoogleApiKey))
        {
            logger.LogWarning("Geolocation provider is google but GoogleApiKey is empty; skipping.");
            return null;
        }
        var url = google
            ? "https://www.googleapis.com/geolocation/v1/geolocate?key=" + Uri.EscapeDataString(opt.GoogleApiKey)
            : "https://api.beacondb.net/v1/geolocate";
        try
        {
            var body = new
            {
                considerIp = false,
                wifiAccessPoints = accessPoints.Select(a => new { macAddress = a.Bssid, signalStrength = a.Rssi })
            };
            using var response = await http.PostAsJsonAsync(url, body, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Wi-Fi geolocation ({Provider}) returned {Status}; location left unchanged.",
                    opt.Provider, (int)response.StatusCode);
                return null;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("location", out var loc)
                || !loc.TryGetProperty("lat", out var lat) || !loc.TryGetProperty("lng", out var lng)
                || lat.ValueKind != JsonValueKind.Number || lng.ValueKind != JsonValueKind.Number) return null;
            var accuracy = doc.RootElement.TryGetProperty("accuracy", out var acc) && acc.ValueKind == JsonValueKind.Number
                ? (int)Math.Min(acc.GetDouble(), 1_000_000) : 0;
            var la = Convert.ToDecimal(lat.GetDouble(), CultureInfo.InvariantCulture);
            var lo = Convert.ToDecimal(lng.GetDouble(), CultureInfo.InvariantCulture);
            return la is < -90 or > 90 || lo is < -180 or > 180 ? null : new GeoFix(Math.Round(la, 6), Math.Round(lo, 6), accuracy);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or OverflowException)
        {
            logger.LogWarning(ex, "Wi-Fi geolocation ({Provider}) failed; location left unchanged.", opt.Provider);
            return null;
        }
    }
}
