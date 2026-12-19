using System.Text.RegularExpressions;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.PowerEstimator;

/// <summary>
/// Implements overlap-safe power deduplication (both intra-provider and cross-provider),
/// grounded component fallback estimation, PSU efficiency conversion, Smart Meter VA/PF
/// resolution, and operating mode synthesis.
/// </summary>
public sealed partial class PowerBreakdownEstimator : IPowerEstimator
{
    [GeneratedRegex(@"(?:package|cpu|intelcpu|amdcpu)[/:_-]*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CpuSocketIndexRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    public PowerBreakdown ComputePowerBreakdown(
        IReadOnlyList<TelemetrySample> normalized,
        PowerModelConfig config,
        CalibrationProfile? calibration = null)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        ArgumentNullException.ThrowIfNull(config);

        var dedupNotes = new List<string>();
        var excludedIds = new List<string>();
        var processed = new List<TelemetrySample>(normalized.Count + config.Monitors.Count + config.ExternalDevices.Count);

        // Step 1: Sanitize readings and resolve Smart Meter VA/PF rules.
        foreach (var raw in normalized)
        {
            processed.Add(SanitizeAndResolveMeterSample(raw, config, dedupNotes));
        }

        var detectedMonitorCount = processed.Count(s => s.Category == ComponentCategory.Monitor);

        // Step 2: Estimate CPU/RAM/GPU/Storage/Cooling/Monitor samples where hardware W is absent,
        // and apply user-configured monitor calibration overrides on estimated DDC/CI samples.
        for (var i = 0; i < processed.Count; i++)
        {
            var s = processed[i];
            if (s.Category is ComponentCategory.Motherboard or ComponentCategory.Vrm)
            {
                continue; // Estimated/augmented with k_vrm*(P_cpu+P_ram) after CPU and RAM are resolved.
            }

            if (s.Category == ComponentCategory.Monitor &&
                s.MeasurementType == MeasurementType.Estimated &&
                s.Status is SensorStatus.Ok or SensorStatus.Sleeping &&
                ComponentPowerModels.FindMatchingMonitorConfig(s, config, detectedMonitorCount) is not null)
            {
                var calibratedMonitor = ComponentPowerModels.TryEstimateSample(s, config, 0.0, detectedMonitorCount);
                if (calibratedMonitor is not null)
                {
                    processed[i] = calibratedMonitor;
                }
                continue;
            }

            if (!HasUsableWatts(s))
            {
                var estimated = ComponentPowerModels.TryEstimateSample(s, config, 0.0, detectedMonitorCount);
                if (estimated is not null)
                {
                    processed[i] = estimated;
                }
            }
        }

        // Step 3: Cross-provider CPU deduplication (CpuPackage per normalized socket supersedes
        // duplicate CpuPackage across providers AND supersedes CpuCore / CpuUncore / CpuIGpu).
        var activeCpuPackageSockets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeCpuPackageDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cpuPackagesBySocket = processed
            .Where(s => s.Category == ComponentCategory.CpuPackage && HasUsableWatts(s))
            .GroupBy(GetCpuSocketKey, StringComparer.OrdinalIgnoreCase);

        foreach (var group in cpuPackagesBySocket)
        {
            var winner = SelectBestSample(group);
            activeCpuPackageSockets.Add(group.Key);
            activeCpuPackageDevices.Add(winner.DeviceId);
            foreach (var loser in group.Where(x => !ReferenceEquals(x, winner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded cross-provider CpuPackage '{loser.SensorId}' ({loser.Provider}); superseded by '{winner.SensorId}' ({winner.Provider}).");
            }
        }

        var hasAnyCpuPackage = activeCpuPackageSockets.Count > 0;
        var cpuIncludedSamples = new List<TelemetrySample>();
        var ramIncludedSamples = new List<TelemetrySample>();
        var candidateCpuDram = new List<TelemetrySample>();

        foreach (var s in processed)
        {
            if (s.Category == ComponentCategory.CpuPackage)
            {
                if (!excludedIds.Contains(s.SensorId, StringComparer.OrdinalIgnoreCase) && HasUsableWatts(s))
                {
                    cpuIncludedSamples.Add(s);
                }
                continue;
            }

            if (s.Category is ComponentCategory.CpuCore or ComponentCategory.CpuUncore or ComponentCategory.CpuIGpu)
            {
                var sameCpu = activeCpuPackageSockets.Contains(GetCpuSocketKey(s)) ||
                              activeCpuPackageDevices.Contains(s.DeviceId) ||
                              (hasAnyCpuPackage && (s.Category == ComponentCategory.CpuIGpu ||
                                                    s.MeasurementScope is MeasurementScope.CpuCore or MeasurementScope.CpuUncore));

                if (sameCpu)
                {
                    excludedIds.Add(s.SensorId);
                    dedupNotes.Add($"Excluded {s.Category} '{s.SensorId}' because active CpuPackage already encompasses this power domain.");
                    continue;
                }

                if (HasUsableWatts(s))
                {
                    cpuIncludedSamples.Add(s);
                }
                continue;
            }

            if (s.Category == ComponentCategory.CpuDram)
            {
                var includedInPkg = s.ExtraMetrics is not null &&
                                    s.ExtraMetrics.TryGetValue("included_in_pkg", out var flag) &&
                                    flag >= 0.5;
                if (includedInPkg && hasAnyCpuPackage)
                {
                    excludedIds.Add(s.SensorId);
                    dedupNotes.Add($"Excluded CpuDram '{s.SensorId}' because provider marked DRAM included in CpuPackage.");
                }
                else if (HasUsableWatts(s))
                {
                    candidateCpuDram.Add(s);
                }
            }
        }

        foreach (var dramGroup in candidateCpuDram.GroupBy(GetCpuSocketKey, StringComparer.OrdinalIgnoreCase))
        {
            var winner = SelectBestSample(dramGroup);
            ramIncludedSamples.Add(winner);
            foreach (var loser in dramGroup.Where(x => !ReferenceEquals(x, winner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded duplicate CpuDram '{loser.SensorId}' ({loser.Provider}); superseded by '{winner.SensorId}' ({winner.Provider}).");
            }
        }

        var hasHardwareDram = ramIncludedSamples.Count > 0;
        foreach (var s in processed.Where(x => x.Category == ComponentCategory.Ram))
        {
            if (hasHardwareDram)
            {
                excludedIds.Add(s.SensorId);
                dedupNotes.Add($"Excluded estimated Ram '{s.SensorId}' because separate CpuDram telemetry is active.");
            }
            else if (HasUsableWatts(s))
            {
                ramIncludedSamples.Add(s);
            }
        }

        var cpuAndRamDc = cpuIncludedSamples.Sum(x => x.PowerWatts!.Value) +
                          ramIncludedSamples.Sum(x => x.PowerWatts!.Value);

        // Step 4: Estimate or augment Motherboard/VRM samples with k_vrm*(P_cpu+P_ram) and deduplicate across providers.
        for (var i = 0; i < processed.Count; i++)
        {
            var s = processed[i];
            if (s.Category is not (ComponentCategory.Motherboard or ComponentCategory.Vrm))
            {
                continue;
            }

            var needsVrmAugmentation = !HasUsableWatts(s) ||
                                       (s.MeasurementType == MeasurementType.Estimated &&
                                        s.Status == SensorStatus.Ok &&
                                        s.ExtraMetrics is not null &&
                                        !(s.ExtraMetrics.TryGetValue("vrm_loss_applied", out var vrmApplied) && vrmApplied >= 0.5));

            if (needsVrmAugmentation)
            {
                var estimated = ComponentPowerModels.TryEstimateSample(s, config, cpuAndRamDc, detectedMonitorCount);
                if (estimated is not null)
                {
                    processed[i] = estimated;
                }
            }
        }

        var usableMobos = processed
            .Where(s => s.Category is ComponentCategory.Motherboard or ComponentCategory.Vrm && HasUsableWatts(s))
            .ToList();
        if (usableMobos.Count > 1)
        {
            var moboWinner = SelectBestSample(usableMobos);
            foreach (var loser in usableMobos.Where(x => !ReferenceEquals(x, moboWinner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded duplicate Motherboard/VRM '{loser.SensorId}' ({loser.Provider}); superseded by '{moboWinner.SensorId}' ({moboWinner.Provider}).");
            }
        }

        // Step 5: Cross-provider GPU correlation & deduplication (dedicated vendor provider > LHM;
        // GpuBoard supersedes GpuCore / GpuVram / GpuFan per physical GPU).
        var gpuSamples = processed.Where(s => IsGpuCategory(s.Category)).ToList();
        var gpuCanonicalBySample = CorrelatePhysicalGpus(gpuSamples);
        var activeGpuBoardCanonicals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sleepingVendorGpuCanonicals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in gpuSamples.Where(s => s.Category == ComponentCategory.GpuBoard &&
                                                s.Status == SensorStatus.Sleeping &&
                                                GetProviderRank(s.Provider) <= 2))
        {
            sleepingVendorGpuCanonicals.Add(gpuCanonicalBySample[g]);
        }

        var gpuBoardsByCanonical = gpuSamples
            .Where(s => s.Category == ComponentCategory.GpuBoard && HasUsableWatts(s))
            .GroupBy(s => gpuCanonicalBySample[s], StringComparer.OrdinalIgnoreCase);

        foreach (var group in gpuBoardsByCanonical)
        {
            if (sleepingVendorGpuCanonicals.Contains(group.Key))
            {
                foreach (var s in group)
                {
                    excludedIds.Add(s.SensorId);
                    dedupNotes.Add($"Excluded GPU reading '{s.SensorId}' ({s.Provider}) because dedicated GPU provider reported physical GPU '{group.Key}' sleeping (D3).");
                }
                continue;
            }

            var winner = SelectBestSample(group);
            activeGpuBoardCanonicals.Add(group.Key);
            foreach (var loser in group.Where(x => !ReferenceEquals(x, winner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded cross-provider GpuBoard '{loser.SensorId}' ({loser.Provider}); superseded by '{winner.SensorId}' ({winner.Provider}).");
            }
        }

        // Deduplicate sub-rails when no GpuBoard exists, or exclude them completely when GpuBoard is active.
        var fallbackCoreVramGroups = new Dictionary<(string Canonical, ComponentCategory Category), List<TelemetrySample>>();
        foreach (var s in gpuSamples)
        {
            if (s.Category is ComponentCategory.GpuCore or ComponentCategory.GpuVram or ComponentCategory.GpuFan)
            {
                if (s.Category == ComponentCategory.GpuFan)
                {
                    excludedIds.Add(s.SensorId);
                    dedupNotes.Add($"Excluded GpuFan '{s.SensorId}' from system/GPU sum to avoid double-counting board/cooling power.");
                    continue;
                }

                var canonical = gpuCanonicalBySample[s];
                if (sleepingVendorGpuCanonicals.Contains(canonical) || activeGpuBoardCanonicals.Contains(canonical))
                {
                    excludedIds.Add(s.SensorId);
                    dedupNotes.Add($"Excluded {s.Category} '{s.SensorId}' ({s.Provider}) because physical GPU '{canonical}' is covered by GpuBoard/Sleeping state.");
                    continue;
                }

                if (HasUsableWatts(s))
                {
                    var key = (canonical, s.Category);
                    if (!fallbackCoreVramGroups.TryGetValue(key, out var list))
                    {
                        list = [];
                        fallbackCoreVramGroups[key] = list;
                    }
                    list.Add(s);
                }
            }
        }

        foreach (var kvp in fallbackCoreVramGroups)
        {
            if (kvp.Value.Count <= 1)
            {
                continue;
            }

            var winner = SelectBestSample(kvp.Value);
            foreach (var loser in kvp.Value.Where(x => !ReferenceEquals(x, winner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded cross-provider {kvp.Key.Category} '{loser.SensorId}' ({loser.Provider}); superseded by '{winner.SensorId}' ({winner.Provider}).");
            }
        }

        // Exclude cooling fans explicitly belonging to GPU devices.
        var activeGpuDeviceIds = new HashSet<string>(
            gpuSamples.Where(s => activeGpuBoardCanonicals.Contains(gpuCanonicalBySample[s])).Select(s => s.DeviceId),
            StringComparer.OrdinalIgnoreCase);

        foreach (var s in processed.Where(x => x.Category == ComponentCategory.CoolingFan))
        {
            var looksLikeGpuFan = activeGpuDeviceIds.Contains(s.DeviceId) ||
                                  s.MeasurementScope == MeasurementScope.GpuFan ||
                                  s.SensorName.Contains("GPU Fan", StringComparison.OrdinalIgnoreCase);
            if (looksLikeGpuFan)
            {
                excludedIds.Add(s.SensorId);
                dedupNotes.Add($"Excluded GPU cooling fan '{s.SensorId}' from system cooling power.");
            }
        }

        // Step 5b: Cross-provider Storage deduplication (LHM vs WMI inventory for the same physical drive).
        var storageSamples = processed
            .Where(s => IsStorageCategory(s.Category) && HasUsableWatts(s))
            .ToList();
        var storageCanonicalBySample = CorrelateStorageDrives(storageSamples);

        foreach (var group in storageSamples.GroupBy(s => storageCanonicalBySample[s], StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() <= 1)
            {
                continue;
            }

            var winner = SelectBestStorageSample(group);
            foreach (var loser in group.Where(x => !ReferenceEquals(x, winner)))
            {
                excludedIds.Add(loser.SensorId);
                dedupNotes.Add($"Excluded duplicate storage sample '{loser.SensorId}' ({loser.Provider}); superseded by '{winner.SensorId}' ({winner.Provider}).");
            }
        }

        // Step 6: Append user-configured AIO pump, monitors, and external devices if not already present.
        if (config.ConfiguredAioPumpWatts > 0.0 &&
            !processed.Any(s => s.Category == ComponentCategory.CoolingPump && HasUsableWatts(s)))
        {
            processed.Add(new TelemetrySample
            {
                DeviceId = "config-cooling-pump",
                ComponentId = "aio-pump",
                SensorId = "config:aio-pump",
                SensorName = "Configured AIO Pump",
                Provider = "UserConfig",
                Category = ComponentCategory.CoolingPump,
                TimestampUtc = GetReferenceTimestamp(processed),
                MonotonicTicks = GetReferenceTicks(processed),
                PowerWatts = Math.Round(config.ConfiguredAioPumpWatts, 2),
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.UserConfigured,
                Confidence = ConfidenceInfo.Medium(20.0, "User-configured AIO pump power"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                CalibrationVersion = config.CalibrationVersion
            });
        }

        foreach (var mon in config.Monitors)
        {
            var alreadyDetected = processed.Any(s =>
                s.Category == ComponentCategory.Monitor &&
                ReferenceEquals(ComponentPowerModels.FindMatchingMonitorConfig(s, config, detectedMonitorCount), mon));

            if (!alreadyDetected && !mon.UseDdcCi)
            {
                var estWatts = mon.MinWatts + Math.Pow(0.70, 1.2) * Math.Max(0.0, mon.MaxWatts - mon.MinWatts);
                processed.Add(new TelemetrySample
                {
                    DeviceId = mon.MonitorId,
                    ComponentId = mon.MonitorId,
                    SensorId = $"config:monitor:{mon.MonitorId}",
                    SensorName = mon.Name,
                    Provider = "UserConfig",
                    Category = ComponentCategory.Monitor,
                    TimestampUtc = GetReferenceTimestamp(processed),
                    MonotonicTicks = GetReferenceTicks(processed),
                    PowerWatts = Math.Round(estWatts, 2),
                    MeasurementScope = MeasurementScope.MonitorAc,
                    MeasurementType = MeasurementType.UserConfigured,
                    Confidence = ConfidenceInfo.Medium(mon.IsUserCalibrated ? 10.0 : 25.0, "Configured monitor profile (DDC/CI disabled, assumed 70% brightness)"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok,
                    CalibrationVersion = config.CalibrationVersion
                });
            }
        }

        foreach (var ext in config.ExternalDevices.Where(d => d.Enabled && d.Watts > 0.0 && double.IsFinite(d.Watts)))
        {
            var alreadyPresent = processed.Any(s =>
                (s.Category is ComponentCategory.ExternalDevice or ComponentCategory.PeripheralExternal or ComponentCategory.Ups) &&
                string.Equals(s.DeviceId, ext.DeviceId, StringComparison.OrdinalIgnoreCase));

            if (!alreadyPresent)
            {
                processed.Add(new TelemetrySample
                {
                    DeviceId = ext.DeviceId,
                    ComponentId = ext.DeviceId,
                    SensorId = $"config:external:{ext.DeviceId}",
                    SensorName = ext.Name,
                    Provider = "UserConfig",
                    Category = ComponentCategory.ExternalDevice,
                    TimestampUtc = GetReferenceTimestamp(processed),
                    MonotonicTicks = GetReferenceTicks(processed),
                    PowerWatts = Math.Round(ext.Watts, 2),
                    MeasurementScope = MeasurementScope.ExternalDeviceAc,
                    MeasurementType = MeasurementType.UserConfigured,
                    Confidence = ConfidenceInfo.Medium(15.0, $"User-configured external device ({ext.CategoryLabel})"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok,
                    CalibrationVersion = config.CalibrationVersion
                });
            }
        }

        // Step 7: Sum internal DC, Monitors AC, External AC, and inspect External WholeSystem / PcAc meters.
        var excludedSet = new HashSet<string>(excludedIds, StringComparer.OrdinalIgnoreCase);

        var pDcWatts = 0.0;
        var pMonitorsWatts = 0.0;
        var pExternalWatts = 0.0;
        var internalUsableCount = 0;

        TelemetrySample? wholeSetupMeter = null;
        TelemetrySample? pcAcMeter = null;
        TelemetrySample? directPsuDc = null;

        foreach (var s in processed)
        {
            if (excludedSet.Contains(s.SensorId))
            {
                continue;
            }

            if (s.MeasurementScope == MeasurementScope.WholeSetupAc && HasUsableWatts(s))
            {
                wholeSetupMeter = wholeSetupMeter is null ? s : SelectBestSample([wholeSetupMeter, s]);
                continue;
            }

            if (s.MeasurementScope == MeasurementScope.PcAc && HasUsableWatts(s))
            {
                pcAcMeter = pcAcMeter is null ? s : SelectBestSample([pcAcMeter, s]);
                continue;
            }

            if (s.Category == ComponentCategory.Psu && s.MeasurementScope == MeasurementScope.SystemDc && HasUsableWatts(s))
            {
                directPsuDc = s;
                continue;
            }

            if (!HasUsableWatts(s))
            {
                continue;
            }

            if (s.Category == ComponentCategory.Monitor || s.MeasurementScope == MeasurementScope.MonitorAc)
            {
                pMonitorsWatts += s.PowerWatts!.Value;
            }
            else if (s.Category is ComponentCategory.PeripheralExternal or ComponentCategory.ExternalDevice or ComponentCategory.Ups ||
                     s.MeasurementScope == MeasurementScope.ExternalDeviceAc)
            {
                pExternalWatts += s.PowerWatts!.Value;
            }
            else if (IsInternalDcCategory(s.Category))
            {
                pDcWatts += s.PowerWatts!.Value;
                internalUsableCount++;
            }
        }

        if (directPsuDc is not null && pDcWatts <= 0.0)
        {
            pDcWatts = directPsuDc.PowerWatts!.Value;
            internalUsableCount++;
        }

        // Step 8: PSU curve and Operating Mode synthesis.
        var (loadFraction, psuEta) = PsuEfficiencyModel.Evaluate(pDcWatts, config.Psu, calibration);
        var pPcAcWatts = pDcWatts > 0.0 ? pDcWatts / psuEta : 0.0;

        if (!config.Psu.IsUserConfigured &&
            config.Psu.EfficiencyTier == PsuEfficiencyTier.Uncertified &&
            Math.Abs(config.Psu.RatedWatts - PsuEfficiencyModel.DefaultRatedWatts) < 0.1 &&
            calibration is not { SampleCount: > 0 })
        {
            dedupNotes.Add("Using uncalibrated generic 450W (~72% efficiency) PSU efficiency curve assumption.");
        }

        var activeMode = config.OperatingMode;
        if (activeMode == OperatingMode.HybridCalibration && calibration is not null && pPcAcWatts > 0.0)
        {
            var scale = ResolveWorkloadScaleFactor(calibration, loadFraction);
            if (Math.Abs(scale - 1.0) > 1e-4)
            {
                pPcAcWatts *= scale;
                dedupNotes.Add($"Applied HybridCalibration workload scale factor {scale:F3} (calibration v{calibration.Version}).");
            }
        }

        var pPsuLossWatts = Math.Max(0.0, pPcAcWatts - pDcWatts);
        var pTotalWatts = pPcAcWatts + pMonitorsWatts + pExternalWatts;

        var overallType = ResolveOverallInternalMeasurementType(processed, excludedSet, config, calibration, internalUsableCount);
        var overallConfidence = ComputeOverallConfidence(processed, excludedSet, config, calibration, overallType);

        if (activeMode == OperatingMode.HardwareMeasurement)
        {
            if (wholeSetupMeter is not null)
            {
                pTotalWatts = wholeSetupMeter.PowerWatts!.Value;
                pPcAcWatts = Math.Max(0.0, pTotalWatts - pMonitorsWatts - pExternalWatts);
                if (directPsuDc is not null && pcAcMeter is not null && pDcWatts > 0 && pPcAcWatts > pDcWatts)
                {
                    psuEta = Math.Clamp(pDcWatts / pPcAcWatts, 0.30, 0.99);
                }
                else if (pDcWatts > 0.0 && pPcAcWatts > 0.0)
                {
                    psuEta = Math.Clamp(pDcWatts / pPcAcWatts, 0.30, 0.99);
                }

                pPsuLossWatts = Math.Max(0.0, pPcAcWatts - pDcWatts);
                overallType = wholeSetupMeter.MeasurementType;
                overallConfidence = wholeSetupMeter.Confidence;
                dedupNotes.Add($"HardwareMeasurement WholeSetupAc '{wholeSetupMeter.SensorId}' supplies P_Total ({pTotalWatts:F1} W); internal sensors retained for component breakdown only without double-summing.");
            }
            else if (pcAcMeter is not null)
            {
                pPcAcWatts = pcAcMeter.PowerWatts!.Value;
                if (pDcWatts > 0.0 && pPcAcWatts > 0.0)
                {
                    psuEta = Math.Clamp(pDcWatts / pPcAcWatts, 0.30, 0.99);
                }

                pPsuLossWatts = Math.Max(0.0, pPcAcWatts - pDcWatts);
                pTotalWatts = pPcAcWatts + pMonitorsWatts + pExternalWatts;
                overallType = pcAcMeter.MeasurementType;
                overallConfidence = pcAcMeter.Confidence;
                dedupNotes.Add($"HardwareMeasurement PcAc '{pcAcMeter.SensorId}' supplies P_PC_AC ({pPcAcWatts:F1} W); internal P_DC sensors not summed onto AC rail.");
            }
            else
            {
                dedupNotes.Add("HardwareMeasurement mode active, but external Smart Meter reading is unavailable; falling back to PSU curve estimate.");
                if (overallType == MeasurementType.HardwareReported)
                {
                    overallType = MeasurementType.Estimated;
                }
            }
        }
        else if (pcAcMeter is not null && config.Psu.EfficiencyTier == PsuEfficiencyTier.DirectTelemetry)
        {
            pPcAcWatts = pcAcMeter.PowerWatts!.Value;
            if (pDcWatts > 0.0 && pPcAcWatts > 0.0)
            {
                psuEta = Math.Clamp(pDcWatts / pPcAcWatts, 0.30, 0.99);
            }
            pPsuLossWatts = Math.Max(0.0, pPcAcWatts - pDcWatts);
            pTotalWatts = pPcAcWatts + pMonitorsWatts + pExternalWatts;
            overallType = pcAcMeter.MeasurementType;
            overallConfidence = pcAcMeter.Confidence;
            dedupNotes.Add($"DirectTelemetry PSU AC input '{pcAcMeter.SensorId}' used for P_PC_AC.");
        }

        if (internalUsableCount == 0 && wholeSetupMeter is null && pcAcMeter is null && pMonitorsWatts <= 0.0 && pExternalWatts <= 0.0)
        {
            overallType = MeasurementType.Unavailable;
            overallConfidence = ConfidenceInfo.None("No valid hardware, external meter, or estimation telemetry available.");
        }

        return new PowerBreakdown
        {
            TimestampUtc = GetReferenceTimestamp(processed),
            MonotonicTicks = GetReferenceTicks(processed),
            PDcWatts = Math.Round(pDcWatts, 3),
            PPcAcWatts = Math.Round(pPcAcWatts, 3),
            PPsuLossWatts = Math.Round(pPsuLossWatts, 3),
            PMonitorsWatts = Math.Round(pMonitorsWatts, 3),
            PExternalWatts = Math.Round(pExternalWatts, 3),
            PTotalWatts = Math.Round(pTotalWatts, 3),
            PsuEfficiency = Math.Round(psuEta, 4),
            PsuLoadFraction = Math.Round(loadFraction, 4),
            OperatingMode = activeMode,
            DeduplicationNotes = dedupNotes,
            ExcludedSensorIds = excludedIds,
            ComponentSamples = processed,
            OverallMeasurementType = overallType,
            OverallConfidence = overallConfidence
        };
    }

    private static string GetCpuSocketKey(TelemetrySample s)
    {
        var candidates = new[] { s.DeviceId, s.ComponentId, s.SensorId };
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var match = CpuSocketIndexRegex().Match(candidate);
            if (match.Success)
            {
                return $"socket:{match.Groups[1].Value}";
            }
        }

        return "socket:0";
    }

    private static Dictionary<TelemetrySample, string> CorrelatePhysicalGpus(IReadOnlyList<TelemetrySample> gpuSamples)
    {
        var result = new Dictionary<TelemetrySample, string>(ReferenceEqualityComparer.Instance);
        if (gpuSamples.Count == 0)
        {
            return result;
        }

        // Group distinct (Provider, DeviceId) pairs first so same-provider multi-GPU stays strictly separate.
        var deviceGroups = gpuSamples
            .GroupBy(s => (Provider: s.Provider ?? string.Empty, DeviceId: s.DeviceId ?? string.Empty))
            .Select(g => new
            {
                g.Key.Provider,
                g.Key.DeviceId,
                Samples = g.ToList(),
                ProviderRank = GetProviderRank(g.Key.Provider),
                Vendor = InferGpuVendor(g.First()),
                NormalizedModel = NormalizeGpuModelName(g.First().SensorName),
                PciKey = ExtractPciSlotKey(g.First().ExtraMetrics)
            })
            .OrderBy(d => d.ProviderRank)
            .ThenBy(d => d.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var canonicalAnchors = new List<(string CanonicalKey, string Provider, string Vendor, string NormalizedModel, string? PciKey)>();

        foreach (var dev in deviceGroups)
        {
            string? matchedCanonical = null;

            // Only correlate across DIFFERENT providers (same provider distinct DeviceIds are separate physical GPUs).
            var crossProviderAnchors = canonicalAnchors
                .Where(a => !string.Equals(a.Provider, dev.Provider, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // 1. Exact PCI bus/slot match
            if (dev.PciKey is not null)
            {
                var pciMatch = crossProviderAnchors.FirstOrDefault(a =>
                    a.PciKey is not null && string.Equals(a.PciKey, dev.PciKey, StringComparison.OrdinalIgnoreCase));
                if (pciMatch.CanonicalKey is not null)
                {
                    matchedCanonical = pciMatch.CanonicalKey;
                }
            }

            // 2. Normalized GPU model name match
            if (matchedCanonical is null && dev.NormalizedModel.Length >= 4)
            {
                var nameMatch = crossProviderAnchors.FirstOrDefault(a =>
                    a.NormalizedModel.Length >= 4 &&
                    (string.Equals(a.NormalizedModel, dev.NormalizedModel, StringComparison.OrdinalIgnoreCase) ||
                     a.NormalizedModel.Contains(dev.NormalizedModel, StringComparison.OrdinalIgnoreCase) ||
                     dev.NormalizedModel.Contains(a.NormalizedModel, StringComparison.OrdinalIgnoreCase)));
                if (nameMatch.CanonicalKey is not null)
                {
                    matchedCanonical = nameMatch.CanonicalKey;
                }
            }

            // 3. Same vendor single-GPU or matching ordinal index fallback
            if (matchedCanonical is null && !string.IsNullOrEmpty(dev.Vendor))
            {
                var sameVendorInThisProvider = deviceGroups
                    .Where(x => string.Equals(x.Provider, dev.Provider, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Vendor, dev.Vendor, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var myVendorOrdinal = sameVendorInThisProvider.IndexOf(dev);

                var sameVendorAnchors = crossProviderAnchors
                    .Where(a => string.Equals(a.Vendor, dev.Vendor, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (sameVendorAnchors.Count == 1 && sameVendorInThisProvider.Count == 1)
                {
                    matchedCanonical = sameVendorAnchors[0].CanonicalKey;
                }
                else if (myVendorOrdinal >= 0 && myVendorOrdinal < sameVendorAnchors.Count)
                {
                    matchedCanonical = sameVendorAnchors[myVendorOrdinal].CanonicalKey;
                }
            }

            var canonicalKey = matchedCanonical ?? $"gpu:{dev.Provider}:{dev.DeviceId}";
            if (matchedCanonical is null)
            {
                canonicalAnchors.Add((canonicalKey, dev.Provider, dev.Vendor, dev.NormalizedModel, dev.PciKey));
            }

            foreach (var sample in dev.Samples)
            {
                result[sample] = canonicalKey;
            }
        }

        return result;
    }

    private static Dictionary<TelemetrySample, string> CorrelateStorageDrives(IReadOnlyList<TelemetrySample> storageSamples)
    {
        var result = new Dictionary<TelemetrySample, string>(ReferenceEqualityComparer.Instance);
        if (storageSamples.Count == 0)
        {
            return result;
        }

        var deviceGroups = storageSamples
            .GroupBy(s => (Provider: s.Provider ?? string.Empty, DeviceId: s.DeviceId ?? string.Empty))
            .Select(g => new
            {
                g.Key.Provider,
                g.Key.DeviceId,
                Samples = g.ToList(),
                ProviderRank = GetProviderRank(g.Key.Provider),
                NormalizedName = NormalizeStorageDriveName(g.First().SensorName),
                Tokens = TokenizeStorageName(g.First().SensorName)
            })
            .OrderBy(d => d.ProviderRank)
            .ThenBy(d => d.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var canonicalAnchors = new List<(string CanonicalKey, string Provider, string NormalizedName, HashSet<string> Tokens)>();

        foreach (var dev in deviceGroups)
        {
            string? matchedCanonical = null;
            var crossProviderAnchors = canonicalAnchors
                .Where(a => !string.Equals(a.Provider, dev.Provider, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (dev.NormalizedName.Length >= 4)
            {
                var exactOrContains = crossProviderAnchors.FirstOrDefault(a =>
                    a.NormalizedName.Length >= 4 &&
                    (string.Equals(a.NormalizedName, dev.NormalizedName, StringComparison.OrdinalIgnoreCase) ||
                     a.NormalizedName.Contains(dev.NormalizedName, StringComparison.OrdinalIgnoreCase) ||
                     dev.NormalizedName.Contains(a.NormalizedName, StringComparison.OrdinalIgnoreCase)));

                if (exactOrContains.CanonicalKey is not null)
                {
                    matchedCanonical = exactOrContains.CanonicalKey;
                }
            }

            if (matchedCanonical is null && dev.Tokens.Count > 0)
            {
                foreach (var anchor in crossProviderAnchors)
                {
                    if (anchor.Tokens.Count == 0)
                    {
                        continue;
                    }

                    var intersection = dev.Tokens.Count(t => anchor.Tokens.Contains(t));
                    var union = dev.Tokens.Count + anchor.Tokens.Count - intersection;
                    if (union > 0 && (double)intersection / union >= 0.60)
                    {
                        matchedCanonical = anchor.CanonicalKey;
                        break;
                    }
                }
            }

            var canonicalKey = matchedCanonical ?? $"storage:{dev.Provider}:{dev.DeviceId}";
            if (matchedCanonical is null)
            {
                canonicalAnchors.Add((canonicalKey, dev.Provider, dev.NormalizedName, dev.Tokens));
            }

            foreach (var sample in dev.Samples)
            {
                result[sample] = canonicalKey;
            }
        }

        return result;
    }

    private static string? ExtractPciSlotKey(IReadOnlyDictionary<string, double>? metrics)
    {
        if (metrics is null)
        {
            return null;
        }

        if (metrics.TryGetValue("pci_bus", out var bus) &&
            (metrics.TryGetValue("pci_slot", out var slot) || metrics.TryGetValue("pci_device", out slot)))
        {
            return $"{(int)bus}:{(int)slot}";
        }

        return null;
    }

    private static string InferGpuVendor(TelemetrySample s)
    {
        var text = $"{s.Provider} {s.DeviceId} {s.SensorName}";
        if (text.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("nvml", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("geforce", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("rtx", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("gtx", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("quadro", StringComparison.OrdinalIgnoreCase))
        {
            return "nvidia";
        }

        if (text.Contains("amd", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("adlx", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "amd";
        }

        if (text.Contains("intel", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("arc", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("uhd", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("iris", StringComparison.OrdinalIgnoreCase))
        {
            return "intel";
        }

        return string.Empty;
    }

    private static string NormalizeGpuModelName(string? sensorName)
    {
        if (string.IsNullOrWhiteSpace(sensorName))
        {
            return string.Empty;
        }

        var cleaned = sensorName;
        var parenIdx = cleaned.IndexOf('(');
        if (parenIdx > 0)
        {
            cleaned = cleaned[..parenIdx];
        }

        var dashIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        return WhitespaceRegex().Replace(cleaned.Trim().ToLowerInvariant(), " ");
    }

    private static string NormalizeStorageDriveName(string? sensorName)
    {
        if (string.IsNullOrWhiteSpace(sensorName))
        {
            return string.Empty;
        }

        var cleaned = sensorName;
        var parenIdx = cleaned.IndexOf('(');
        if (parenIdx > 0)
        {
            cleaned = cleaned[..parenIdx];
        }

        var dashIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        return WhitespaceRegex().Replace(cleaned.Trim().ToLowerInvariant(), " ");
    }

    private static HashSet<string> TokenizeStorageName(string? sensorName)
    {
        var norm = NormalizeStorageDriveName(sensorName);
        if (string.IsNullOrEmpty(norm))
        {
            return [];
        }

        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in norm.Split([' ', '-', '_', '/', ':'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Length >= 2 && !raw.Equals("ssd", StringComparison.OrdinalIgnoreCase) &&
                !raw.Equals("hdd", StringComparison.OrdinalIgnoreCase) &&
                !raw.Equals("nvme", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(raw);
            }
        }

        return tokens;
    }

    private static TelemetrySample SanitizeAndResolveMeterSample(
        TelemetrySample raw,
        PowerModelConfig config,
        List<string> notes)
    {
        if (raw.Status is SensorStatus.Faulted or SensorStatus.Disconnected or SensorStatus.Stale or SensorStatus.RequiresAdmin)
        {
            return raw with
            {
                PowerWatts = null,
                MeasurementType = MeasurementType.Unavailable
            };
        }

        if (raw.PowerWatts.HasValue)
        {
            var w = raw.PowerWatts.Value;
            if (!double.IsFinite(w) || w < 0.0 || w > 10_000.0)
            {
                notes.Add($"Rejected invalid PowerWatts ({w}) on '{raw.SensorId}'; marked Faulted/Unavailable instead of zeroing.");
                return raw with
                {
                    PowerWatts = null,
                    Status = SensorStatus.Faulted,
                    MeasurementType = MeasurementType.Unavailable
                };
            }

            return raw;
        }

        // Smart meter VA / PF handling (SPEC §5.2.5: NEVER equate VA to W).
        if (raw.ApparentPowerVa.HasValue &&
            double.IsFinite(raw.ApparentPowerVa.Value) &&
            raw.ApparentPowerVa.Value >= 0.0 &&
            raw.ApparentPowerVa.Value <= 10_000.0)
        {
            var va = raw.ApparentPowerVa.Value;
            if (raw.PowerFactor.HasValue &&
                double.IsFinite(raw.PowerFactor.Value) &&
                raw.PowerFactor.Value is > 0.0 and <= 1.0)
            {
                var activeW = va * raw.PowerFactor.Value;
                notes.Add($"Converted Apparent Power {va:F1} VA using reported PF={raw.PowerFactor.Value:F2} -> {activeW:F1} W on '{raw.SensorId}'.");
                return raw with
                {
                    PowerWatts = Math.Round(activeW, 3),
                    MeasurementType = raw.MeasurementType == MeasurementType.Unavailable
                        ? MeasurementType.ExternalMeasured
                        : raw.MeasurementType,
                    Confidence = ConfidenceInfo.High(4.0, $"Active power derived from VA * reported PF ({raw.PowerFactor.Value:F2})")
                };
            }

            if (config.AllowAssumedPowerFactor)
            {
                var pf = Math.Clamp(config.AssumedPowerFactor, 0.10, 1.00);
                var estW = va * pf;
                notes.Add($"Apparent Power {va:F1} VA converted using assumed PF={pf:F2} -> {estW:F1} W (Estimated) on '{raw.SensorId}'.");
                return raw with
                {
                    PowerWatts = Math.Round(estW, 3),
                    MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(15.0, $"Apparent power {va:F1} VA * assumed PF={pf:F2} (never equating VA=W)")
                };
            }

            notes.Add($"Sensor '{raw.SensorId}' reports VA={va:F1} without W or PF and assumed PF is disabled; marked Unavailable.");
            return raw with
            {
                PowerWatts = null,
                Status = SensorStatus.Unsupported,
                MeasurementType = MeasurementType.Unavailable,
                Confidence = ConfidenceInfo.None("VA-only smart meter reading with assumed PF disabled")
            };
        }

        return raw;
    }

    private static bool HasUsableWatts(TelemetrySample sample) =>
        sample.PowerWatts.HasValue &&
        double.IsFinite(sample.PowerWatts.Value) &&
        sample.PowerWatts.Value >= 0.0 &&
        sample.PowerWatts.Value <= 10_000.0 &&
        sample.MeasurementType != MeasurementType.Unavailable &&
        sample.Status is SensorStatus.Ok or SensorStatus.Sleeping;

    private static bool IsGpuCategory(ComponentCategory category) =>
        category is ComponentCategory.GpuBoard
            or ComponentCategory.GpuCore
            or ComponentCategory.GpuVram
            or ComponentCategory.GpuFan;

    private static bool IsStorageCategory(ComponentCategory category) =>
        category is ComponentCategory.StorageNvme
            or ComponentCategory.StorageSataSsd
            or ComponentCategory.StorageHdd
            or ComponentCategory.StorageExternal;

    private static bool IsInternalDcCategory(ComponentCategory category) =>
        category is ComponentCategory.CpuPackage
            or ComponentCategory.CpuCore
            or ComponentCategory.CpuUncore
            or ComponentCategory.CpuIGpu
            or ComponentCategory.CpuDram
            or ComponentCategory.Ram
            or ComponentCategory.GpuBoard
            or ComponentCategory.GpuCore
            or ComponentCategory.GpuVram
            or ComponentCategory.Motherboard
            or ComponentCategory.Vrm
            or ComponentCategory.PcieDevice
            or ComponentCategory.StorageNvme
            or ComponentCategory.StorageSataSsd
            or ComponentCategory.StorageHdd
            or ComponentCategory.StorageExternal
            or ComponentCategory.CoolingFan
            or ComponentCategory.CoolingPump
            or ComponentCategory.PeripheralInternal;

    private static TelemetrySample SelectBestSample(IEnumerable<TelemetrySample> candidates) =>
        candidates
            .OrderBy(GetMeasurementTypeRank)
            .ThenBy(s => GetProviderRank(s.Provider))
            .ThenByDescending(s => s.Confidence.Score)
            .ThenBy(s => s.SampleAge)
            .First();

    private static TelemetrySample SelectBestStorageSample(IEnumerable<TelemetrySample> candidates) =>
        candidates
            .OrderBy(GetMeasurementTypeRank)
            .ThenBy(s => s.Status == SensorStatus.Sleeping ? 0 : 1)
            .ThenBy(s => GetProviderRank(s.Provider))
            .ThenByDescending(s => s.Confidence.Score)
            .ThenBy(s => s.SampleAge)
            .First();

    private static int GetProviderRank(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return 10;
        }

        if (provider.Contains("WindowsEnergyMeter", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (provider.Contains("Nvml", StringComparison.OrdinalIgnoreCase) ||
            provider.Contains("Adlx", StringComparison.OrdinalIgnoreCase) ||
            provider.Contains("IntelGpu", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (provider.Contains("DdcCi", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (provider.Contains("LibreHardwareMonitor", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (provider.Contains("WmiInventory", StringComparison.OrdinalIgnoreCase))
        {
            return 4;
        }

        return 5;
    }

    private static int GetMeasurementTypeRank(TelemetrySample s) => s.MeasurementType switch
    {
        MeasurementType.ExternalMeasured => 0,
        MeasurementType.HardwareReported => 1,
        MeasurementType.UserConfigured => 2,
        MeasurementType.Estimated => 3,
        _ => 4
    };

    private static double ResolveWorkloadScaleFactor(CalibrationProfile calibration, double loadFraction)
    {
        if (calibration.WorkloadScaleFactors.Count == 0)
        {
            return 1.0;
        }

        var bucket = loadFraction switch
        {
            < 0.12 => "Idle",
            < 0.25 => "Light",
            < 0.45 => "Work",
            < 0.75 => "Gaming",
            _ => "Render"
        };

        if (calibration.WorkloadScaleFactors.TryGetValue(bucket, out var factor) &&
            double.IsFinite(factor))
        {
            return Math.Clamp(factor, 0.50, 2.00);
        }

        if (calibration.WorkloadScaleFactors.TryGetValue("default", out var defFactor) &&
            double.IsFinite(defFactor))
        {
            return Math.Clamp(defFactor, 0.50, 2.00);
        }

        return 1.0;
    }

    private static MeasurementType ResolveOverallInternalMeasurementType(
        IReadOnlyList<TelemetrySample> samples,
        HashSet<string> excludedSet,
        PowerModelConfig config,
        CalibrationProfile? calibration,
        int internalUsableCount)
    {
        if (internalUsableCount == 0)
        {
            return MeasurementType.Unavailable;
        }

        var activeInternal = samples
            .Where(s => !excludedSet.Contains(s.SensorId) && HasUsableWatts(s) && IsInternalDcCategory(s.Category))
            .ToList();

        var totalInternalWatts = activeInternal.Sum(s => s.PowerWatts!.Value);
        if (totalInternalWatts <= 0.0)
        {
            return MeasurementType.Estimated;
        }

        var hwWatts = activeInternal
            .Where(s => s.MeasurementType is MeasurementType.HardwareReported or MeasurementType.ExternalMeasured)
            .Sum(s => s.PowerWatts!.Value);

        // If PSU efficiency itself is an uncalibrated estimate and >0% of power passes through PSU,
        // AC output includes PSU modeling unless calibrated or direct telemetry.
        var psuIsMeasured = config.Psu.EfficiencyTier == PsuEfficiencyTier.DirectTelemetry ||
                            (calibration is not null && calibration.SampleCount > 0);

        if (hwWatts / totalInternalWatts >= 0.85 && psuIsMeasured)
        {
            return MeasurementType.HardwareReported;
        }

        return MeasurementType.Estimated;
    }

    private static ConfidenceInfo ComputeOverallConfidence(
        IReadOnlyList<TelemetrySample> samples,
        HashSet<string> excludedSet,
        PowerModelConfig config,
        CalibrationProfile? calibration,
        MeasurementType overallType)
    {
        var active = samples
            .Where(s => !excludedSet.Contains(s.SensorId) && HasUsableWatts(s))
            .ToList();

        if (active.Count == 0)
        {
            return ConfidenceInfo.None("No usable power samples");
        }

        var totalW = active.Sum(s => s.PowerWatts!.Value);
        if (totalW <= 1e-6)
        {
            return ConfidenceInfo.Low(35.0, "Near-zero total power");
        }

        var weightedScore = active.Sum(s => s.Confidence.Score * s.PowerWatts!.Value) / totalW;
        var weightedMargin = active.Sum(s => s.Confidence.ErrorMarginPercent * s.PowerWatts!.Value) / totalW;

        if (!config.Psu.IsUserConfigured && calibration is not { SampleCount: > 0 })
        {
            weightedMargin = Math.Max(weightedMargin, 12.0);
        }

        var level = weightedScore switch
        {
            >= 0.85 when overallType is MeasurementType.ExternalMeasured or MeasurementType.HardwareReported => ConfidenceLevel.High,
            >= 0.60 => ConfidenceLevel.Medium,
            > 0.10 => ConfidenceLevel.Low,
            _ => ConfidenceLevel.None
        };

        var assumptions = config.Psu.IsUserConfigured || calibration is { SampleCount: > 0 }
            ? $"PSU={config.Psu.ModelName} ({config.Psu.RatedWatts:F0}W {config.Psu.EfficiencyTier})"
            : $"Generic uncalibrated {config.Psu.RatedWatts:F0}W (~72% efficiency) PSU assumption";

        return new ConfidenceInfo(
            Math.Round(Math.Clamp(weightedScore, 0.0, 1.0), 3),
            level,
            Math.Round(weightedMargin, 1),
            assumptions);
    }

    private static DateTimeOffset GetReferenceTimestamp(IReadOnlyList<TelemetrySample> samples) =>
        samples.Count > 0 ? samples.Max(s => s.TimestampUtc) : DateTimeOffset.UtcNow;

    private static long GetReferenceTicks(IReadOnlyList<TelemetrySample> samples) =>
        samples.Count > 0 ? samples.Max(s => s.MonotonicTicks) : 0L;
}
