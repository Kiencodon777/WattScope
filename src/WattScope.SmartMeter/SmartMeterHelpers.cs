using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public abstract class SmartMeterClientBase : ISmartMeterClient
{
    private const double Wrap32BitMax = uint.MaxValue;

    public abstract SmartMeterProviderType ProviderType { get; }

    public abstract Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default);

    public EnergyDeltaResult SyncOfflineEnergy(
        double? lastCounterWh,
        double? currentCounterWh,
        DateTimeOffset lastUtc,
        DateTimeOffset currentUtc)
    {
        var dt = Math.Max(0.0, (currentUtc - lastUtc).TotalSeconds);

        if (lastCounterWh is not double prev || !double.IsFinite(prev) || prev < 0
            || currentCounterWh is not double curr || !double.IsFinite(curr) || curr < 0)
        {
            return new EnergyDeltaResult(
                0.0,
                dt,
                IntegrationMethod.GapSkipped,
                new EnergyGapRecord(
                    Guid.NewGuid().ToString("N"),
                    lastUtc,
                    currentUtc,
                    EnergyGapReason.SmartMeterOffline,
                    false,
                    "Smart meter offline energy counter unavailable; gap preserved without synthetic extrapolation."),
                false);
        }

        if (curr >= prev)
        {
            return new EnergyDeltaResult(
                (curr - prev) / 1000.0,
                dt,
                IntegrationMethod.HardwareCounter,
                null,
                false);
        }

        // 32-bit wrap-around heuristic from SPEC.md §5.3
        if (prev > 0.9 * Wrap32BitMax && curr < 0.1 * Wrap32BitMax)
        {
            var wrappedWh = (Wrap32BitMax - prev) + curr + 1.0;
            return new EnergyDeltaResult(
                wrappedWh / 1000.0,
                dt,
                IntegrationMethod.CounterWrapped,
                null,
                false);
        }

        // Otherwise treat as counter reset: ignore negative delta and re-baseline cleanly
        return new EnergyDeltaResult(
            0.0,
            dt,
            IntegrationMethod.GapSkipped,
            new EnergyGapRecord(
                Guid.NewGuid().ToString("N"),
                lastUtc,
                currentUtc,
                EnergyGapReason.SmartMeterOffline,
                false,
                $"Smart meter counter reset detected (prev={prev:F3} Wh, curr={curr:F3} Wh); re-baselined without negative delta."),
            CounterResetDetected: true);
    }

    protected static TelemetrySample BuildSampleFromQuantities(
        SmartMeterConfig config,
        string providerName,
        string deviceId,
        string sensorName,
        double? activeWatts,
        double? apparentVa,
        double? powerFactor,
        double? voltageVolts,
        double? currentAmps,
        double? cumulativeEnergyWh,
        DateTimeOffset timestampUtc,
        string? note = null)
    {
        var scope = config.PlugScope == SmartMeterPlugScope.PcAcOnly
            ? MeasurementScope.PcAc
            : MeasurementScope.WholeSetupAc;

        double? validW = activeWatts is double w && double.IsFinite(w) && w >= 0 && w <= 100_000 ? w : null;
        double? validVa = apparentVa is double va && double.IsFinite(va) && va >= 0 && va <= 100_000 ? va : null;
        double? validPf = powerFactor is double pf && double.IsFinite(pf) && pf > 0 && pf <= 1.0 ? pf : null;
        double? validV = voltageVolts is double v && double.IsFinite(v) && v >= 0 && v <= 1000 ? v : null;
        double? validA = currentAmps is double a && double.IsFinite(a) && a >= 0 && a <= 500 ? a : null;
        double? validWh = cumulativeEnergyWh is double e && double.IsFinite(e) && e >= 0 ? e : null;

        // If VA missing but V and A present, derive apparent VA
        if (validVa is null && validV is double vv && validA is double aa)
        {
            validVa = vv * aa;
        }

        // If W missing, VA + PF present -> W = VA * PF (SPEC §5.2 rule 5)
        double? resolvedWatts = validW;
        MeasurementType measurementType;
        ConfidenceInfo confidence;
        SensorStatus status;
        string? detail = note;

        if (resolvedWatts is not null)
        {
            measurementType = MeasurementType.ExternalMeasured;
            confidence = ConfidenceInfo.High(2.0, "Direct active power (W) from external smart meter");
            status = SensorStatus.Ok;
            if (validPf is null && validVa is double vaVal && vaVal > 0.5)
            {
                validPf = Math.Clamp(resolvedWatts.Value / vaVal, 0.0, 1.0);
            }
        }
        else if (validVa is double vaVal && validPf is double pfVal)
        {
            resolvedWatts = vaVal * pfVal;
            measurementType = MeasurementType.ExternalMeasured;
            confidence = ConfidenceInfo.High(3.0, "Active power derived from smart meter VA * reported PF");
            status = SensorStatus.Ok;
        }
        else if (validVa is double vaOnly)
        {
            if (config.AllowAssumedPowerFactor)
            {
                var assumedPf = Math.Clamp(config.AssumedPowerFactor, 0.50, 1.00);
                resolvedWatts = vaOnly * assumedPf;
                measurementType = MeasurementType.Estimated;
                confidence = ConfidenceInfo.Medium(12.0, $"Meter reported VA only without PF; estimated W = VA * assumed PF ({assumedPf:0.00}). Never equates VA to W.");
                status = SensorStatus.Ok;
                detail = string.IsNullOrWhiteSpace(detail)
                    ? $"Estimated from {vaOnly:F1} VA using assumed PF {assumedPf:0.00}"
                    : $"{detail}; Estimated from {vaOnly:F1} VA using assumed PF {assumedPf:0.00}";
            }
            else
            {
                resolvedWatts = null;
                measurementType = MeasurementType.Unavailable;
                confidence = ConfidenceInfo.None("Smart meter reported VA without active power (W) or PF, and assumed PF estimation is disabled.");
                status = SensorStatus.Unsupported;
                detail = "VA-only reading rejected because assumed PF is disabled.";
            }
        }
        else
        {
            resolvedWatts = null;
            measurementType = MeasurementType.Unavailable;
            confidence = ConfidenceInfo.None("No valid active power (W) or apparent power (VA) found in smart meter payload.");
            status = SensorStatus.Faulted;
        }

        return new TelemetrySample
        {
            DeviceId = deviceId,
            ComponentId = "smartmeter:primary",
            SensorId = $"{providerName}:{deviceId}:power",
            SensorName = sensorName,
            Provider = providerName,
            Category = config.ProviderType == SmartMeterProviderType.UsbHidUps
                ? ComponentCategory.Ups
                : config.ProviderType == SmartMeterProviderType.DigitalPsu
                    ? ComponentCategory.Psu
                    : ComponentCategory.SmartMeter,
            TimestampUtc = timestampUtc,
            MonotonicTicks = Stopwatch.GetTimestamp(),
            PowerWatts = resolvedWatts,
            ApparentPowerVa = validVa,
            PowerFactor = validPf,
            VoltageVolts = validV,
            CurrentAmps = validA,
            CumulativeEnergyWh = validWh,
            MeasurementScope = scope,
            MeasurementType = measurementType,
            Confidence = confidence,
            SampleAge = TimeSpan.Zero,
            Status = status,
            CalibrationVersion = "external-meter-v1",
            DiagnosticDetail = detail
        };
    }

    protected static TelemetrySample BuildUnavailableSample(
        SmartMeterConfig config,
        string providerName,
        string deviceId,
        string sensorName,
        SensorStatus status,
        string diagnosticDetail,
        DateTimeOffset? timestampUtc = null)
    {
        var now = timestampUtc ?? DateTimeOffset.UtcNow;
        var scope = config.PlugScope == SmartMeterPlugScope.PcAcOnly
            ? MeasurementScope.PcAc
            : MeasurementScope.WholeSetupAc;

        return new TelemetrySample
        {
            DeviceId = deviceId,
            ComponentId = "smartmeter:primary",
            SensorId = $"{providerName}:{deviceId}:power",
            SensorName = sensorName,
            Provider = providerName,
            Category = config.ProviderType == SmartMeterProviderType.UsbHidUps
                ? ComponentCategory.Ups
                : config.ProviderType == SmartMeterProviderType.DigitalPsu
                    ? ComponentCategory.Psu
                    : ComponentCategory.SmartMeter,
            TimestampUtc = now,
            MonotonicTicks = Stopwatch.GetTimestamp(),
            PowerWatts = null,
            MeasurementScope = scope,
            MeasurementType = MeasurementType.Unavailable,
            Confidence = ConfidenceInfo.None(diagnosticDetail),
            SampleAge = TimeSpan.Zero,
            Status = status,
            CalibrationVersion = "external-meter-v1",
            DiagnosticDetail = diagnosticDetail
        };
    }
}

