using System.Text.Json;
using WattScope.Core.Models;

namespace WattScope.Calibration;

public sealed record MonitorCalibrationPoint(
    double BrightnessPercent,
    double MeasuredWatts,
    DateTimeOffset CapturedUtc);

public sealed record MonitorBrightnessCalibrationProfile
{
    public required string MonitorId { get; init; }
    public required string MonitorName { get; init; }
    public double MinWatts { get; init; } = 12.0;
    public double MaxWatts { get; init; } = 38.0;
    public double StandbyWatts { get; init; } = 0.5;
    public double GammaExponent { get; init; } = 1.2;
    public DateTimeOffset UpdatedUtc { get; init; }
    public IReadOnlyList<MonitorCalibrationPoint> Points { get; init; } = Array.Empty<MonitorCalibrationPoint>();

    public MonitorConfig ToMonitorConfig(bool useDdcCi = true) => new()
    {
        MonitorId = MonitorId,
        Name = MonitorName,
        MinWatts = Math.Round(MinWatts, 2),
        MaxWatts = Math.Round(MaxWatts, 2),
        StandbyWatts = Math.Round(StandbyWatts, 2),
        UseDdcCi = useDdcCi,
        IsUserCalibrated = true
    };
}

public sealed record CalibrationPersistenceBundle
{
    public required CalibrationProfile PsuAndWorkloadProfile { get; init; }
    public IReadOnlyList<MonitorBrightnessCalibrationProfile> MonitorProfiles { get; init; } =
        Array.Empty<MonitorBrightnessCalibrationProfile>();
}

public static class CalibrationStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static void SaveBundle(string filePath, CalibrationPersistenceBundle bundle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(bundle);

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(bundle, JsonOptions);
        File.WriteAllText(filePath, json);
    }

    public static CalibrationPersistenceBundle? LoadBundle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<CalibrationPersistenceBundle>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
