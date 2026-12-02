namespace Domain.Entities;

/// <summary>Registered Wi-Fi router/AP. Its BSSID tells the system where a locker's ESP32 is connected.</summary>
public class WifiAccessPoint
{
    public Guid Id { get; set; }
    /// <summary>Normalized upper-case MAC, e.g. AA:BB:CC:DD:EE:FF.</summary>
    public string Bssid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public Guid? StationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