internal static class SmartMeterPayloadParser
{
    public sealed record ParsedQuantities(
        double? Watts,
        double? ApparentVa,
        double? PowerFactor,
        double? Voltage,
        double? Current,
        double? EnergyWh);

    public static ParsedQuantities ParseGenericPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new ParsedQuantities(null, null, null, null, null, null);
        }

        var trimmed = payload.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var scalarWatts))
        {
            return new ParsedQuantities(scalarWatts, null, null, null, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ParsedQuantities(null, null, null, null, null, null);
            }

            // Tasmota tele/SENSOR format: { "ENERGY": { "Power": ..., "ApparentPower": ..., "Factor": ..., "Voltage": ..., "Current": ..., "Total": ... } }
            if (TryGetPropertyIgnoreCase(root, "ENERGY", out var energyObj) && energyObj.ValueKind == JsonValueKind.Object)
            {
                var w = ReadDouble(energyObj, "Power", "ActivePower", "power_w", "watts");
                var va = ReadDouble(energyObj, "ApparentPower", "va");
                var pf = ReadDouble(energyObj, "Factor", "PowerFactor", "pf");
                var v = ReadDouble(energyObj, "Voltage", "voltage");
                var a = ReadDouble(energyObj, "Current", "current");
                var kwh = ReadDouble(energyObj, "Total", "Energy");
                var wh = ReadDouble(energyObj, "TotalWh", "energy_wh") ?? (kwh is double k ? k * 1000.0 : null);
                return new ParsedQuantities(w, va, pf, v, a, wh);
            }

            // Tasmota StatusSNS: { "StatusSNS": { "ENERGY": { ... } } }
            if (TryGetPropertyIgnoreCase(root, "StatusSNS", out var snsObj)
                && snsObj.ValueKind == JsonValueKind.Object
                && TryGetPropertyIgnoreCase(snsObj, "ENERGY", out var snsEnergy)
                && snsEnergy.ValueKind == JsonValueKind.Object)
            {
                var w = ReadDouble(snsEnergy, "Power", "ActivePower");
                var va = ReadDouble(snsEnergy, "ApparentPower");
                var pf = ReadDouble(snsEnergy, "Factor", "PowerFactor");
                var v = ReadDouble(snsEnergy, "Voltage");
                var a = ReadDouble(snsEnergy, "Current");
                var kwh = ReadDouble(snsEnergy, "Total");
                return new ParsedQuantities(w, va, pf, v, a, kwh is double k ? k * 1000.0 : null);
            }

            // Generic / Zigbee2MQTT / ESPHome JSON
            var genW = ReadDouble(root, "power", "apower", "power_w", "active_power", "watts", "w");
            var genVa = ReadDouble(root, "apparent_power", "apparent_power_va", "va");
            var genPf = ReadDouble(root, "power_factor", "pf", "factor");
            var genV = ReadDouble(root, "voltage", "v");
            var genA = ReadDouble(root, "current", "i", "amps");
            var genWh = ReadDouble(root, "energy_wh", "total_wh");
            if (genWh is null)
            {
                var genKwh = ReadDouble(root, "energy", "energy_kwh", "total_kwh");
                if (genKwh is double k)
                {
                    genWh = k * 1000.0;
                }
            }

            if (genW is null && TryGetPropertyIgnoreCase(root, "value", out var valProp))
            {
                genW = ConvertElementToDouble(valProp);
            }

            return new ParsedQuantities(genW, genVa, genPf, genV, genA, genWh);
        }
        catch
        {
            return new ParsedQuantities(null, null, null, null, null, null);
        }
    }

    public static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    public static double? ReadDouble(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(element, name, out var prop))
            {
                var val = ConvertElementToDouble(prop);
                if (val is not null)
                {
                    return val;
                }
            }
        }

        return null;
    }

    public static double? ConvertElementToDouble(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
        {
            return d;
        }

        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
