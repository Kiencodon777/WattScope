using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.UI.Controls;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public enum HistoryTimePreset
{
    Today = 0,
    Yesterday = 1,
    Last7Days = 2,
    Last30Days = 3,
    ThisMonth = 4,
    LastMonth = 5,
    ThisYear = 6,
    Custom = 7
}

public sealed record LocalizedGapItem(
    string StartText,
    string EndText,
    string DurationText,
    string ReasonText,
    string Note);

public sealed partial class HistoryViewModel : ObservableObject, IPageActivatable, IDisposable
{
    private static readonly TimeZoneInfo VnTz = EvnReferenceSeeds.GetVietnamTimeZone();

    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly ITelemetryDatabase _database;
    private readonly ThemeService _theme;
    private readonly LocalizationService _localization;
    private bool _disposed;
    private TimelineSeriesResult? _lastRawResult;

    [ObservableProperty]
    private HistoryTimePreset _selectedPreset = HistoryTimePreset.Today;

    [ObservableProperty]
    private DateTime _customFromDate = DateTime.Today.AddDays(-6);

    [ObservableProperty]
    private DateTime _customToDate = DateTime.Today;

    [ObservableProperty]
    private bool _isCustomRangeSelected;

    [ObservableProperty]
    private ChartMetric _selectedMetric = ChartMetric.Watts;

    [ObservableProperty]
    private IReadOnlyList<RollupBucket> _buckets = Array.Empty<RollupBucket>();

    [ObservableProperty]
    private IReadOnlyList<EnergyGapRecord> _gaps = Array.Empty<EnergyGapRecord>();

    [ObservableProperty]
    private RollupBucket? _selectedBucket;

    [ObservableProperty]
    private bool _hasSelectedDay;

    [ObservableProperty]
    private string _selectedDayTitle = string.Empty;

    [ObservableProperty]
    private string _selectedDayEnergyText = string.Empty;

    [ObservableProperty]
    private string _selectedDayCostText = string.Empty;

    [ObservableProperty]
    private string _selectedDayPowerText = string.Empty;

    [ObservableProperty]
    private string _selectedDayGapCountText = string.Empty;

    [ObservableProperty]
    private string _totalEnergyText = "0,000 kWh";

    [ObservableProperty]
    private string _avgPowerText = "0,0 W";

    [ObservableProperty]
    private string _peakPowerText = "0,0 W";

    [ObservableProperty]
    private string _estimatedCostText = "0 đ";

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private string _languageCode = "vi-VN";

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _gapSummaryBadgeText = string.Empty;

    public ObservableCollection<LabeledOption<HistoryTimePreset>> PresetOptions { get; } = [];
    public ObservableCollection<LocalizedGapItem> GapList { get; } = [];

