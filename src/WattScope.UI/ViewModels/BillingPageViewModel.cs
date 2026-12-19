using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.TariffUpdater;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class BillingPageViewModel : ObservableObject, IPageActivatable, IDisposable
{
    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly SqliteTelemetryDatabase _database;
    private readonly AnalyticsQueryService _analytics;
    private readonly IBillingEngine _billingEngine;
    private readonly EnergyForecasterAndSimulator _forecaster;
    private readonly ITariffUpdater _tariffUpdater;
    private readonly LocalizationService _localization;
    private CancellationTokenSource? _simDebounceCts;
    private bool _disposed;

    // 1. Cycle Hero
    [ObservableProperty]
    private string _cyclePeriodText = "—";

    [ObservableProperty]
    private string _totalPcKwhText = "0,000 kWh";

    [ObservableProperty]
    private string _totalCostIncVatText = "0 đ";

    [ObservableProperty]
    private string _costBreakdownSubText = string.Empty;

    [ObservableProperty]
    private string _activeTierSummaryText = string.Empty;

    // 2. Editable Billing & Budget Inputs
    [ObservableProperty]
    private BillingCalculationMode _selectedBillingMode = BillingCalculationMode.EvnProgressive;

    [ObservableProperty]
    private decimal _baseHouseholdMonthlyKwh;

    [ObservableProperty]
    private decimal _fixedRateVnd = 3000m;

    [ObservableProperty]
    private bool _includeVat = true;

    [ObservableProperty]
    private int _billingCycleStartDay = 1;

    [ObservableProperty]
    private decimal _monthlyBudgetVnd = 500_000m;

    [ObservableProperty]
    private bool _isHouseholdModeSelected;

    [ObservableProperty]
    private bool _isFixedRateModeSelected;

    [ObservableProperty]
    private string _billingModeGuideText = string.Empty;

    // 3. EVN Tariff Verification Status
    [ObservableProperty]
    private string _activeVersionId = string.Empty;

    [ObservableProperty]
    private string _decisionTitle = string.Empty;

    [ObservableProperty]
    private string _effectiveFromText = string.Empty;

    [ObservableProperty]
    private string _vatRateText = "8%";

    [ObservableProperty]
    private string _sourceDomainText = string.Empty;

    [ObservableProperty]
    private string _tariffMetadataText = string.Empty;

    [ObservableProperty]
    private bool _isVerifiedFromOfficialWeb;

    [ObservableProperty]
    private string _verificationBadgeText = string.Empty;

    [ObservableProperty]
    private string _tariffCheckMessage = string.Empty;

    [ObservableProperty]
    private bool _isCheckingTariff;

    // 4. Budget Progress
    [ObservableProperty]
    private double _budgetProgressPercent;

    [ObservableProperty]
    private string _budgetUsageText = string.Empty;

    [ObservableProperty]
    private string _budgetStateKind = "Emerald"; // Emerald / Warning / Danger

    // 5. 3-Param What-If Cost Simulator
    [ObservableProperty]
    private double _simDeltaWatts = 100.0;

    [ObservableProperty]
    private double _simHoursPerDay = 4.0;

    [ObservableProperty]
    private int _simDaysPerMonth = 30;

    [ObservableProperty]
    private string _simMonthlyKwhText = "0,000 kWh";

    [ObservableProperty]
    private string _simMonthlyCostText = "0 đ";

    [ObservableProperty]
    private string _simMarginalRateText = "0 đ/kWh";

    // 6. Advanced / Reconciliation
    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _reconciliationNote = string.Empty;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    public ObservableCollection<LabeledOption<BillingCalculationMode>> BillingModeOptions { get; } = [];
    public ObservableCollection<TierCostLine> TierLines { get; } = [];
    public ObservableCollection<DailyCostAttribution> DailyAttributions { get; } = [];

    public BillingPageViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        SqliteTelemetryDatabase database,
        AnalyticsQueryService analytics,
        IBillingEngine billingEngine,
        EnergyForecasterAndSimulator forecaster,
        ITariffUpdater tariffUpdater,
        LocalizationService localization)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _analytics = analytics;
        _billingEngine = billingEngine;
        _forecaster = forecaster;
        _tariffUpdater = tariffUpdater;
        _localization = localization;

        IsAdvancedMode = _store.Settings.IsAdvancedMode;

        _store.SettingsUpdated += OnSettingsUpdated;
        _localization.LanguageChanged += OnLanguageChanged;

        RebuildBillingModes();
        LoadFromSettings();
        BindTariffInfo(_store.ActiveTariff);
        RunSimulationImmediate();
    }

    private void OnSettingsUpdated(object? sender, EventArgs e)
    {
        IsAdvancedMode = _store.Settings.IsAdvancedMode;
        RebuildBillingModes();
        LoadFromSettings();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RebuildBillingModes();
        UpdateModeFlags();
        BindTariffInfo(_store.ActiveTariff);
        RunSimulationImmediate();
        _ = RecalculateAsync();
    }

    public async Task OnActivatedAsync()
    {
        LoadFromSettings();
        var dbTariff = await _database.GetActiveTariffAsync();
        if (dbTariff is not null &&
            !string.Equals(dbTariff.ContentSha256, _store.ActiveTariff.ContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            _store.UpdateActiveTariff(dbTariff);
        }
        BindTariffInfo(dbTariff ?? _store.ActiveTariff);
        await RecalculateAsync();
    }

    private void RebuildBillingModes()
    {
        var current = SelectedBillingMode;
        BillingModeOptions.Clear();
        BillingModeOptions.Add(new(BillingCalculationMode.EvnProgressive, _localization.LocalizeBillingMode(BillingCalculationMode.EvnProgressive)));
        BillingModeOptions.Add(new(BillingCalculationMode.FixedRate, _localization.LocalizeBillingMode(BillingCalculationMode.FixedRate)));
        BillingModeOptions.Add(new(BillingCalculationMode.HouseholdIncremental, _localization.LocalizeBillingMode(BillingCalculationMode.HouseholdIncremental)));
        if (IsAdvancedMode || current == BillingCalculationMode.AverageReference)
        {
            BillingModeOptions.Add(new(BillingCalculationMode.AverageReference, _localization.LocalizeBillingMode(BillingCalculationMode.AverageReference)));
        }
        SelectedBillingMode = current;
    }

    private void LoadFromSettings()
    {
        var s = _store.Settings;
        SelectedBillingMode = s.BillingMode;
        BaseHouseholdMonthlyKwh = s.BaseHouseholdMonthlyKwh;
        FixedRateVnd = s.FixedRateVnd;
        IncludeVat = s.IncludeVat;
        BillingCycleStartDay = s.BillingCycleStartDay;
        MonthlyBudgetVnd = s.Alerts.MonthlyBudgetVnd;
        UpdateModeFlags();
    }

    partial void OnSelectedBillingModeChanged(BillingCalculationMode value)
    {
        UpdateModeFlags();
        ScheduleSimulation();
    }

    partial void OnBaseHouseholdMonthlyKwhChanged(decimal value) => ScheduleSimulation();
    partial void OnFixedRateVndChanged(decimal value) => ScheduleSimulation();
    partial void OnIncludeVatChanged(bool value) => ScheduleSimulation();
    partial void OnMonthlyBudgetVndChanged(decimal value) => UpdateBudgetProgress(_store.CurrentSnapshot?.MonthCostVnd ?? 0m);
    partial void OnSimDeltaWattsChanged(double value) => ScheduleSimulation();
    partial void OnSimHoursPerDayChanged(double value) => ScheduleSimulation();
    partial void OnSimDaysPerMonthChanged(int value) => ScheduleSimulation();

    private void UpdateModeFlags()
    {
        IsHouseholdModeSelected = SelectedBillingMode == BillingCalculationMode.HouseholdIncremental;
        IsFixedRateModeSelected = SelectedBillingMode == BillingCalculationMode.FixedRate;

        bool vi = _localization.IsVietnamese;
        BillingModeGuideText = SelectedBillingMode switch
        {
            BillingCalculationMode.EvnProgressive => vi
                ? "Tính riêng PC theo 5 bậc thang EVN từ Bậc 1. Phù hợp nếu muốn biết chi phí độc lập của máy tính."
                : "Bills PC usage independently starting from EVN Tier 1.",
            BillingCalculationMode.FixedRate => vi
                ? "Nhân thẳng số kWh với giá điện phòng trọ/cố định bạn nhập."
                : "Multiplies total kWh by your fixed rental or flat rate.",
            BillingCalculationMode.HouseholdIncremental => vi
                ? "Cộng kWh PC lên trên sản lượng nền của cả nhà để tính đúng bậc giá điện biên đang trả."
                : "Stacks PC kWh on top of your monthly household baseline to find true marginal cost.",
            _ => vi
                ? "Tính theo đơn giá bình quân tham chiếu của biểu giá EVN."
                : "Uses the official average reference rate."
        };
    }

    private void BindTariffInfo(TariffSchedule tariff)
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;

        ActiveVersionId = tariff.VersionId;
        DecisionTitle = string.IsNullOrWhiteSpace(tariff.DecisionTitle)
            ? "Quyết định 2892/QĐ-BCT"
            : tariff.DecisionTitle;
        IsVerifiedFromOfficialWeb = tariff.VerifiedFromOfficialWeb;
        VerificationBadgeText = tariff.VerifiedFromOfficialWeb
            ? (vi ? "Đã xác minh từ nguồn chính thức" : "Verified from Official Source")
            : (vi ? "Bản tham chiếu nội bộ — Chưa xác minh trực tuyến" : "Local Reference — Online Verification Pending");

        EffectiveFromText = WattScopeFormatter.FormatDate(tariff.EffectiveFromUtc, lang);
        VatRateText = $"{tariff.VatRate * 100m:F0}%";
        SourceDomainText = Uri.TryCreate(tariff.SourceUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : (vi ? "Tham chiếu nội bộ" : "Embedded seed");
        TariffMetadataText = vi
            ? $"Hiệu lực: {EffectiveFromText} · VAT: {VatRateText} · Nguồn: {SourceDomainText}"
            : $"Effective: {EffectiveFromText} · VAT: {VatRateText} · Source: {SourceDomainText}";
    }

    [RelayCommand]
    public async Task RecalculateAsync()
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;

        var previewSettings = _store.Settings with
        {
            BillingMode = SelectedBillingMode,
            BaseHouseholdMonthlyKwh = Math.Max(0m, BaseHouseholdMonthlyKwh),
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            IncludeVat = IncludeVat,
            BillingCycleStartDay = Math.Clamp(BillingCycleStartDay, 1, 28)
        };

        var report = await _analytics.GetBillingCycleReportAsync(previewSettings);
        var b = report.Billing;

        var vnTz = EvnReferenceSeeds.GetVietnamTimeZone();
        var startDt = new DateTimeOffset(b.CycleStartDate.ToDateTime(TimeOnly.MinValue), vnTz.GetUtcOffset(b.CycleStartDate.ToDateTime(TimeOnly.MinValue)));
        var endDt = new DateTimeOffset(b.CycleEndDate.ToDateTime(TimeOnly.MinValue), vnTz.GetUtcOffset(b.CycleEndDate.ToDateTime(TimeOnly.MinValue)));
        CyclePeriodText = $"{WattScopeFormatter.FormatDate(startDt, lang)} → {WattScopeFormatter.FormatDate(endDt, lang)}";

        TotalPcKwhText = WattScopeFormatter.FormatKwh((double)b.TotalPcEnergyKwh, lang);
        TotalCostIncVatText = WattScopeFormatter.FormatVnd(b.TotalCostIncVatVnd, lang);
        CostBreakdownSubText = vi
            ? $"Trước thuế: {WattScopeFormatter.FormatVnd(b.TotalCostExVatVnd, lang)} · VAT: {WattScopeFormatter.FormatVnd(b.VatVnd, lang)}"
            : $"Ex-VAT: {WattScopeFormatter.FormatVnd(b.TotalCostExVatVnd, lang)} · VAT: {WattScopeFormatter.FormatVnd(b.VatVnd, lang)}";

        var activeTier = b.TierBreakdown.LastOrDefault(t => t.KwhInTier > 0m) ?? b.TierBreakdown.FirstOrDefault();
        ActiveTierSummaryText = activeTier is not null
            ? (vi ? $"Đang ở Bậc {activeTier.TierNumber} ({WattScopeFormatter.FormatVnd(activeTier.UnitPriceExVatVnd, lang)}/kWh)"
                  : $"Active Tier {activeTier.TierNumber} ({WattScopeFormatter.FormatVnd(activeTier.UnitPriceExVatVnd, lang)}/kWh)")
            : _localization.LocalizeBillingMode(SelectedBillingMode);

        TierLines.Clear();
        foreach (var t in b.TierBreakdown)
        {
            TierLines.Add(t);
        }

        DailyAttributions.Clear();
        decimal dailySum = 0m;
        foreach (var d in b.DailyAttributions)
        {
            DailyAttributions.Add(d);
            dailySum += d.CostIncVatVnd;
        }

        ReconciliationNote = vi
            ? $"Đối soát ngày: {WattScopeFormatter.FormatVnd(dailySum, lang)} vs Tổng kỳ: {WattScopeFormatter.FormatVnd(b.TotalCostIncVatVnd, lang)} (Sai lệch = {WattScopeFormatter.FormatVnd(dailySum - b.TotalCostIncVatVnd, lang)})"
            : $"Daily sum: {WattScopeFormatter.FormatVnd(dailySum, lang)} vs Cycle: {WattScopeFormatter.FormatVnd(b.TotalCostIncVatVnd, lang)} (Drift = {WattScopeFormatter.FormatVnd(dailySum - b.TotalCostIncVatVnd, lang)})";

        UpdateBudgetProgress(b.TotalCostIncVatVnd);
        RunSimulationImmediate();
    }

    private void UpdateBudgetProgress(decimal currentCostVnd)
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;
        var budget = Math.Max(0m, MonthlyBudgetVnd);
        double pct = budget > 0m ? (double)(currentCostVnd / budget) * 100.0 : 0.0;
        BudgetProgressPercent = Math.Clamp(pct, 0.0, 100.0);
        BudgetStateKind = pct >= 100.0 ? "Danger" : (pct >= 80.0 ? "Warning" : "Emerald");
        BudgetUsageText = vi
            ? $"{WattScopeFormatter.FormatVnd(currentCostVnd, lang)} / {WattScopeFormatter.FormatVnd(budget, lang)} ({pct:F0}%)"
            : $"{WattScopeFormatter.FormatVnd(currentCostVnd, lang)} / {WattScopeFormatter.FormatVnd(budget, lang)} ({pct:F0}%)";
    }

    private void ScheduleSimulation()
    {
        _simDebounceCts?.Cancel();
        _simDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _simDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                System.Windows.Application.Current?.Dispatcher.Invoke(RunSimulationImmediate);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void RunSimulationImmediate()
    {
        var lang = _localization.CurrentLanguage;
        var scenario = new SimulationScenario(
            "What-If",
            SimDeltaWatts,
            SimHoursPerDay,
            SimDaysPerMonth,
            _store.ActiveTariff,
            Math.Max(0m, BaseHouseholdMonthlyKwh),
            IncludeVat);

        var res = _forecaster.SimulateScenario(scenario, SelectedBillingMode, Math.Max(0m, FixedRateVnd));
        SimMonthlyKwhText = WattScopeFormatter.FormatKwh((double)res.MonthlyKwhDelta, lang);
        SimMonthlyCostText = WattScopeFormatter.FormatVnd(res.MonthlyCostDeltaVnd, lang);
        SimMarginalRateText = $"{WattScopeFormatter.FormatVnd(res.EffectiveMarginalRatePerKwhVnd, lang)}/kWh";
    }

    [RelayCommand]
    private async Task SaveBillingSettingsAsync()
    {
        var updated = _store.Settings with
        {
            BillingMode = SelectedBillingMode,
            BaseHouseholdMonthlyKwh = Math.Max(0m, BaseHouseholdMonthlyKwh),
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            IncludeVat = IncludeVat,
            BillingCycleStartDay = Math.Clamp(BillingCycleStartDay, 1, 28),
            Alerts = _store.Settings.Alerts with
            {
                MonthlyBudgetVnd = Math.Max(0m, MonthlyBudgetVnd)
            }
        };

        await _store.SaveAndReloadSettingsAsync(updated);
        await RecalculateAsync();
        SaveStatus = _localization.IsVietnamese
            ? "Đã lưu cấu hình tiền điện & ngân sách."
            : "Billing & budget configuration saved.";
    }

    [RelayCommand]
    private async Task CheckOfficialUpdatesAsync()
    {
        IsCheckingTariff = true;
        TariffCheckMessage = _localization.IsVietnamese
            ? "Đang kiểm tra biểu giá EVN từ nguồn chính thức..."
            : "Checking official EVN tariff sources...";

        try
        {
            TariffUpdateOutcome? outcome = null;
            try
            {
                outcome = await _ipc.TriggerTariffCheckAsync();
            }
            catch
            {
                outcome = null;
            }

            outcome ??= await _tariffUpdater.CheckForUpdatesAsync(force: true);
            if (outcome.Schedule is not null)
            {
                if (outcome.Status == TariffUpdateStatus.Updated)
                {
                    await _database.SaveTariffAsync(outcome.Schedule);
                    _store.UpdateActiveTariff(outcome.Schedule);
                    try { _ = await _ipc.ReloadConfigAsync(); } catch { }
                }
                else if (outcome.Status == TariffUpdateStatus.AlreadyUpToDate &&
                         !string.Equals(outcome.Schedule.ContentSha256, _store.ActiveTariff.ContentSha256, StringComparison.OrdinalIgnoreCase))
                {
                    _store.UpdateActiveTariff(outcome.Schedule);
                }
                BindTariffInfo(outcome.Schedule);
            }

            TariffCheckMessage = outcome.Message;
            await RecalculateAsync();
        }
        finally
        {
            IsCheckingTariff = false;
        }
    }

    [RelayCommand]
    private async Task ImportLocalManifestAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON Tariff Manifest (*.json)|*.json",
            Title = _localization.IsVietnamese ? "Chọn tệp biểu giá EVN (.json)" : "Select EVN Tariff Manifest"
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        await ImportLocalManifestFromPathAsync(dlg.FileName);
    }

    public async Task ImportLocalManifestFromPathAsync(string filePath)
    {
        using var updater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            LocalManifestPath = filePath
        });
        var outcome = await updater.CheckForUpdatesAsync(force: true);
        if (outcome.Schedule is not null && outcome.Status == TariffUpdateStatus.Updated)
        {
            await _database.SaveTariffAsync(outcome.Schedule);
            _store.UpdateActiveTariff(outcome.Schedule);
            try { _ = await _ipc.ReloadConfigAsync(); } catch { }
            BindTariffInfo(outcome.Schedule);
            await RecalculateAsync();
        }

        TariffCheckMessage = outcome.Message;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _simDebounceCts?.Cancel();
        _simDebounceCts?.Dispose();
        _store.SettingsUpdated -= OnSettingsUpdated;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
