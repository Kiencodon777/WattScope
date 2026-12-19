using WattScope.Core.Enums;

namespace WattScope.Core.Models;

public sealed record PsuCurvePoint(double LoadFraction, double Efficiency);

public sealed record PsuConfig
{
    public string ModelName { get; init; } = "Generic 450W (Chưa hiệu chỉnh — giả định ~72%)";
    public double RatedWatts { get; init; } = 450.0;
    public PsuEfficiencyTier EfficiencyTier { get; init; } = PsuEfficiencyTier.Uncertified;
    public bool IsUserConfigured { get; init; } = false;
    public IReadOnlyList<PsuCurvePoint>? CustomCurvePoints { get; init; }
}

public sealed record MonitorConfig
{
    public required string MonitorId { get; init; }
    public required string Name { get; init; }
    public double MinWatts { get; init; } = 12.0;
    public double MaxWatts { get; init; } = 32.0;
    public double StandbyWatts { get; init; } = 0.5;
    public bool UseDdcCi { get; init; } = true;
    public bool IsUserCalibrated { get; init; } = false;
}

public sealed record ExternalDeviceConfig
{
    public required string DeviceId { get; init; }
    public required string Name { get; init; }
    public double Watts { get; init; }
    public bool IsAlwaysOn { get; init; }
    public bool Enabled { get; init; } = true;
    public string CategoryLabel { get; init; } = "External";
}

public sealed record SmartMeterConfig
{
    public bool Enabled { get; init; }
    public SmartMeterProviderType ProviderType { get; init; } = SmartMeterProviderType.MqttGeneric;
    public SmartMeterPlugScope PlugScope { get; init; } = SmartMeterPlugScope.WholeSetupAc;
    public string Endpoint { get; init; } = string.Empty;
    public int Port { get; init; } = 1883;
    public string TopicOrEntityId { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public bool UseTls { get; init; } = true;
    public bool AllowAssumedPowerFactor { get; init; } = true;
    public double AssumedPowerFactor { get; init; } = 0.90;
    public int PollIntervalSeconds { get; init; } = 2;
    public string SecretKey { get; init; } = "smartmeter-default";
}

public sealed record PowerModelConfig
{
    public OperatingMode OperatingMode { get; init; } = OperatingMode.SoftwareEstimation;
    public PsuConfig Psu { get; init; } = new();
    public IReadOnlyList<MonitorConfig> Monitors { get; init; } = Array.Empty<MonitorConfig>();
    public IReadOnlyList<ExternalDeviceConfig> ExternalDevices { get; init; } = Array.Empty<ExternalDeviceConfig>();
    public bool IsMobileFormFactor { get; init; } = false;
    public int NonGpuPcieCount { get; init; } = 0;
    public double ConfiguredAioPumpWatts { get; init; } = 0.0;
    public bool AllowAssumedPowerFactor { get; init; } = true;
    public double AssumedPowerFactor { get; init; } = 0.90;
    public string CalibrationVersion { get; init; } = "uncalibrated-v1";
}

public sealed record CalibrationSample(
    DateTimeOffset TimestampUtc,
    string WorkloadTag,
    double PDcWatts,
    double EstimatedPPcAcWatts,
    double ExternalPPcAcWatts,
    double EffectivePsuEfficiency,
    double ResidualWatts);

public sealed record CalibrationProfile
{
    public required string Version { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public IReadOnlyDictionary<string, double> WorkloadScaleFactors { get; init; } = new Dictionary<string, double>();
    public IReadOnlyList<PsuCurvePoint> CalibratedPsuCurve { get; init; } = Array.Empty<PsuCurvePoint>();
    public int SampleCount { get; init; }
    public double MedianErrorPercent { get; init; }
    public string Notes { get; init; } = string.Empty;
    public bool IsCalibrated => SampleCount > 0;
}

public sealed record AlertPolicy
{
    public decimal MonthlyBudgetVnd { get; init; } = 500_000m;
    public double MonthlyBudgetKwh { get; init; } = 200.0;
    public double PowerSpikeWatts { get; init; } = 450.0;
    public int SpikeDurationSeconds { get; init; } = 30;
    public int SensorDisconnectGraceSeconds { get; init; } = 15;
    public int CooldownMinutes { get; init; } = 30;
    public bool EnableToast { get; init; } = true;
    public bool EnableTrayBalloon { get; init; } = true;
}

public sealed record AppSettings
{
    public string Language { get; init; } = "vi-VN";
    public ThemePreference Theme { get; init; } = ThemePreference.Dark;
    public bool ReduceMotion { get; init; } = false;
    public bool ReduceMotionInFullscreenGame { get; init; } = true;
    public SamplingPolicy SamplingPolicy { get; init; } = SamplingPolicy.Sec1;
    public bool AutoStartService { get; init; } = false;
    public bool MinimizeToTray { get; init; } = true;
    public bool ShowMiniMonitor { get; init; } = false;
    public int BillingCycleStartDay { get; init; } = 1;
    public decimal BaseHouseholdMonthlyKwh { get; init; } = 0m;
    public BillingCalculationMode BillingMode { get; init; } = BillingCalculationMode.EvnProgressive;
    public decimal FixedRateVnd { get; init; } = 3000m;
    public bool IncludeVat { get; init; } = true;
    public int RawRetentionDays { get; init; } = 7;
    public int MinuteRetentionDays { get; init; } = 90;
    public int HourRetentionDays { get; init; } = 730;
    public int AppRetentionDays { get; init; } = 30;
    public PowerModelConfig PowerModel { get; init; } = new();
    public SmartMeterConfig SmartMeter { get; init; } = new();
    public AlertPolicy Alerts { get; init; } = new();
    public bool IsAdvancedMode { get; init; } = false;
    public bool FirstRunCompleted { get; init; } = false;
    public bool CloseUiFreesMemory { get; init; } = true;
}
