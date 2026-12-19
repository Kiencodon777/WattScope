using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.PowerEstimator;

/// <summary>
/// Grounded component estimation models used exclusively when direct hardware power telemetry
/// is unavailable/unsupported and real auxiliary signals (utilization, clocks, DIMM config,
/// brightness, RPM) exist. Never equates raw TDP to real power and never returns 0 W for faulted sensors.
/// </summary>
public static class ComponentPowerModels
{
    public static TelemetrySample? TryEstimateSample(
        TelemetrySample sample,
        PowerModelConfig config,
        double currentCpuAndRamDcWatts,
        int detectedMonitorCount = 1)
    {
        // Broken / stale / disconnected / permission-blocked sensors must remain Unavailable (PowerWatts = null).
        if (sample.Status is SensorStatus.Faulted or SensorStatus.Disconnected or SensorStatus.Stale or SensorStatus.RequiresAdmin)
        {
            return null;
        }

        var metrics = sample.ExtraMetrics;

        return sample.Category switch
        {
            ComponentCategory.GpuBoard => EstimateGpuBoard(sample, metrics),
            ComponentCategory.Ram => EstimateRam(sample, metrics),
            ComponentCategory.Motherboard or ComponentCategory.Vrm => EstimateMotherboard(sample, config, currentCpuAndRamDcWatts, metrics),
            ComponentCategory.StorageNvme => EstimateNvme(sample, metrics),
            ComponentCategory.StorageSataSsd => EstimateSataSsd(sample, metrics),
            ComponentCategory.StorageHdd => EstimateHdd(sample, metrics),
            ComponentCategory.CoolingFan => EstimateCoolingFan(sample, metrics),
            ComponentCategory.CoolingPump => EstimateCoolingPump(sample, config, metrics),
            ComponentCategory.PeripheralInternal => EstimateInternalPeripheral(sample, metrics),
            ComponentCategory.Monitor => EstimateMonitor(sample, config, metrics, detectedMonitorCount),
            _ => null
        };
    }

