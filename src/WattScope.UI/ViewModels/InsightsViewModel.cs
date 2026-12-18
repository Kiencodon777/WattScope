using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed record LocalizedInsightItem(
    EnergyInsight Source,
    string LocalizedTitle,
    string LocalizedDescription,
    decimal EstimatedMonthlySavingsKwh,
    decimal EstimatedMonthlySavingsVnd,
    AlertSeverity Severity,
    string ActionNote);

public sealed partial class InsightsViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly AnalyticsQueryService _analytics;
    private readonly SmartInsightsAdvisor _advisor;
    private readonly LocalizationService _localization;
    private IReadOnlyList<EnergyInsight> _rawInsights = Array.Empty<EnergyInsight>();

    [ObservableProperty]
    private PowerStateKind _currentPowerState = PowerStateKind.Unknown;

    [ObservableProperty]
    private string _stateExplanation = "Observing real-time CPU, GPU, and AC load.";

    public ObservableCollection<LocalizedInsightItem> Insights { get; } = [];

    public InsightsViewModel(
        AppStateStore store,
        AnalyticsQueryService analytics,
        SmartInsightsAdvisor advisor,
        LocalizationService localization)
    {
        _store = store;
        _analytics = analytics;
        _advisor = advisor;
        _localization = localization;

        _store.SnapshotUpdated += (_, _) =>
        {
            if (_store.CurrentSnapshot is not null)
            {
                CurrentPowerState = _store.CurrentSnapshot.ActivePowerState;
            }
        };
        _localization.LanguageChanged += (_, _) => RebuildLocalizedItems();
    }

    public Task OnActivatedAsync() => RefreshInsightsAsync();

    [RelayCommand]
    private async Task RefreshInsightsAsync()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            return;
        }

        CurrentPowerState = snap.ActivePowerState;
        StateExplanation = CurrentPowerState switch
        {
            PowerStateKind.Idle => "System idle / low CPU & GPU activity.",
            PowerStateKind.BrowsingOrOffice => "Light desktop, browsing, or productivity load.",
            PowerStateKind.GamingOr3D => "High GPU 3D load detected.",
            PowerStateKind.RenderingOrCompute => "Sustained heavy CPU/GPU compute workload.",
            PowerStateKind.SleepOrStandby => "Near-zero / standby power draw.",
            _ => "Analyzing telemetry samples."
        };

        PeriodAnalyticsReport? monthReport = null;
        try
        {
            monthReport = await _analytics.GetBillingCycleReportAsync(_store.Settings);
        }
        catch
        {
        }

        _rawInsights = _advisor.Analyze(
            snap.Breakdown,
            monthReport,
            _store.Settings,
            _store.ActiveTariff,
            CurrentPowerState);

        RebuildLocalizedItems();
    }

    private void RebuildLocalizedItems()
    {
        Insights.Clear();
        foreach (var item in _rawInsights)
        {
            var title = _localization.Get(item.TitleKey, item.TitleKey);
            var desc = _localization.Get(item.DescriptionKey, item.DescriptionKey);
            Insights.Add(new LocalizedInsightItem(
                item,
                title,
                desc,
                item.EstimatedMonthlySavingsKwh,
                item.EstimatedMonthlySavingsVnd,
                item.Severity,
                item.ActionNote));
        }
    }
}
