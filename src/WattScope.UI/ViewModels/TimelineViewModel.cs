using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class TimelineViewModel : ObservableObject, IPageActivatable
{
    private readonly IpcPipeClient _ipc;
    private readonly ITelemetryDatabase _database;
    private readonly ThemeService _theme;

    [ObservableProperty]
    private int _selectedPresetIndex = 1; // 0=1h, 1=24h, 2=7d, 3=30d, 4=1y, 5=Custom

    [ObservableProperty]
    private DateTime _customFromDate = DateTime.Today.AddDays(-7);

    [ObservableProperty]
    private DateTime _customToDate = DateTime.Today;

    [ObservableProperty]
    private TimelineResolution _selectedResolution = TimelineResolution.Minute;

    [ObservableProperty]
    private IReadOnlyList<RollupBucket> _buckets = Array.Empty<RollupBucket>();

    [ObservableProperty]
    private IReadOnlyList<EnergyGapRecord> _gaps = Array.Empty<EnergyGapRecord>();

    [ObservableProperty]
    private double _totalEnergyKwh;

    [ObservableProperty]
    private double _avgWatts;

    [ObservableProperty]
    private double _peakWatts;

    [ObservableProperty]
    private decimal _estimatedCostVnd;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    public IReadOnlyList<TimelineResolution> Resolutions { get; } = Enum.GetValues<TimelineResolution>();
    public ObservableCollection<EnergyGapRecord> GapList { get; } = [];

    public TimelineViewModel(IpcPipeClient ipc, ITelemetryDatabase database, ThemeService theme)
    {
        _ipc = ipc;
        _database = database;
        _theme = theme;
        IsDarkTheme = theme.IsDarkActive;
        _theme.ThemeOrMotionChanged += (_, _) => IsDarkTheme = _theme.IsDarkActive;
    }

    public Task OnActivatedAsync() => LoadTimelineAsync();

    partial void OnSelectedPresetIndexChanged(int value)
    {
        SelectedResolution = value switch
        {
            0 => TimelineResolution.Raw,
            1 => TimelineResolution.Minute,
            2 => TimelineResolution.Minute,
            3 => TimelineResolution.Hour,
            4 => TimelineResolution.Day,
            _ => SelectedResolution
        };
        _ = LoadTimelineAsync();
    }

    partial void OnSelectedResolutionChanged(TimelineResolution value) => _ = LoadTimelineAsync();

    [RelayCommand]
    private async Task LoadTimelineAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var (from, to) = SelectedPresetIndex switch
        {
            0 => (now.AddHours(-1), now),
            1 => (now.AddHours(-24), now),
            2 => (now.AddDays(-7), now),
            3 => (now.AddDays(-30), now),
            4 => (now.AddDays(-365), now),
            _ => (new DateTimeOffset(CustomFromDate.Date, TimeSpan.FromHours(7)).ToUniversalTime(),
                  new DateTimeOffset(CustomToDate.Date.AddDays(1).AddTicks(-1), TimeSpan.FromHours(7)).ToUniversalTime())
        };

        var query = new TimelineQuery(from, to, SelectedResolution, 2000);
        TimelineSeriesResult? result = null;
        try
        {
            result = await _ipc.GetRecentTimelineAsync(query);
        }
        catch
        {
        }

        result ??= await _database.GetTimelineAsync(query);

        // Fallback to Raw if rollup table not yet populated for recent data
        if (result.Buckets.Count == 0 && SelectedResolution != TimelineResolution.Raw)
        {
            result = await _database.GetTimelineAsync(query with { Resolution = TimelineResolution.Raw });
        }

        Buckets = result.Buckets;
        Gaps = result.Gaps;
        TotalEnergyKwh = Math.Round(result.TotalEnergyKwh, 4);
        AvgWatts = Math.Round(result.AvgWatts, 1);
        PeakWatts = Math.Round(result.PeakWatts, 1);
        EstimatedCostVnd = result.EstimatedCostVnd;

        GapList.Clear();
        foreach (var g in result.Gaps)
        {
            GapList.Add(g);
        }
    }
}
