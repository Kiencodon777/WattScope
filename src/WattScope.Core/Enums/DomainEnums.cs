namespace WattScope.Core.Enums;

public enum ComponentCategory
{
    CpuPackage = 0,
    CpuCore = 1,
    CpuUncore = 2,
    CpuIGpu = 3,
    CpuDram = 4,
    Ram = 5,
    GpuBoard = 6,
    GpuCore = 7,
    GpuVram = 8,
    GpuFan = 9,
    Motherboard = 10,
    Vrm = 11,
    PcieDevice = 12,
    StorageNvme = 13,
    StorageSataSsd = 14,
    StorageHdd = 15,
    StorageExternal = 16,
    CoolingFan = 17,
    CoolingPump = 18,
    Monitor = 19,
    PeripheralInternal = 20,
    PeripheralExternal = 21,
    Psu = 22,
    SmartMeter = 23,
    Ups = 24,
    ExternalDevice = 25,
    SystemTotal = 26
}

public enum MeasurementScope
{
    Component = 0,
    CpuPackage = 1,
    CpuCore = 2,
    CpuUncore = 3,
    CpuDram = 4,
    GpuBoard = 5,
    GpuCore = 6,
    GpuVram = 7,
    GpuFan = 8,
    SystemDc = 9,
    PcAc = 10,
    WholeSetupAc = 11,
    MonitorAc = 12,
    ExternalDeviceAc = 13
}

public enum MeasurementType
{
    ExternalMeasured = 0,
    HardwareReported = 1,
    Estimated = 2,
    UserConfigured = 3,
    Unavailable = 4
}

public enum ConfidenceLevel
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

public enum SensorStatus
{
    Ok = 0,
    Stale = 1,
    Disconnected = 2,
    Sleeping = 3,
    RequiresAdmin = 4,
    Unsupported = 5,
    Faulted = 6
}

public enum SensorAvailability
{
    Available = 0,
    EstimatedOnly = 1,
    RequiresAdmin = 2,
    Sleeping = 3,
    Unsupported = 4,
    Error = 5
}

public enum OperatingMode
{
    SoftwareEstimation = 0,
    HardwareMeasurement = 1,
    HybridCalibration = 2
}

public enum PsuEfficiencyTier
{
    Uncertified = 0,
    Standard80Plus = 1,
    Bronze80Plus = 2,
    Silver80Plus = 3,
    Gold80Plus = 4,
    Platinum80Plus = 5,
    Titanium80Plus = 6,
    DirectTelemetry = 7,
    Calibrated = 8
}

public enum SamplingPolicy
{
    Ms500 = 0,
    Sec1 = 1,
    Sec2 = 2,
    Sec5 = 3,
    Adaptive = 4,
    LowPower = 5
}

public enum IntegrationMethod
{
    Trapezoidal = 0,
    HardwareCounter = 1,
    CounterWrapped = 2,
    GapSkipped = 3
}

public enum EnergyGapReason
{
    SleepOrHibernate = 0,
    ShutdownOrRestart = 1,
    CrashOrPowerLoss = 2,
    SensorDisconnected = 3,
    SmartMeterOffline = 4,
    MonitoringPaused = 5
}

public enum PowerTransitionKind
{
    Suspend = 0,
    Resume = 1,
    CleanShutdown = 2,
    Startup = 3
}

public enum TariffSourceKind
{
    EmbeddedReferenceSeed = 0,
    OfficialWebVerified = 1,
    UserCustomManifest = 2,
    FixedRate = 3,
    AverageReferenceRate = 4
}

public enum TariffUpdateStatus
{
    Updated = 0,
    AlreadyUpToDate = 1,
    UnverifiedRejected = 2,
    OfflineCachedFallback = 3,
    Failed = 4
}

public enum BillingCalculationMode
{
    EvnProgressive = 0,
    FixedRate = 1,
    AverageReference = 2,
    HouseholdIncremental = 3
}

public enum SmartMeterProviderType
{
    MqttGeneric = 0,
    HomeAssistant = 1,
    ShellyGen2 = 2,
    Tapo = 3,
    EspHome = 4,
    UsbHidUps = 5,
    DigitalPsu = 6
}

public enum SmartMeterPlugScope
{
    WholeSetupAc = 0,
    PcAcOnly = 1
}

public enum AlertKind
{
    Budget80 = 0,
    Budget100 = 1,
    PowerSpike = 2,
    SensorDisconnected = 3,
    TariffUpdated = 4,
    DatabaseIntegrity = 5,
    SmartMeterOffline = 6
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum PowerStateKind
{
    Unknown = 0,
    Idle = 1,
    BrowsingOrOffice = 2,
    GamingOr3D = 3,
    RenderingOrCompute = 4,
    SleepOrStandby = 5
}

public enum TimelineResolution
{
    Raw = 0,
    Minute = 1,
    Hour = 2,
    Day = 3
}

public enum ExportFormat
{
    Csv = 0,
    Json = 1,
    ExcelXlsx = 2,
    Pdf = 3
}

public enum ThemePreference
{
    Dark = 0,
    Light = 1,
    System = 2
}