    public static MonitorConfig? FindMatchingMonitorConfig(
        TelemetrySample sample,
        PowerModelConfig config,
        int detectedMonitorCount)
    {
        if (config.Monitors.Count == 0)
        {
            return null;
        }

        var byId = config.Monitors.FirstOrDefault(m =>
            string.Equals(m.MonitorId, sample.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.MonitorId, sample.ComponentId, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        var byName = config.Monitors.FirstOrDefault(m =>
            !string.IsNullOrWhiteSpace(m.Name) &&
            (sample.SensorName.Contains(m.Name, StringComparison.OrdinalIgnoreCase) ||
             m.Name.Contains(sample.SensorName, StringComparison.OrdinalIgnoreCase)));
        if (byName is not null)
        {
            return byName;
        }

        if (config.Monitors.Count == 1 && detectedMonitorCount <= 1)
        {
            return config.Monitors[0];
        }

        return null;
    }

    private static TelemetrySample? EstimateGpuBoard(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        if (sample.Status == SensorStatus.Sleeping)
        {
            return null;
        }

        if (metrics is null ||
            (!TryGetPositive(metrics, "power_limit_w", out var pLimit) &&
             !TryGetPositive(metrics, "enforced_power_limit_watts", out pLimit)))
        {
            return null;
        }

        var gpuUtil = TryGetNormalizedRatio(metrics, "gpu_util",
            TryGetNormalizedRatio(metrics, "gpu_utilization_pct",
                TryGetNormalizedRatio(metrics, "windows_gpu_engine_pct", 0.0)));
        var memUtil = TryGetNormalizedRatio(metrics, "mem_util",
            TryGetNormalizedRatio(metrics, "memory_utilization_pct", 0.0));
        var clockRatio = TryGetNormalizedRatio(metrics, "clock_ratio", gpuUtil);
        var pIdle = TryGetPositive(metrics, "idle_watts", out var explicitIdle) ||
                    TryGetPositive(metrics, "idle_baseline_watts", out explicitIdle)
            ? Math.Min(explicitIdle, pLimit)
            : (pLimit <= 80.0 ? 6.5 : Math.Clamp(pLimit * 0.09, 4.0, 20.0));

        // Refined voltage-frequency u_eff model (SPEC §5.1.1)
        var uEff = Math.Clamp(
            0.70 * gpuUtil + 0.15 * memUtil + 0.15 * Math.Pow(clockRatio, 2.0) * Math.Max(0.25, gpuUtil + 0.20),
            0.0,
            1.0);
        var pEst = pIdle + (pLimit - pIdle) * Math.Pow(uEff, 0.92);

        if ((TryGetPositive(metrics, "temp_c", out var tempC) ||
             TryGetPositive(metrics, "temperature_c", out tempC)) && tempC > 40.0)
        {
            pEst *= 1.0 + Math.Clamp((tempC - 40.0) * 0.001, 0.0, 0.04);
        }

        pEst = Math.Clamp(pEst, pIdle, pLimit);

        return sample with
        {
            PowerWatts = Math.Round(pEst, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(
                20.0,
                $"Bounded GPU model from gpu_util={gpuUtil:P0}, clock_ratio={clockRatio:P0}, enforced power_limit_w={pLimit:F1}W (upper bound only, not raw TDP)"),
            DiagnosticDetail = "Estimated GPU board power via NVML/utilization bounded model"
        };
    }

    private static TelemetrySample? EstimateRam(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        if (metrics is null)
        {
            return null;
        }

        var dimmCount = TryGetPositive(metrics, "dimm_count", out var n) ? Math.Clamp(Math.Round(n), 1.0, 16.0) : 2.0;
        var ddrGen = TryGetPositive(metrics, "ddr_gen", out var gen) ||
                     TryGetPositive(metrics, "ddr_generation", out gen)
            ? (int)Math.Round(gen)
            : 4;
        var memUtil = TryGetNormalizedRatio(metrics, "mem_util",
            TryGetNormalizedRatio(metrics, "memory_utilization_pct", 0.25));

        var (pBase, pDyn) = ddrGen switch
        {
            3 => (1.5, 2.5),
            4 => (1.0, 2.2),
            5 => (1.2, 2.8),
            _ => (1.0, 2.2)
        };

        var speedScale = 1.0;
        if (TryGetPositive(metrics, "speed_mts", out var mts) ||
            TryGetPositive(metrics, "memory_speed_mts", out mts))
        {
            var nominal = ddrGen switch { 3 => 1600.0, 5 => 5600.0, _ => 3200.0 };
            speedScale = Math.Clamp(mts / nominal, 0.75, 1.35);
        }

        var pRam = dimmCount * (pBase + pDyn * speedScale * memUtil);

        return sample with
        {
            PowerWatts = Math.Round(pRam, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(
                25.0,
                $"DDR{ddrGen} model: {dimmCount:F0} DIMMs, mem_util={memUtil:P0}, ±25% error margin")
        };
    }

    private static TelemetrySample EstimateMotherboard(
        TelemetrySample sample,
        PowerModelConfig config,
        double currentCpuAndRamDcWatts,
        IReadOnlyDictionary<string, double>? metrics)
    {
        var isMobile = config.IsMobileFormFactor ||
                       (metrics is not null && metrics.TryGetValue("is_mobile", out var mob) && mob >= 0.5);

        var pChipsetIdle = isMobile ? 4.0 : 12.0;
        const double kVrm = 0.08;
        var nonGpuPcie = config.NonGpuPcieCount;
        if (nonGpuPcie == 0 && metrics is not null &&
            (TryGetPositive(metrics, "active_pcie_non_gpu", out var pcie) ||
             TryGetPositive(metrics, "pcie_non_gpu_count", out pcie)))
        {
            nonGpuPcie = (int)Math.Clamp(Math.Round(pcie), 0, 16);
        }

        var pPcie = 2.0 * Math.Max(0, nonGpuPcie);
        var pMb = pChipsetIdle + kVrm * Math.Max(0.0, currentCpuAndRamDcWatts) + pPcie;

        var updatedMetrics = metrics is not null
            ? new Dictionary<string, double>(metrics, StringComparer.Ordinal)
            : new Dictionary<string, double>(StringComparer.Ordinal);
        updatedMetrics["vrm_loss_applied"] = 1.0;

        return sample with
        {
            PowerWatts = Math.Round(pMb, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Low(
                30.0,
                $"Motherboard/VRM model: chipset_idle={pChipsetIdle:F1}W + {kVrm:P0}*(CPU+RAM={currentCpuAndRamDcWatts:F1}W) + PCIe={pPcie:F1}W, ±30% error margin"),
            ExtraMetrics = updatedMetrics
        };
    }

    private static TelemetrySample EstimateNvme(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        if (sample.Status == SensorStatus.Sleeping)
        {
            return sample with
            {
                PowerWatts = 0.05,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Medium(30.0, "NVMe low-power standby estimate (0.05W), ±30%")
            };
        }

        var activeRatio = metrics is not null
            ? TryGetNormalizedRatio(metrics, "active_ratio", TryGetNormalizedRatio(metrics, "disk_active_ratio", 0.05))
            : 0.05;
        var pNvme = Math.Min(6.5, 0.8 + 3.5 * activeRatio);

        return sample with
        {
            PowerWatts = Math.Round(pNvme, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(30.0, $"NVMe model: 0.8W idle + 3.5W*active({activeRatio:P0}), max 6.5W, ±30%")
        };
    }

    private static TelemetrySample EstimateSataSsd(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        if (sample.Status == SensorStatus.Sleeping)
        {
            return sample with
            {
                PowerWatts = 0.05,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Medium(30.0, "SATA SSD standby estimate (0.05W), ±30%")
            };
        }

        var activeRatio = metrics is not null
            ? TryGetNormalizedRatio(metrics, "active_ratio", TryGetNormalizedRatio(metrics, "disk_active_ratio", 0.05))
            : 0.05;
        var pSsd = 0.5 + 2.0 * activeRatio;

        return sample with
        {
            PowerWatts = Math.Round(pSsd, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(30.0, $"SATA SSD model: 0.5W idle + 2.0W*active({activeRatio:P0}), ±30%")
        };
    }

    private static TelemetrySample EstimateHdd(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        var is25Inch = metrics is not null && metrics.TryGetValue("form_factor", out var ff) && Math.Abs(ff - 2.5) < 0.2;

        if (sample.Status == SensorStatus.Sleeping)
        {
            var standbyWatts = is25Inch ? 0.2 : 0.3;
            return sample with
            {
                PowerWatts = standbyWatts,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Medium(30.0, $"HDD standby/sleeping model ({standbyWatts:F1}W without spin-up), ±30%")
            };
        }

        var activeRatio = metrics is not null
            ? TryGetNormalizedRatio(metrics, "active_ratio", TryGetNormalizedRatio(metrics, "disk_active_ratio", 0.05))
            : 0.05;
        var pHdd = is25Inch
            ? 1.2 + 1.5 * activeRatio
            : 4.5 + 3.0 * activeRatio;

        return sample with
        {
            PowerWatts = Math.Round(pHdd, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(30.0, $"HDD {(is25Inch ? "2.5\"" : "3.5\"")} model: active={activeRatio:P0}, ±30%")
        };
    }

    private static TelemetrySample EstimateCoolingFan(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        double pFan;
        string note;
        if (metrics is not null && TryGetPositive(metrics, "rpm_ratio", out var rpmRatio))
        {
            var clamped = Math.Clamp(rpmRatio, 0.0, 1.0);
            pFan = 0.6 + 2.4 * Math.Pow(clamped, 2.2);
            note = $"Fan curve 0.6 + 2.4 * ({clamped:P0})^2.2, ±25%";
        }
        else if (metrics is not null &&
                 (TryGetPositive(metrics, "rpm", out var rpm) ||
                  TryGetPositive(metrics, "fan_rpm", out rpm)))
        {
            var maxRpm = TryGetPositive(metrics, "max_rpm", out var m) ? m : 2000.0;
            var ratio = Math.Clamp(rpm / maxRpm, 0.0, 1.0);
            pFan = 0.6 + 2.4 * Math.Pow(ratio, 2.2);
            note = $"Fan curve from {rpm:F0}/{maxRpm:F0} RPM, ±25%";
        }
        else
        {
            pFan = 1.5;
            note = "Fan default fallback (1.5W when RPM missing), ±25%";
        }

        return sample with
        {
            PowerWatts = Math.Round(pFan, 2),
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(25.0, note)
        };
    }

    private static TelemetrySample EstimateCoolingPump(
        TelemetrySample sample,
        PowerModelConfig config,
        IReadOnlyDictionary<string, double>? metrics)
    {
        var watts = config.ConfiguredAioPumpWatts > 0.0
            ? config.ConfiguredAioPumpWatts
            : (metrics is not null && TryGetPositive(metrics, "pump_watts", out var w) ? w : 4.5);

        return sample with
        {
            PowerWatts = Math.Round(watts, 2),
            MeasurementType = config.ConfiguredAioPumpWatts > 0.0 ? MeasurementType.UserConfigured : MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Medium(25.0, $"AIO pump model ({watts:F1}W), ±25%")
        };
    }

    private static TelemetrySample EstimateInternalPeripheral(
        TelemetrySample sample,
        IReadOnlyDictionary<string, double>? metrics)
    {
        var isRgbOrHub = metrics is not null && metrics.TryGetValue("is_rgb_or_hub", out var hub) && hub >= 0.5;
        var watts = isRgbOrHub ? 1.5 : 1.0;

        return sample with
        {
            PowerWatts = watts,
            MeasurementType = MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = ConfidenceInfo.Low(35.0, $"Internal USB/HID peripheral model ({watts:F1}W), ±35%")
        };
    }

    private static TelemetrySample EstimateMonitor(
        TelemetrySample sample,
        PowerModelConfig config,
        IReadOnlyDictionary<string, double>? metrics,
        int detectedMonitorCount)
    {
        var matched = FindMatchingMonitorConfig(sample, config, detectedMonitorCount);
        var catalogSpec = matched is null ? MonitorProfileCatalog.ResolveOrDefault(sample.SensorName) : null;

        var pMin = matched?.MinWatts ?? catalogSpec?.MinWatts ?? 12.0;
        var pMax = matched?.MaxWatts ?? catalogSpec?.MaxWatts ?? 32.0;
        var standby = matched?.StandbyWatts ?? catalogSpec?.StandbyWatts ?? 0.5;
        var calibrated = matched?.IsUserCalibrated ?? false;

        var screenOn = true;
        if (metrics is not null)
        {
            if (metrics.TryGetValue("screen_on", out var onVal))
            {
                screenOn = onVal >= 0.5;
            }
            else if (metrics.TryGetValue("display_active", out var actVal))
            {
                screenOn = actVal >= 0.5;
            }
            else if (sample.Status == SensorStatus.Sleeping)
            {
                screenOn = false;
            }
        }
        else if (sample.Status == SensorStatus.Sleeping)
        {
            screenOn = false;
        }

        if (!screenOn)
        {
            return sample with
            {
                PowerWatts = Math.Round(standby, 2),
                MeasurementType = calibrated ? MeasurementType.UserConfigured : MeasurementType.Estimated,
                Status = SensorStatus.Sleeping,
                Confidence = ConfidenceInfo.Medium(calibrated ? 10.0 : 20.0, $"Monitor display off standby ({standby:F1}W)")
            };
        }

        var brightnessPct = metrics is not null && metrics.TryGetValue("brightness_pct", out var b)
            ? Math.Clamp(b, 0.0, 100.0)
            : 70.0;

        // SPEC §5.2.4: P_mon = P_min + (b / 100.0)^1.2 * (P_max - P_min)
        var pMon = pMin + Math.Pow(brightnessPct / 100.0, 1.2) * Math.Max(0.0, pMax - pMin);

        return sample with
        {
            PowerWatts = Math.Round(pMon, 2),
            MeasurementType = calibrated ? MeasurementType.UserConfigured : MeasurementType.Estimated,
            Status = SensorStatus.Ok,
            Confidence = calibrated
                ? ConfidenceInfo.High(10.0, $"User-calibrated monitor curve [{pMin:F1}W..{pMax:F1}W] at {brightnessPct:F0}% brightness")
                : ConfidenceInfo.Medium(20.0, $"DDC/CI monitor curve [{pMin:F0}W..{pMax:F0}W] at {brightnessPct:F0}% brightness, ±20%")
        };
    }

    private static bool TryGetPositive(IReadOnlyDictionary<string, double> metrics, string key, out double value)
    {
        if (metrics.TryGetValue(key, out value) && double.IsFinite(value) && value > 0.0)
        {
            return true;
        }

        value = 0.0;
        return false;
    }

    private static double TryGetNormalizedRatio(IReadOnlyDictionary<string, double> metrics, string key, double fallback)
    {
        if (!metrics.TryGetValue(key, out var raw) || !double.IsFinite(raw) || raw < 0.0)
        {
            return fallback;
        }

        // Accept either [0..1] or [0..100] percentages.
        return raw > 1.0 ? Math.Clamp(raw / 100.0, 0.0, 1.0) : Math.Clamp(raw, 0.0, 1.0);
    }
}
