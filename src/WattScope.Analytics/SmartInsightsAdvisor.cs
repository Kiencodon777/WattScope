using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed class SmartInsightsAdvisor
{
    // Strictly read-only advisory engine: NEVER alters BIOS, voltage, Windows Power Plan, or terminates any process.
    public IReadOnlyList<EnergyInsight> Analyze(
        PowerBreakdown latestBreakdown,
        PeriodAnalyticsReport? monthReport,
        AppSettings settings,
        TariffSchedule activeTariff,
        PowerStateKind currentPowerState,
        bool requireSufficientData = false)
    {
        if (requireSufficientData && monthReport is not null && !monthReport.HasSufficientData)
        {
            return Array.Empty<EnergyInsight>();
        }

        var insights = new List<EnergyInsight>();
        var marginalRateVnd = ResolveMarginalRateIncVat(activeTariff, settings, monthReport);

        // 1. High idle PC draw (> 65W while in Idle state)
        if (currentPowerState == PowerStateKind.Idle && latestBreakdown.PPcAcWatts > 65.0)
        {
            var excessWatts = latestBreakdown.PPcAcWatts - 45.0;
            var monthlySavingsKwh = (decimal)(excessWatts * 8.0 * 30.0 / 1000.0);
            insights.Add(new EnergyInsight(
                "insight-high-idle-power",
                "Insight.HighIdlePower.Title",
                "Insight.HighIdlePower.Description",
                Math.Round(monthlySavingsKwh, 2),
                Math.Round(monthlySavingsKwh * marginalRateVnd, 0),
                AlertSeverity.Warning,
                $"Advisory only: Idle PC AC draw is {latestBreakdown.PPcAcWatts:F1} W. Consider checking C-states, background GPU wakeups, or Windows sleep timeout manually.",
                RequiresUserConfirmation: true));
        }

        // 2. Uncalibrated default PSU curve notice
        if (!settings.PowerModel.Psu.IsUserConfigured && settings.PowerModel.OperatingMode == OperatingMode.SoftwareEstimation)
        {
            insights.Add(new EnergyInsight(
                "insight-psu-uncalibrated",
                "Insight.PsuUncalibrated.Title",
                "Insight.PsuUncalibrated.Description",
                0m,
                0m,
                AlertSeverity.Info,
                $"Advisory only: Currently using default {settings.PowerModel.Psu.ModelName}. Configure your exact PSU wattage and 80 PLUS tier in Calibration/Settings for tighter AC loss accuracy.",
                RequiresUserConfirmation: true));
        }

        // 3. Monitors drawing high power when multiple or uncalibrated
        if (latestBreakdown.PMonitorsWatts > 45.0)
        {
            var saveWatts = latestBreakdown.PMonitorsWatts * 0.20;
            var monthlySavingsKwh = (decimal)(saveWatts * 8.0 * 30.0 / 1000.0);
            insights.Add(new EnergyInsight(
                "insight-monitor-brightness",
                "Insight.MonitorBrightness.Title",
                "Insight.MonitorBrightness.Description",
                Math.Round(monthlySavingsKwh, 2),
                Math.Round(monthlySavingsKwh * marginalRateVnd, 0),
                AlertSeverity.Info,
                $"Advisory only: Monitor draw is {latestBreakdown.PMonitorsWatts:F1} W. Lowering display brightness by ~20% or shortening display-off idle timeout can reduce monitor consumption.",
                RequiresUserConfirmation: true));
        }

        // 4. Always-on external devices
        var alwaysOnExt = settings.PowerModel.ExternalDevices.Where(d => d.Enabled && d.IsAlwaysOn).Sum(d => d.Watts);
        if (alwaysOnExt >= 20.0)
        {
            var monthlyKwh = (decimal)(alwaysOnExt * 12.0 * 30.0 / 1000.0);
            insights.Add(new EnergyInsight(
                "insight-external-standby",
                "Insight.ExternalStandby.Title",
                "Insight.ExternalStandby.Description",
                Math.Round(monthlyKwh, 2),
                Math.Round(monthlyKwh * marginalRateVnd, 0),
                AlertSeverity.Info,
                $"Advisory only: Configured always-on external devices total {alwaysOnExt:F1} W. Turning off non-essential peripherals overnight saves ~{monthlyKwh:F1} kWh/month.",
                RequiresUserConfirmation: true));
        }

        // 5. EVN high-tier marginal cost advisory
        if (monthReport is not null)
        {
            var totalHouseholdAndPc = settings.BaseHouseholdMonthlyKwh + monthReport.Billing.TotalPcEnergyKwh;
            if (totalHouseholdAndPc >= 400m && activeTariff.Tiers.Count >= 4)
            {
                insights.Add(new EnergyInsight(
                    "insight-evn-high-tier",
                    "Insight.EvnHighTier.Title",
                    "Insight.EvnHighTier.Description",
                    0m,
                    0m,
                    AlertSeverity.Warning,
                    $"Advisory only: Cumulative cycle usage ({totalHouseholdAndPc:F1} kWh) has reached EVN Tier 4/5 ({marginalRateVnd:N0} VNĐ/kWh inc. VAT). Each saved kWh yields high bill impact.",
                    RequiresUserConfirmation: true));
            }

            // 6. Top background process energy consumer advisory
            var topApp = monthReport.TopApps.FirstOrDefault();
            if (topApp is not null && topApp.EnergyWh >= 500.0)
            {
                var kwh = (decimal)(topApp.EnergyWh / 1000.0);
                insights.Add(new EnergyInsight(
                    "insight-top-app",
                    "Insight.TopAppConsumer.Title",
                    "Insight.TopAppConsumer.Description",
                    Math.Round(kwh * 0.15m, 2),
                    Math.Round(kwh * 0.15m * marginalRateVnd, 0),
                    AlertSeverity.Info,
                    $"Advisory only: '{topApp.ProcessName}' is the highest attributed energy consumer in this period ({kwh:F2} kWh, avg {topApp.AttributedWatts:F1} W). Review manually if unexpected.",
                    RequiresUserConfirmation: true));
            }
        }

        return insights;
    }

    private static decimal ResolveMarginalRateIncVat(
        TariffSchedule tariff,
        AppSettings settings,
        PeriodAnalyticsReport? monthReport)
    {
        var vatFactor = settings.IncludeVat ? (1m + tariff.VatRate) : 1m;
        if (settings.BillingMode == BillingCalculationMode.FixedRate)
        {
            return settings.FixedRateVnd * vatFactor;
        }

        var cumulativeKwh = settings.BaseHouseholdMonthlyKwh + (monthReport?.Billing.TotalPcEnergyKwh ?? 0m);
        var matchedTier = tariff.Tiers
            .OrderBy(t => t.FromKwhInclusive)
            .FirstOrDefault(t => cumulativeKwh >= t.FromKwhInclusive && (t.ToKwhExclusive is null || cumulativeKwh < t.ToKwhExclusive))
            ?? tariff.Tiers.LastOrDefault();

        return (matchedTier?.UnitPriceExVatVnd ?? 2159.9037m) * vatFactor;
    }
}
