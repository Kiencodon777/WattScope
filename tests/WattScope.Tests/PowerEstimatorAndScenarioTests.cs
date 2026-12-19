using System.Net;
using System.Net.Http;
using System.Text;
using WattScope.Calibration;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Hardware;
using WattScope.PowerEstimator;
using WattScope.SmartMeter;
using WattScope.Telemetry;
using Xunit;

namespace WattScope.Tests;

/// <summary>
/// Test-only deterministic simulated hardware provider. Strictly isolated to WattScope.Tests
/// and never registered in production DI.
/// </summary>
internal sealed class SimulatedSensorProvider : IHardwareSensorProvider
{
    private readonly Func<IReadOnlyList<TelemetrySample>> _sampleFactory;
    private readonly bool _throwOnPoll;

    public string Name { get; }
    public int Priority { get; }
    public int PollCount { get; private set; }
    public int TopologyRefreshCount { get; private set; }

    public SimulatedSensorProvider(
        string name,
        int priority,
        Func<IReadOnlyList<TelemetrySample>> sampleFactory,
        bool throwOnPoll = false)
    {
        Name = name;
        Priority = priority;
        _sampleFactory = sampleFactory;
        _throwOnPoll = throwOnPoll;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var samples = _sampleFactory();
        var caps = samples.Select(s => new SensorCapabilityEntry(
            Name,
            s.DeviceId,
            s.SensorName,
            s.Category,
            s.MeasurementScope,
            TelemetryNormalizer.MapAvailability(s.Status, s.MeasurementType),
            s.DiagnosticDetail ?? s.Status.ToString())).ToList();
        return Task.FromResult<IReadOnlyList<SensorCapabilityEntry>>(caps);
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        PollCount++;
        if (_throwOnPoll)
        {
            throw new InvalidOperationException($"Simulated fault in {Name}");
        }
        return Task.FromResult(_sampleFactory());
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        TopologyRefreshCount++;
        return Task.CompletedTask;
    }
}

internal sealed class StubSecretStore : ISmartMeterSecretStore
{
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
    public bool IsServiceMode => false;
    public void SaveSecret(string secretKey, string secretValue) => _secrets[secretKey] = secretValue;
    public string? LoadSecret(string secretKey) => _secrets.TryGetValue(secretKey, out var v) ? v : null;
    public void DeleteSecret(string secretKey) => _secrets.Remove(secretKey);
}

internal sealed class MockHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(_responder(request));
}

public sealed class PowerEstimatorAndScenarioTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);
    private readonly TelemetryNormalizer _normalizer = new();
    private readonly PowerBreakdownEstimator _estimator = new();

    private static TelemetrySample Sample(
        string sensorId,
        string deviceId,
        ComponentCategory category,
        MeasurementScope scope,
        double? watts,
        MeasurementType type = MeasurementType.HardwareReported,
        SensorStatus status = SensorStatus.Ok,
        string provider = "SimProvider",
        DateTimeOffset? tsUtc = null,
        IReadOnlyDictionary<string, double>? extra = null,
        double? va = null,
        double? pf = null) => new()
    {
        DeviceId = deviceId,
        ComponentId = deviceId,
        SensorId = sensorId,
        SensorName = sensorId,
        Provider = provider,
        Category = category,
        TimestampUtc = tsUtc ?? NowUtc,
        MonotonicTicks = 1_000_000L,
        PowerWatts = watts,
        ApparentPowerVa = va,
        PowerFactor = pf,
        MeasurementScope = scope,
        MeasurementType = type,
        Confidence = type == MeasurementType.Unavailable ? ConfidenceInfo.None("Unavailable") : ConfidenceInfo.High(),
        SampleAge = TimeSpan.Zero,
        Status = status,
        ExtraMetrics = extra
    };

    [Fact]
    public void NoDedicatedGpu_IgpuOnly_DeduplicatesIGpuWhenCpuPackageActive()
    {
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 42.0),
            Sample("cpu:pp1", "cpu0", ComponentCategory.CpuIGpu, MeasurementScope.CpuUncore, 8.0)
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        Assert.Contains("cpu:pp1", breakdown.ExcludedSensorIds);
        Assert.Equal(42.0, breakdown.PDcWatts, precision: 3);
    }

    [Fact]
    public void MultiGpu_SleepingD3DgpuStaysAsleepAndActiveGpuIsCounted()
    {
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 35.0),
            Sample("gpu:dgpu-active", "gpu1", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, 115.0),
            Sample("gpu:dgpu-sleeping", "gpu2", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, null,
                MeasurementType.Unavailable, SensorStatus.Sleeping)
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var sleepingCap = Assert.Single(norm.Capabilities, c => c.DeviceId == "gpu2");
        Assert.Equal(SensorAvailability.Sleeping, sleepingCap.Availability);

        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());
        Assert.Equal(150.0, breakdown.PDcWatts, precision: 3);
    }

    [Fact]
    public void IntelAndAmdCpuOverlapDeduplication_ExcludesCoresAndIncludedDram()
    {
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 65.0),
            Sample("cpu:pp0", "cpu0", ComponentCategory.CpuCore, MeasurementScope.CpuCore, 45.0),
            Sample("cpu:pp1", "cpu0", ComponentCategory.CpuUncore, MeasurementScope.CpuUncore, 10.0),
            Sample("cpu:dram-included", "cpu0", ComponentCategory.CpuDram, MeasurementScope.CpuDram, 5.0,
                extra: new Dictionary<string, double> { ["included_in_pkg"] = 1.0 }),
            Sample("ram:est", "ram0", ComponentCategory.Ram, MeasurementScope.Component, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported,
                extra: new Dictionary<string, double> { ["dimm_count"] = 2, ["ddr_gen"] = 4, ["mem_util"] = 0.25 })
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        Assert.Contains("cpu:pp0", breakdown.ExcludedSensorIds);
        Assert.Contains("cpu:pp1", breakdown.ExcludedSensorIds);
        Assert.Contains("cpu:dram-included", breakdown.ExcludedSensorIds);
        Assert.DoesNotContain("ram:est", breakdown.ExcludedSensorIds);

        // RAM estimated: 2 * (1.0 + 2.2 * 0.25) = 3.1 W; total DC = 65 + 3.1 = 68.1 W
        Assert.Equal(68.1, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void MissingCpuAndGpuSensors_NeverReportZeroWattsOrRawTdp()
    {
        // Case A: GPU power shunt unsupported (like GTX 1050 Ti), auxiliary metrics present -> bounded Estimated, never 0W, never raw 75W TDP
        var gtx1050TiMetrics = new Dictionary<string, double>
        {
            ["power_limit_w"] = 75.0,
            ["gpu_util"] = 0.40,
            ["clock_ratio"] = 0.60
        };
        var raw = new[]
        {
            Sample("cpu:missing", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported),
            Sample("gpu:1050ti", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported, extra: gtx1050TiMetrics)
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        var gpuOut = Assert.Single(breakdown.ComponentSamples, s => s.SensorId == "gpu:1050ti");
        Assert.Equal(MeasurementType.Estimated, gpuOut.MeasurementType);
        Assert.NotNull(gpuOut.PowerWatts);
        Assert.InRange(gpuOut.PowerWatts!.Value, 7.5, 74.99); // Never 0W and never raw 75W TDP at 40% util
        Assert.Equal(MeasurementType.Estimated, breakdown.OverallMeasurementType);

        // Case B: Completely missing CPU and GPU with no auxiliary metrics -> OverallMeasurementType == Unavailable
        var allMissing = new[]
        {
            Sample("cpu:missing", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported),
            Sample("gpu:missing", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported)
        };
        var normMissing = _normalizer.Normalize(allMissing, TimeSpan.FromSeconds(1), NowUtc);
        var breakdownMissing = _estimator.ComputePowerBreakdown(normMissing.Samples, new PowerModelConfig());

        Assert.Equal(MeasurementType.Unavailable, breakdownMissing.OverallMeasurementType);
        Assert.Equal(0.0, breakdownMissing.PDcWatts);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-5.0)]
    [InlineData(15000.0)]
    public void FaultedSensorReadings_MarkedFaultedAndExcludedWithoutZeroing(double corruptWatts)
    {
        var raw = new[]
        {
            Sample("cpu:bad", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, corruptWatts)
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var s = Assert.Single(norm.Samples);
        Assert.Equal(SensorStatus.Faulted, s.Status);
        Assert.Equal(MeasurementType.Unavailable, s.MeasurementType);
        Assert.Null(s.PowerWatts);

        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());
        Assert.Equal(MeasurementType.Unavailable, breakdown.OverallMeasurementType);
    }

    [Fact]
    public void StaleSensor_SampleAgeExceedsThreshold_MarkedStaleAndExcluded()
    {
        // SampleInterval = 2s -> staleThreshold = max(5s, 3*2s) = 6s. Age = 7s -> Stale
        var raw = new[]
        {
            Sample("cpu:stale", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 80.0,
                tsUtc: NowUtc.AddSeconds(-7))
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(2), NowUtc);
        var s = Assert.Single(norm.Samples);
        Assert.Equal(SensorStatus.Stale, s.Status);

        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());
        Assert.Equal(MeasurementType.Unavailable, breakdown.OverallMeasurementType);
        Assert.Equal(0.0, breakdown.PDcWatts);
    }

    [Fact]
    public async Task NonAdminFallback_AndProviderFaultIsolation_ViaCompositeHardwareProvider()
    {
        var adminBlockedProvider = new SimulatedSensorProvider(
            "AdminOnlyDriver",
            priority: 100,
            () => [Sample("lhm:cpu", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, null,
                MeasurementType.Unavailable, SensorStatus.RequiresAdmin, provider: "AdminOnlyDriver")]);

        var emiNonAdminProvider = new SimulatedSensorProvider(
            "WindowsEnergyMeter",
            priority: 90,
            () => [Sample("emi:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 38.5,
                MeasurementType.HardwareReported, SensorStatus.Ok, provider: "WindowsEnergyMeter")]);

        var throwingProvider = new SimulatedSensorProvider(
            "CrashingDriver",
            priority: 80,
            () => Array.Empty<TelemetrySample>(),
            throwOnPoll: true);

        using var composite = new CompositeHardwareProvider([adminBlockedProvider, emiNonAdminProvider, throwingProvider]);
        await composite.InitializeAsync();
        var polled = await composite.PollAsync();

        var norm = _normalizer.Normalize(polled, TimeSpan.FromSeconds(1), NowUtc);
        Assert.Contains(norm.Capabilities, c => c.ProviderName == "AdminOnlyDriver" && c.Availability == SensorAvailability.RequiresAdmin);
        Assert.Contains(norm.Capabilities, c => c.ProviderName == "WindowsEnergyMeter" && c.Availability == SensorAvailability.Available);
        Assert.Contains(norm.Capabilities, c => c.ProviderName == "CrashingDriver" && c.Availability == SensorAvailability.Error);

        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());
        Assert.Equal(38.5, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void GpuTdrRecovery_TopologyAndFaultTrackerTracksAndClearsFaultStreaks()
    {
        var tracker = new TopologyAndFaultTracker();

        // Cycle 1: GPU healthy
        var d1 = tracker.Update([Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, 100.0, provider: "NvmlGpuProvider")]);
        Assert.False(d1.HasTopologyChange);
        Assert.Equal(0, d1.ConsecutiveProviderFaults["NvmlGpuProvider"]);

        // Cycle 2 & 3: GPU lost (TDR)
        var d2 = tracker.Update([Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, null,
            MeasurementType.Unavailable, SensorStatus.Disconnected, provider: "NvmlGpuProvider")]);
        var d3 = tracker.Update([Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, null,
            MeasurementType.Unavailable, SensorStatus.Disconnected, provider: "NvmlGpuProvider")]);
        Assert.Equal(2, d3.ConsecutiveProviderFaults["NvmlGpuProvider"]);

        // Cycle 4: TDR recovered + new hot-plugged monitor
        var d4 = tracker.Update([
            Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, 95.0, provider: "NvmlGpuProvider"),
            Sample("mon:1", "mon1", ComponentCategory.Monitor, MeasurementScope.MonitorAc, 24.0, provider: "DdcCiMonitorProvider")
        ]);
        Assert.True(d4.HasTopologyChange);
        Assert.Contains("mon1", d4.AddedDeviceIds);
        Assert.Equal(0, d4.ConsecutiveProviderFaults["NvmlGpuProvider"]);
    }

    [Fact]
    public void MeasurementScopeOverlap_GpuBoardAndWholeSystemAcNeverDoubleCount()
    {
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 55.0),
            Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, 140.0),
            Sample("gpu:core", "gpu0", ComponentCategory.GpuCore, MeasurementScope.GpuCore, 110.0),
            Sample("gpu:vram", "gpu0", ComponentCategory.GpuVram, MeasurementScope.GpuVram, 22.0),
            Sample("gpu:fan", "gpu0", ComponentCategory.GpuFan, MeasurementScope.GpuFan, 4.0),
            Sample("fan:gpu-labeled", "gpu0", ComponentCategory.CoolingFan, MeasurementScope.GpuFan, 3.5),
            Sample("fan:case", "fan1", ComponentCategory.CoolingFan, MeasurementScope.Component, 2.0),
            Sample("plug:whole", "plug0", ComponentCategory.SmartMeter, MeasurementScope.WholeSetupAc, 260.0,
                MeasurementType.ExternalMeasured),
            Sample("mon:0", "mon0", ComponentCategory.Monitor, MeasurementScope.MonitorAc, 28.0,
                MeasurementType.UserConfigured)
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);

        // Software Estimation: GPU sub-components excluded; case fan included => PDc = 55 + 140 + 2 = 197 W
        var sw = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig
        {
            OperatingMode = OperatingMode.SoftwareEstimation
        });
        Assert.Contains("gpu:core", sw.ExcludedSensorIds);
        Assert.Contains("gpu:vram", sw.ExcludedSensorIds);
        Assert.Contains("gpu:fan", sw.ExcludedSensorIds);
        Assert.Equal(197.0, sw.PDcWatts, precision: 2);

        // Hardware Measurement (WholeSetupAc = 260 W): internal components NEVER summed onto PTotalWatts
        var hw = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig
        {
            OperatingMode = OperatingMode.HardwareMeasurement
        });
        Assert.Equal(260.0, hw.PTotalWatts, precision: 2);
        Assert.Equal(28.0, hw.PMonitorsWatts, precision: 2);
        Assert.Equal(232.0, hw.PPcAcWatts, precision: 2);
        Assert.Equal(MeasurementType.ExternalMeasured, hw.OverallMeasurementType);
    }

    [Fact]
    public async Task SmartMeter_VaVsWattsVsPfRules_AndOfflineDisconnectCounterReset()
    {
        var secrets = new StubSecretStore();
        secrets.SaveSecret("ha-token", "test-token");

        // 1) VA + PF reported (no W) -> W = VA * PF, ExternalMeasured
        var haClientVaPf = new HomeAssistantSmartMeterClient(secrets, new HttpClient(new MockHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"state":"250","attributes":{"unit_of_measurement":"VA","power_factor":0.92,"energy_wh":1500}}""",
                    Encoding.UTF8, "application/json")
            })));

        var cfg = new SmartMeterConfig
        {
            Enabled = true,
            ProviderType = SmartMeterProviderType.HomeAssistant,
            PlugScope = SmartMeterPlugScope.WholeSetupAc,
            Endpoint = "http://localhost:8123",
            TopicOrEntityId = "sensor.pc_power",
            SecretKey = "ha-token",
            AllowAssumedPowerFactor = true,
            AssumedPowerFactor = 0.90
        };

        var sVaPf = await haClientVaPf.PollAsync(cfg);
        Assert.Equal(230.0, sVaPf.PowerWatts!.Value, precision: 3);
        Assert.Equal(MeasurementType.ExternalMeasured, sVaPf.MeasurementType);

        // 2) VA only, AllowAssumedPowerFactor = true -> Estimated (250 * 0.90 = 225W), never 250W
        var haClientVaOnly = new HomeAssistantSmartMeterClient(secrets, new HttpClient(new MockHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"state":"250","attributes":{"unit_of_measurement":"VA"}}""",
                    Encoding.UTF8, "application/json")
            })));

        var sVaAssumed = await haClientVaOnly.PollAsync(cfg);
        Assert.Equal(225.0, sVaAssumed.PowerWatts!.Value, precision: 3);
        Assert.Equal(MeasurementType.Estimated, sVaAssumed.MeasurementType);

        // 3) VA only, AllowAssumedPowerFactor = false -> Unavailable / Unsupported
        var sVaRejected = await haClientVaOnly.PollAsync(cfg with { AllowAssumedPowerFactor = false });
        Assert.Null(sVaRejected.PowerWatts);
        Assert.Equal(MeasurementType.Unavailable, sVaRejected.MeasurementType);
        Assert.Equal(SensorStatus.Unsupported, sVaRejected.Status);

        // 4) Offline disconnect / counter reset via SyncOfflineEnergy
        var t1 = NowUtc;
        var t2 = NowUtc.AddMinutes(30);
        var normalSync = haClientVaOnly.SyncOfflineEnergy(1000.0, 1250.0, t1, t2);
        Assert.Equal(IntegrationMethod.HardwareCounter, normalSync.IntegrationMethod);
        Assert.Equal(0.25, normalSync.DeltaKwh, precision: 6);

        var resetSync = haClientVaOnly.SyncOfflineEnergy(1250.0, 12.0, t1, t2);
        Assert.True(resetSync.CounterResetDetected);
        Assert.Equal(IntegrationMethod.GapSkipped, resetSync.IntegrationMethod);
        Assert.Equal(0.0, resetSync.DeltaKwh);
        Assert.Equal(EnergyGapReason.SmartMeterOffline, resetSync.GapRecord!.Reason);
    }

    [Theory]
    [InlineData(PsuEfficiencyTier.Uncertified, 0.75)]
    [InlineData(PsuEfficiencyTier.Standard80Plus, 0.80)]
    [InlineData(PsuEfficiencyTier.Bronze80Plus, 0.85)]
    [InlineData(PsuEfficiencyTier.Silver80Plus, 0.88)]
    [InlineData(PsuEfficiencyTier.Gold80Plus, 0.90)]
    [InlineData(PsuEfficiencyTier.Platinum80Plus, 0.92)]
    [InlineData(PsuEfficiencyTier.Titanium80Plus, 0.94)]
    public void PsuCurveInterpolation_All80PlusTiers_Exact50PercentAnchor(PsuEfficiencyTier tier, double expectedEta)
    {
        var cfg = new PsuConfig { RatedWatts = 600.0, EfficiencyTier = tier, IsUserConfigured = true };
        var (load, eta) = PsuEfficiencyModel.Evaluate(300.0, cfg);

        Assert.Equal(0.50, load, precision: 6);
        Assert.Equal(expectedEta, eta, precision: 6);
    }

    [Fact]
    public void HybridCalibration_CalibrationServiceUpdatesProfileAndScalesAcPower()
    {
        var calService = new CalibrationService(new CalibrationServiceOptions { PsuRatedWatts = 550.0 });
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 100.0),
            Sample("gpu:board", "gpu0", ComponentCategory.GpuBoard, MeasurementScope.GpuBoard, 120.0)
        };

        var baseline = _estimator.ComputePowerBreakdown(raw, new PowerModelConfig());
        // External meter reads 275 W AC vs estimated PPcAcWatts (~259 W)
        var s1 = calService.ComputeCalibrationSample(baseline, externalPcAcWatts: 275.0, workloadTag: "Gaming");
        var s2 = calService.ComputeCalibrationSample(baseline, externalPcAcWatts: 277.0, workloadTag: "Gaming");

        var profile = calService.UpdateProfile(null, [s1, s2]);
        Assert.Equal("calibrated-v1", profile.Version);
        Assert.Equal(2, profile.SampleCount);
        Assert.True(profile.WorkloadScaleFactors.ContainsKey("Gaming"));

        var calibratedBreakdown = _estimator.ComputePowerBreakdown(raw, new PowerModelConfig
        {
            OperatingMode = OperatingMode.HybridCalibration,
            Psu = new PsuConfig { RatedWatts = 550.0, EfficiencyTier = PsuEfficiencyTier.Calibrated, IsUserConfigured = true }
        }, profile);

        Assert.Equal(OperatingMode.HybridCalibration, calibratedBreakdown.OperatingMode);

        // Verify CalibrationService convergence fix: calibrated PPcAcWatts must converge within <= 1% of external measured AC (276.0 W)
        double relativeError = Math.Abs(calibratedBreakdown.PPcAcWatts - 276.0) / 276.0;
        Assert.True(relativeError <= 0.01, $"Expected calibrated PPcAcWatts ({calibratedBreakdown.PPcAcWatts:F2} W) within 1% of 276.0 W (actual error {relativeError:P3}).");
        Assert.True(profile.MedianErrorPercent <= 1.0);
    }

    [Fact]
    public void CrossProviderCpuPackageDeduplication_ExcludesLhmWhenWindowsEnergyMeterActive()
    {
        var raw = new[]
        {
            Sample("emi:RAPL_Package0_PKG:power", "emi:RAPL_Package0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 35.0,
                MeasurementType.HardwareReported, SensorStatus.Ok, provider: "WindowsEnergyMeter"),
            Sample("lhm:/intelcpu/0/power/0", "lhm:/intelcpu/0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 34.5,
                MeasurementType.HardwareReported, SensorStatus.Ok, provider: "LibreHardwareMonitor")
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        Assert.Contains("lhm:/intelcpu/0/power/0", breakdown.ExcludedSensorIds);
        Assert.DoesNotContain("emi:RAPL_Package0_PKG:power", breakdown.ExcludedSensorIds);
        Assert.Equal(35.0, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void CrossProviderGpuBoardDeduplication_CountsOnlyOneForSamePhysicalGpu()
    {
        var raw = new[]
        {
            new TelemetrySample
            {
                DeviceId = "gpu:nvidia:1C82:0000B97E",
                ComponentId = "gpu:nvidia:1C82:0000B97E",
                SensorId = "gpu:nvidia:1C82:0000B97E:nvml:board_power",
                SensorName = "NVIDIA GeForce GTX 1050 Ti (GPU Board Estimated)",
                Provider = "NvmlGpuProvider",
                Category = ComponentCategory.GpuBoard,
                TimestampUtc = NowUtc,
                MonotonicTicks = 1_000_000L,
                PowerWatts = 42.0,
                MeasurementScope = MeasurementScope.GpuBoard,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Medium(),
                Status = SensorStatus.Ok
            },
            new TelemetrySample
            {
                DeviceId = "lhm:/gpu-nvidia/0",
                ComponentId = "lhm:/gpu-nvidia/0/power/0",
                SensorId = "lhm:/gpu-nvidia/0/power/0",
                SensorName = "NVIDIA GeForce GTX 1050 Ti",
                Provider = "LibreHardwareMonitor",
                Category = ComponentCategory.GpuBoard,
                TimestampUtc = NowUtc,
                MonotonicTicks = 1_000_000L,
                PowerWatts = 44.0,
                MeasurementScope = MeasurementScope.GpuBoard,
                MeasurementType = MeasurementType.HardwareReported,
                Confidence = ConfidenceInfo.High(),
                Status = SensorStatus.Ok
            }
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        var excluded = new HashSet<string>(breakdown.ExcludedSensorIds, StringComparer.OrdinalIgnoreCase);
        var activeGpuBoards = breakdown.ComponentSamples
            .Where(s => s.Category == ComponentCategory.GpuBoard && !excluded.Contains(s.SensorId))
            .ToList();

        Assert.Single(activeGpuBoards);
        Assert.Single(excluded);
        Assert.Equal(activeGpuBoards[0].PowerWatts!.Value, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void CrossProviderSleepingStorageDeduplication_CountsOnlyOneForSamePhysicalDrive()
    {
        var raw = new[]
        {
            new TelemetrySample
            {
                DeviceId = "lhm:/hdd/0",
                ComponentId = "lhm:/hdd/0",
                SensorId = "lhm:/hdd/0:standby",
                SensorName = "ST3500312CS",
                Provider = "LibreHardwareMonitor",
                Category = ComponentCategory.StorageHdd,
                TimestampUtc = NowUtc,
                MonotonicTicks = 1_000_000L,
                PowerWatts = null,
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.Unavailable,
                Confidence = ConfidenceInfo.None("HDD sleeping"),
                Status = SensorStatus.Sleeping
            },
            new TelemetrySample
            {
                DeviceId = "inventory:disk:0",
                ComponentId = "inventory:disk:0",
                SensorId = "inventory:disk:0:power",
                SensorName = "ST3500312CS",
                Provider = "WmiInventoryProvider",
                Category = ComponentCategory.StorageHdd,
                TimestampUtc = NowUtc,
                MonotonicTicks = 1_000_000L,
                PowerWatts = null,
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.Unavailable,
                Confidence = ConfidenceInfo.None("HDD sleeping"),
                Status = SensorStatus.Sleeping
            }
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        Assert.Single(breakdown.ExcludedSensorIds);
        Assert.Equal(0.30, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void MotherboardVrmEstimation_AppliesKVrmOnWmiInventorySample()
    {
        // CPU = 50W, RAM = 5W => cpuAndRamDc = 55W.
        // Desktop chipset = 12W + k_vrm(0.08) * 55W (=4.4W) + 2 non-GPU PCIe slots * 2W (=4W) => 20.4W.
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 50.0),
            Sample("ram:0", "ram0", ComponentCategory.Ram, MeasurementScope.Component, 5.0, MeasurementType.Estimated),
            Sample("inventory:motherboard:estimated_power", "inventory:motherboard", ComponentCategory.Motherboard, MeasurementScope.Component, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported, provider: "WmiInventoryProvider",
                extra: new Dictionary<string, double>
                {
                    ["is_mobile"] = 0.0,
                    ["pcie_non_gpu_count"] = 2.0
                })
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, new PowerModelConfig());

        var mobo = Assert.Single(breakdown.ComponentSamples, s => s.Category == ComponentCategory.Motherboard);
        Assert.Equal(20.40, mobo.PowerWatts!.Value, precision: 2);
        Assert.Equal(MeasurementType.Estimated, mobo.MeasurementType);
        Assert.Equal(75.40, breakdown.PDcWatts, precision: 2);
    }

    [Fact]
    public void CoolingFanRpmAndDdcCiMonitorUserCalibration_AppliedCorrectly()
    {
        // Fan: 1000 / 2000 RPM => ratio 0.5 => 0.6 + 2.4 * (0.5)^2.2 = 1.12 W
        // Monitor: DDC/CI estimated 38W with display_active=1 & brightness=50%, overridden by UserCalibrated [10W..30W]
        //          => 10 + (0.5)^1.2 * 20 = 18.71 W, MeasurementType.UserConfigured
        var raw = new[]
        {
            Sample("fan:case", "fan0", ComponentCategory.CoolingFan, MeasurementScope.Component, null,
                MeasurementType.Unavailable, SensorStatus.Unsupported,
                extra: new Dictionary<string, double>
                {
                    ["fan_rpm"] = 1000.0,
                    ["max_rpm"] = 2000.0
                }),
            Sample("mon:0:ac", "monitor:msi_mp223:0", ComponentCategory.Monitor, MeasurementScope.MonitorAc, 38.0,
                MeasurementType.Estimated, SensorStatus.Ok, provider: "DdcCiMonitorProvider",
                extra: new Dictionary<string, double>
                {
                    ["display_active"] = 1.0,
                    ["brightness_pct"] = 50.0
                })
        };

        var cfg = new PowerModelConfig
        {
            Monitors =
            [
                new MonitorConfig
                {
                    MonitorId = "monitor:msi_mp223:0",
                    Name = "MSI MP223",
                    MinWatts = 10.0,
                    MaxWatts = 30.0,
                    StandbyWatts = 0.4,
                    UseDdcCi = true,
                    IsUserCalibrated = true
                }
            ]
        };

        var norm = _normalizer.Normalize(raw, TimeSpan.FromSeconds(1), NowUtc);
        var breakdown = _estimator.ComputePowerBreakdown(norm.Samples, cfg);

        var fan = Assert.Single(breakdown.ComponentSamples, s => s.Category == ComponentCategory.CoolingFan);
        Assert.Equal(Math.Round(0.6 + 2.4 * Math.Pow(0.5, 2.2), 2), fan.PowerWatts!.Value, precision: 2);

        var mon = Assert.Single(breakdown.ComponentSamples, s => s.Category == ComponentCategory.Monitor);
        Assert.Equal(MeasurementType.UserConfigured, mon.MeasurementType);
        Assert.Equal(Math.Round(10.0 + Math.Pow(0.5, 1.2) * 20.0, 2), mon.PowerWatts!.Value, precision: 2);
        Assert.Equal(mon.PowerWatts!.Value, breakdown.PMonitorsWatts, precision: 2);
    }

    [Fact]
    public void WattScopeFormatter_ViVnAndEnUs_FormatsCurrencyPowerEnergyDatesAndEnums()
    {
        Assert.Equal("158,4 W", WattScopeFormatter.FormatWatts(158.4, "vi-VN"));
        Assert.Equal("158.4 W", WattScopeFormatter.FormatWatts(158.4, "en-US"));

        Assert.Equal("0,489 kWh", WattScopeFormatter.FormatKwh(0.489, "vi-VN"));
        Assert.Equal("0.489 kWh", WattScopeFormatter.FormatKwh(0.489, "en-US"));

        Assert.Equal("1.250.000 đ", WattScopeFormatter.FormatVnd(1_250_000m, "vi-VN"));
        Assert.Equal("1.250.000 đ", WattScopeFormatter.FormatVnd(1_250_000.0, "vi-VN"));
        Assert.Equal("1,250,000 đ", WattScopeFormatter.FormatVnd(1_250_000m, "en-US"));

        // 2026-12-19 08:30:00Z == 2026-12-19 15:30 +07:00
        var utc = new DateTimeOffset(2026, 12, 19, 8, 30, 0, TimeSpan.Zero);
        Assert.Equal("19/12/2026", WattScopeFormatter.FormatDate(utc, "vi-VN"));
        Assert.Equal("15:30", WattScopeFormatter.FormatTime(utc, "vi-VN"));
        Assert.Equal("19/12/2026 15:30", WattScopeFormatter.FormatDateTime(utc, "vi-VN"));
        Assert.Equal("12/19/2026", WattScopeFormatter.FormatDate(utc, "en-US"));

        Assert.Equal("Đo thực tế", WattScopeFormatter.LocalizeMeasurementType(MeasurementType.ExternalMeasured, "vi-VN"));
        Assert.Equal("Cảm biến phần cứng", WattScopeFormatter.LocalizeMeasurementType(MeasurementType.HardwareReported, "vi-VN"));
        Assert.Equal("Ước tính", WattScopeFormatter.LocalizeMeasurementType(MeasurementType.Estimated, "vi-VN"));
        Assert.Equal("Chưa xác định", WattScopeFormatter.LocalizeMeasurementType(MeasurementType.Unavailable, "vi-VN"));

        Assert.Equal("Đang nghỉ", WattScopeFormatter.LocalizePowerState(PowerStateKind.Idle, "vi-VN"));
        Assert.Equal("Chơi game 3D", WattScopeFormatter.LocalizePowerState(PowerStateKind.GamingOr3D, "vi-VN"));
        Assert.Equal("Gaming / 3D", WattScopeFormatter.LocalizePowerState(PowerStateKind.GamingOr3D, "en-US"));
    }

    [Fact]
    public void MonitorProfileCatalog_AndGenericFallback_MatchMsiMp223And32WGeneric()
    {
        var mp223 = MonitorProfileCatalog.Match("MSI MP223");
        Assert.NotNull(mp223);
        Assert.Equal(8.5, mp223!.MinWatts, precision: 2);
        Assert.Equal(22.0, mp223.MaxWatts, precision: 2);
        Assert.Equal(0.5, mp223.StandbyWatts, precision: 2);

        // Uncalibrated MSI MP223 at 70% brightness => 8.5 + 0.7^1.2 * (22.0 - 8.5) ~= 17.30 W (never 38 W)
        var mp223Sample = new TelemetrySample
        {
            DeviceId = "monitor:msi_mp223:0",
            ComponentId = "monitor:msi_mp223:0",
            SensorId = "monitor:msi_mp223:0:ac_power",
            SensorName = "MSI MP223",
            Provider = "DdcCiMonitorProvider",
            Category = ComponentCategory.Monitor,
            TimestampUtc = NowUtc,
            MonotonicTicks = 1_000_000L,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.MonitorAc,
            MeasurementType = MeasurementType.Estimated,
            Confidence = ConfidenceInfo.Medium(),
            Status = SensorStatus.Ok,
            ExtraMetrics = new Dictionary<string, double>
            {
                ["brightness_pct"] = 70.0,
                ["screen_on"] = 1.0
            }
        };

        var breakdownMp223 = _estimator.ComputePowerBreakdown([mp223Sample], new PowerModelConfig());
        var estMp223 = Assert.Single(breakdownMp223.ComponentSamples);
        Assert.InRange(estMp223.PowerWatts!.Value, 16.0, 18.5);

        // Screen off -> 0.5 W standby
        var standbyBreakdown = _estimator.ComputePowerBreakdown(
            [mp223Sample with { Status = SensorStatus.Sleeping, ExtraMetrics = new Dictionary<string, double> { ["screen_on"] = 0.0 } }],
            new PowerModelConfig());
        Assert.Equal(0.5, standbyBreakdown.PMonitorsWatts, precision: 2);

        // Unknown generic monitor at 100% brightness => 32.0 W (not 38.0 W)
        var genericCfg = new MonitorConfig { MonitorId = "mon:generic", Name = "Generic Display" };
        Assert.Equal(12.0, genericCfg.MinWatts, precision: 2);
        Assert.Equal(32.0, genericCfg.MaxWatts, precision: 2);
        Assert.Equal(0.5, genericCfg.StandbyWatts, precision: 2);

        var genericSample = mp223Sample with
        {
            DeviceId = "mon:unknown",
            SensorId = "mon:unknown:ac",
            SensorName = "Unknown Office LCD 24",
            ExtraMetrics = new Dictionary<string, double> { ["brightness_pct"] = 100.0, ["screen_on"] = 1.0 }
        };
        var breakdownGeneric = _estimator.ComputePowerBreakdown([genericSample], new PowerModelConfig());
        Assert.Equal(32.0, breakdownGeneric.PMonitorsWatts, precision: 2);
    }

    [Fact]
    public void PsuV2Defaults_AndCalibrationProfileIsCalibrated_MatchV2Contracts()
    {
        var psu = new PsuConfig();
        Assert.Equal(450.0, psu.RatedWatts, precision: 2);
        Assert.Equal(PsuEfficiencyTier.Uncertified, psu.EfficiencyTier);
        Assert.False(psu.IsUserConfigured);
        Assert.Equal(450.0, PsuEfficiencyModel.DefaultRatedWatts, precision: 2);

        var uncalibrated = new CalibrationProfile { Version = "uncalibrated-v1", SampleCount = 0 };
        Assert.False(uncalibrated.IsCalibrated);

        var calibrated = uncalibrated with { Version = "calibrated-v1", SampleCount = 3 };
        Assert.True(calibrated.IsCalibrated);
    }

    [Fact]
    public void NvmlGpuProvider_RefinedUEffAndSampleFreshness_RemainStrictlyBounded()
    {
        // GTX 1050 Ti (pLimit = 75W): P_idle = 6.5W; light 2D desktop (~22% GPU, 10% mem, 0.92 clockRatio) -> realistic ~21-24W
        double lightW = NvmlGpuProvider.EstimateBoundedGpuWatts(
            pLimit: 75.0,
            utilGpuPct: 22.0,
            utilMemPct: 10.0,
            clockRatio: 0.92,
            out double pIdle,
            out double uEffLight);

        Assert.Equal(6.5, pIdle, precision: 2);
        Assert.InRange(lightW, 17.0, 26.0);
        Assert.InRange(uEffLight, 0.15, 0.35);

        // Full 3D load -> approaches enforced limit without exceeding 75W
        double heavyW = NvmlGpuProvider.EstimateBoundedGpuWatts(
            pLimit: 75.0,
            utilGpuPct: 100.0,
            utilMemPct: 90.0,
            clockRatio: 1.0,
            out _,
            out _);
        Assert.InRange(heavyW, 70.0, 75.0);

        // nvmlDeviceGetSamples freshness & bound verification
        ulong nowUs = 1_797_680_000_000_000UL;
        bool okFresh = NvmlGpuProvider.TrySelectFreshValidPowerSample(
            [(nowUs - 1_000_000UL, 24.5), (nowUs - 500_000UL, 26.2)],
            nowUs,
            pIdle: 6.5,
            pLimit: 75.0,
            out double selected,
            out ulong newestTs);
        Assert.True(okFresh);
        Assert.Equal(26.2, selected, precision: 2);
        Assert.Equal(nowUs - 500_000UL, newestTs);

        // Stale (> 5s) or out-of-bounds (< P_idle or > P_limit) rejected cleanly
        Assert.False(NvmlGpuProvider.TrySelectFreshValidPowerSample(
            [(nowUs - 6_500_000UL, 25.0), (nowUs - 100_000UL, 0.0), (nowUs - 100_000UL, 120.0)],
            nowUs,
            pIdle: 6.5,
            pLimit: 75.0,
            out _,
            out _));
    }

    [Fact]
    public void UncalibratedCalibrationProfile_SampleCountZero_EnforcesMinimumErrorMarginAndV2Assumption()
    {
        var raw = new[]
        {
            Sample("cpu:pkg", "cpu0", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, 40.0)
        };

        var emptyCalibration = new CalibrationProfile
        {
            Version = "uncalibrated-v1",
            SampleCount = 0
        };

        var breakdown = _estimator.ComputePowerBreakdown(raw, new PowerModelConfig(), emptyCalibration);

        Assert.True(breakdown.OverallConfidence.ErrorMarginPercent >= 12.0);
        Assert.Contains("450W (~72% efficiency)", breakdown.OverallConfidence.Assumptions);
        Assert.DoesNotContain("80 PLUS Bronze", breakdown.OverallConfidence.Assumptions);
        Assert.Contains("Using uncalibrated generic 450W (~72% efficiency) PSU efficiency curve assumption.", breakdown.DeduplicationNotes);
    }
}