    public HistoryViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        ITelemetryDatabase database,
        ThemeService theme,
        LocalizationService localization)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _theme = theme;
        _localization = localization;

        IsDarkTheme = theme.IsDarkActive;
        LanguageCode = localization.CurrentLanguage;
        IsAdvancedMode = store.Settings.IsAdvancedMode;

        _theme.ThemeOrMotionChanged += OnThemeChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        _store.SettingsUpdated += OnSettingsUpdated;

        RebuildPresetOptions();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => IsDarkTheme = _theme.IsDarkActive;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        LanguageCode = _localization.CurrentLanguage;
        RebuildPresetOptions();
        if (_lastRawResult is not null)
        {
            ApplyResult(_lastRawResult);
        }
    }

    private void OnSettingsUpdated(object? sender, EventArgs e)
    {
        IsAdvancedMode = _store.Settings.IsAdvancedMode;
    }

    private void RebuildPresetOptions()
    {
        var current = SelectedPreset;
        bool vi = _localization.IsVietnamese;
        PresetOptions.Clear();
        PresetOptions.Add(new(HistoryTimePreset.Today, vi ? "Hôm nay" : "Today"));
        PresetOptions.Add(new(HistoryTimePreset.Yesterday, vi ? "Hôm qua" : "Yesterday"));
        PresetOptions.Add(new(HistoryTimePreset.Last7Days, vi ? "7 ngày" : "Last 7 Days"));
        PresetOptions.Add(new(HistoryTimePreset.Last30Days, vi ? "30 ngày" : "Last 30 Days"));
        PresetOptions.Add(new(HistoryTimePreset.ThisMonth, vi ? "Tháng này" : "This Month"));
        PresetOptions.Add(new(HistoryTimePreset.LastMonth, vi ? "Tháng trước" : "Last Month"));
        PresetOptions.Add(new(HistoryTimePreset.ThisYear, vi ? "Năm nay" : "This Year"));
        PresetOptions.Add(new(HistoryTimePreset.Custom, vi ? "Tùy chỉnh" : "Custom"));
        SelectedPreset = current;
    }

    public Task OnActivatedAsync() => LoadTimelineAsync();

    partial void OnSelectedPresetChanged(HistoryTimePreset value)
    {
        IsCustomRangeSelected = value == HistoryTimePreset.Custom;
        _ = LoadTimelineAsync();
    }

    partial void OnSelectedBucketChanged(RollupBucket? value)
    {
        UpdateDayDrilldown(value);
    }

    [RelayCommand]
    private void SetMetric(string? metricName)
    {
        if (Enum.TryParse<ChartMetric>(metricName, ignoreCase: true, out var metric))
        {
            SelectedMetric = metric;
        }
    }

    public void SelectBucket(RollupBucket? bucket)
    {
        SelectedBucket = bucket;
        UpdateDayDrilldown(bucket);
    }

    [RelayCommand]
    private async Task LoadTimelineAsync()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, VnTz).DateTime);

        var (startDate, endDate, resolution) = ResolveRange(SelectedPreset, localToday, CustomFromDate, CustomToDate);
        var fromUtc = new DateTimeOffset(startDate.ToDateTime(TimeOnly.MinValue), VnTz.GetUtcOffset(startDate.ToDateTime(TimeOnly.MinValue))).ToUniversalTime();
        var endLocal = endDate.AddDays(1).ToDateTime(TimeOnly.MinValue).AddTicks(-1);
        var toUtc = new DateTimeOffset(endLocal, VnTz.GetUtcOffset(endLocal)).ToUniversalTime();
        if (toUtc > nowUtc && SelectedPreset != HistoryTimePreset.Custom && SelectedPreset != HistoryTimePreset.Yesterday && SelectedPreset != HistoryTimePreset.LastMonth)
        {
            toUtc = nowUtc;
        }

        var query = new TimelineQuery(fromUtc, toUtc, resolution, 2000);
        TimelineSeriesResult? result = null;
        try
        {
            result = await _ipc.GetRecentTimelineAsync(query);
        }
        catch
        {
        }

        result ??= await _database.GetTimelineAsync(query);
        if (result.Buckets.Count == 0 && resolution != TimelineResolution.Raw)
        {
            result = await _database.GetTimelineAsync(query with { Resolution = TimelineResolution.Raw });
        }

        _lastRawResult = result;
        ApplyResult(result, startDate, endDate);
    }

    private void ApplyResult(TimelineSeriesResult result, DateOnly? rangeStart = null, DateOnly? rangeEnd = null)
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;

        bool isMultiDay = SelectedPreset is HistoryTimePreset.Last7Days
            or HistoryTimePreset.Last30Days
            or HistoryTimePreset.ThisMonth
            or HistoryTimePreset.LastMonth
            or HistoryTimePreset.ThisYear
            || (SelectedPreset == HistoryTimePreset.Custom && (CustomToDate.Date - CustomFromDate.Date).TotalDays >= 2);

        Buckets = isMultiDay
            ? AggregateByVietnamCalendarDay(result.Buckets)
            : result.Buckets;

        Gaps = result.Gaps;

        TotalEnergyText = WattScopeFormatter.FormatKwh(result.TotalEnergyKwh, lang);
        AvgPowerText = WattScopeFormatter.FormatWatts(result.AvgWatts, lang);
        PeakPowerText = WattScopeFormatter.FormatWatts(result.PeakWatts, lang);
        EstimatedCostText = WattScopeFormatter.FormatVnd(result.EstimatedCostVnd, lang);

        GapList.Clear();
        foreach (var g in result.Gaps)
        {
            var dur = g.EndUtc > g.StartUtc ? (g.EndUtc - g.StartUtc).TotalMinutes : 0.0;
            GapList.Add(new LocalizedGapItem(
                WattScopeFormatter.FormatDateTime(g.StartUtc, lang),
                WattScopeFormatter.FormatDateTime(g.EndUtc, lang),
                vi ? $"{dur:N1} phút" : $"{dur:N1} min",
                _localization.LocalizeGapReason(g.Reason),
                g.Note));
        }

        GapSummaryBadgeText = result.Gaps.Count > 0
            ? (vi ? $"{result.Gaps.Count} khoảng nghỉ / thiếu dữ liệu" : $"{result.Gaps.Count} telemetry gaps")
            : (vi ? "Không có khoảng ngắt" : "No gaps");

        if (Buckets.Count > 0)
        {
            var target = SelectedBucket is not null
                ? Buckets.FirstOrDefault(b => b.BucketStartUtc == SelectedBucket.BucketStartUtc) ?? Buckets[^1]
                : Buckets[^1];
            UpdateDayDrilldown(target);
        }
        else
        {
            UpdateDayDrilldown(null);
        }
    }

    public static IReadOnlyList<RollupBucket> AggregateByVietnamCalendarDay(IReadOnlyList<RollupBucket> buckets)
    {
        if (buckets.Count == 0)
        {
            return Array.Empty<RollupBucket>();
        }

        return buckets
            .GroupBy(b => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(b.BucketStartUtc, VnTz).DateTime))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var dayLocal = g.Key.ToDateTime(new TimeOnly(12, 0));
                var dayUtc = new DateTimeOffset(dayLocal, VnTz.GetUtcOffset(dayLocal)).ToUniversalTime();
                var totalCount = Math.Max(1, g.Sum(x => Math.Max(1, x.SampleCount)));
                var weightedAvg = g.Sum(x => x.AvgWatts * Math.Max(1, x.SampleCount)) / totalCount;
                var minW = g.Min(x => x.MinWatts);
                var maxW = g.Max(x => x.MaxWatts);
                var sumWh = g.Sum(x => x.EnergyWh);
                var sumCost = g.Sum(x => x.CostVnd);
                var tariffId = g.Last().TariffVersionId;
                return new RollupBucket(dayUtc, weightedAvg, minW, maxW, sumWh, sumCost, tariffId, totalCount);
            })
            .ToList();
    }

    private void UpdateDayDrilldown(RollupBucket? bucket)
    {
        if (bucket is null)
        {
            HasSelectedDay = false;
            return;
        }

        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;
        var localDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bucket.BucketStartUtc, VnTz).DateTime);
        var dayStartLocal = localDay.ToDateTime(TimeOnly.MinValue);
        var dayStartUtc = new DateTimeOffset(dayStartLocal, VnTz.GetUtcOffset(dayStartLocal)).ToUniversalTime();
        var dayEndUtc = dayStartUtc.AddDays(1);

        var sourceBuckets = _lastRawResult?.Buckets is { Count: > 0 } raw ? raw : Buckets;
        var dayBuckets = sourceBuckets
            .Where(b => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(b.BucketStartUtc, VnTz).DateTime) == localDay)
            .ToList();
        if (dayBuckets.Count == 0)
        {
            dayBuckets.Add(bucket);
        }

        double sumWh = dayBuckets.Sum(b => b.EnergyWh);
        decimal sumCost = dayBuckets.Sum(b => b.CostVnd);
        long totalCount = Math.Max(1, dayBuckets.Sum(b => Math.Max(1L, (long)b.SampleCount)));
        double meanAvgWatts = dayBuckets.Sum(b => b.AvgWatts * Math.Max(1, b.SampleCount)) / totalCount;
        double peakWatts = dayBuckets.Max(b => b.MaxWatts);
        double activeMinutes = EstimateActiveMinutes(sourceBuckets, dayBuckets);
        int dayGaps = Gaps.Count(g => g.EndUtc >= dayStartUtc && g.StartUtc <= dayEndUtc);

        HasSelectedDay = true;
        SelectedDayTitle = WattScopeFormatter.FormatDate(bucket.BucketStartUtc, lang);
        SelectedDayEnergyText = WattScopeFormatter.FormatKwh(sumWh / 1000.0, lang);
        SelectedDayCostText = WattScopeFormatter.FormatVnd(sumCost, lang);
        SelectedDayPowerText = vi
            ? $"TB {WattScopeFormatter.FormatWatts(meanAvgWatts, lang)} · Đỉnh {WattScopeFormatter.FormatWatts(peakWatts, lang)}"
            : $"Avg {WattScopeFormatter.FormatWatts(meanAvgWatts, lang)} · Peak {WattScopeFormatter.FormatWatts(peakWatts, lang)}";
        SelectedDayGapCountText = vi
            ? $"{activeMinutes:F0} phút hoạt động · {dayGaps} khoảng nghỉ"
            : $"{activeMinutes:F0} active min · {dayGaps} gap(s)";
    }

    private static double EstimateActiveMinutes(IReadOnlyList<RollupBucket> series, IReadOnlyList<RollupBucket> dayBuckets)
    {
        if (dayBuckets.Count == 0)
        {
            return 0.0;
        }

        if (series.Count >= 2)
        {
            var deltas = new List<double>();
            for (int i = 1; i < series.Count; i++)
            {
                double m = (series[i].BucketStartUtc - series[i - 1].BucketStartUtc).TotalMinutes;
                if (m > 0 && m <= 1440)
                {
                    deltas.Add(m);
                }
            }

            if (deltas.Count > 0)
            {
                deltas.Sort();
                double medianMin = deltas[deltas.Count / 2];
                if (medianMin <= 2.0)
                {
                    return dayBuckets.Count * Math.Max(1.0, Math.Round(medianMin));
                }
                if (medianMin <= 90.0)
                {
                    return dayBuckets.Count * 60.0;
                }
            }
        }

        return Math.Max(1.0, Math.Round(dayBuckets.Sum(b => Math.Max(1, b.SampleCount)) / 60.0));
    }

    private static (DateOnly Start, DateOnly End, TimelineResolution Resolution) ResolveRange(
        HistoryTimePreset preset,
        DateOnly today,
        DateTime customFrom,
        DateTime customTo) => preset switch
    {
        HistoryTimePreset.Today => (today, today, TimelineResolution.Minute),
        HistoryTimePreset.Yesterday => (today.AddDays(-1), today.AddDays(-1), TimelineResolution.Minute),
        HistoryTimePreset.Last7Days => (today.AddDays(-6), today, TimelineResolution.Hour),
        HistoryTimePreset.Last30Days => (today.AddDays(-29), today, TimelineResolution.Hour),
        HistoryTimePreset.ThisMonth => (new DateOnly(today.Year, today.Month, 1), today, TimelineResolution.Hour),
        HistoryTimePreset.LastMonth =>
            (new DateOnly(today.AddMonths(-1).Year, today.AddMonths(-1).Month, 1),
             new DateOnly(today.Year, today.Month, 1).AddDays(-1),
             TimelineResolution.Hour),
        HistoryTimePreset.ThisYear => (new DateOnly(today.Year, 1, 1), today, TimelineResolution.Day),
        _ =>
            (DateOnly.FromDateTime(customFrom.Date),
             DateOnly.FromDateTime(customTo.Date < customFrom.Date ? customFrom.Date : customTo.Date),
             (customTo.Date - customFrom.Date).TotalDays <= 2 ? TimelineResolution.Minute : TimelineResolution.Hour)
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _theme.ThemeOrMotionChanged -= OnThemeChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        _store.SettingsUpdated -= OnSettingsUpdated;
    }
}
