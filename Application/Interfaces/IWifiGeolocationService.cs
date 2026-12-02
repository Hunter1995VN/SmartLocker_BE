namespace Application.Interfaces;

/// <summary>One Wi-Fi access point seen by the ESP32 (BSSID + signal strength in dBm).</summary>
public sealed record WifiScanAp(string Bssid, int Rssi);

/// <summary>Position estimate with accuracy radius in metres.</summary>
public sealed record GeoFix(decimal Latitude, decimal Longitude, int AccuracyMeters);

/// <summary>Turns the Wi-Fi access points around a locker into coordinates, so its location updates automatically.</summary>
public interface IWifiGeolocationService
{
    /// <summary>A locker closer than this to a station is considered to be at that station.</summary>
    int StationRadiusMeters { get; }

    /// <summary>Null when the provider has no data for these access points or the call fails.</summary>
    Task<GeoFix?> LocateAsync(IReadOnlyList<WifiScanAp> accessPoints, CancellationToken ct);
}
