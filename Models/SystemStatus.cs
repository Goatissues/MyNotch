namespace MyNotch.Models;

/// <summary>
/// Lightweight system telemetry snapshot for resting pill faces, Status tab, and Slim Game Strip.
/// </summary>
public readonly record struct SystemStatus(
    float CpuPercent,
    float RamPercent,
    int? BatteryPercent,
    bool IsCharging,
    bool OnAcPower,
    float DownloadMbps,
    float UploadMbps,
    DateTime LocalNow)
{
    public string LocalArea { get; init; } = "";
    public float? TemperatureC { get; init; }
    public float? HighTempC { get; init; }
    public float? LowTempC { get; init; }
    public int? WeatherCode { get; init; }
    public string WeatherDescription { get; init; } = "";
    public string LocationStatus { get; init; } = "";
    public float? GpuPercent { get; init; }
    public int? GpuTempC { get; init; }
    public float? VramUsedGb { get; init; }
    public float[]? CpuHistory { get; init; }
    public float[]? GpuHistory { get; init; }
    public float[]? RamHistory { get; init; }
    public int? Fps { get; init; }
    public int? OnePercentLowFps { get; init; }
    public float? FrameTimeMs { get; init; }
    public float[]? FpsHistory { get; init; }
    public bool FpsPermissionDenied { get; init; }

    public static SystemStatus Empty => new(0f, 0f, null, false, true, 0f, 0f, DateTime.Now);
}
