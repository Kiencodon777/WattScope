using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class ApplicationsViewModel : ObservableObject, IPageActivatable
{
    private const string BasePrivacyNote = "Privacy invariant: CPU/GPU/Disk/RAM metrics only (no window titles, keystrokes, or browser history).";

    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly ITelemetryDatabase _database;
    private readonly AppEnergyProfiler _liveProfiler;

    [ObservableProperty]
    private int _selectedWindowIndex = 0; // 0=Live, 1=1h, 2=24h, 3=7d

    [ObservableProperty]
    private double _totalPcAcWatts;

    [ObservableProperty]
    private double _appsSumWatts;

    [ObservableProperty]
    private double _systemBackgroundWatts;

    [ObservableProperty]
    private double _unallocatedWatts;

    [ObservableProperty]
    private string _statusNote = BasePrivacyNote;

    public ObservableCollection<AppEnergySample> Apps { get; } = [];

    public ApplicationsViewModel(AppStateStore store, IpcPipeClient ipc, ITelemetryDatabase database)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _liveProfiler = new AppEnergyProfiler(new WindowsProcessMetricsSource());

        _store.SnapshotUpdated += (_, _) =>
        {
            if (SelectedWindowIndex == 0)
            {
                _ = RefreshAsync();
            }
        };
    }

    public Task OnActivatedAsync() => RefreshAsync();

    partial void OnSelectedWindowIndexChanged(int value) => _ = RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var snap = _store.CurrentSnapshot;
        if (SelectedWindowIndex == 0)
        {
            await RefreshLiveAsync(snap);
            return;
        }

        await RefreshHistoricalAsync(snap);
    }

    private async Task RefreshLiveAsync(LiveSnapshotDto? snap)
    {
        if (snap is null)
        {
            return;
        }

        IReadOnlyList<AppEnergySample> ipcApps = snap.TopApps;
        if (ipcApps.Count == 0 && _store.IsConnected)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                ipcApps = await _ipc.GetAppEnergyAsync(now.AddMinutes(-2), now);
            }
            catch
            {
            }
        }

        var localResult = await _liveProfiler.SampleProcessesAsync(snap.Breakdown, TimeSpan.FromSeconds(1));

        if (ipcApps.Count > 0)
        {
            double totalAc = Math.Max(0.0, snap.Breakdown.PPcAcWatts);
            double appsSum = ipcApps.Sum(a => Math.Max(0.0, a.AttributedWatts));
            double sysBg = Math.Min(localResult.SystemBackgroundWatts, Math.Max(0.0, totalAc - appsSum));
            double unallocated = Math.Max(0.0, totalAc - appsSum - sysBg);

            TotalPcAcWatts = Math.Round(totalAc, 2);
            AppsSumWatts = Math.Round(appsSum, 2);
            SystemBackgroundWatts = Math.Round(sysBg, 2);
            UnallocatedWatts = Math.Round(unallocated, 2);
            StatusNote = $"{BasePrivacyNote} · Collector GPU% attribution active.";

            Apps.Clear();
            foreach (var a in ipcApps.Take(40))
            {
                Apps.Add(a);
            }
        }
        else
        {
            TotalPcAcWatts = Math.Round(localResult.TotalPcAcWatts, 2);
            SystemBackgroundWatts = Math.Round(localResult.SystemBackgroundWatts, 2);
            UnallocatedWatts = Math.Round(localResult.UnallocatedWatts, 2);
            AppsSumWatts = Math.Round(localResult.Apps.Sum(a => a.AttributedWatts), 2);
            StatusNote = $"{BasePrivacyNote} · Offline fallback (GPU% counters require collector).";

            Apps.Clear();
            foreach (var a in localResult.Apps.Take(40))
            {
                Apps.Add(a);
            }
        }
    }

    private async Task RefreshHistoricalAsync(LiveSnapshotDto? snap)
    {
        var now = DateTimeOffset.UtcNow;
        var from = SelectedWindowIndex switch
        {
            1 => now.AddHours(-1),
            2 => now.AddHours(-24),
            _ => now.AddDays(-7)
        };

        try
        {
            IReadOnlyList<AppEnergySample> items;
            try
            {
                items = await _ipc.GetAppEnergyAsync(from, now);
            }
            catch
            {
                items = await _database.GetTopAppsAsync(from, now, 30);
            }

            if (items.Count == 0)
            {
                items = await _database.GetTopAppsAsync(from, now, 30);
            }

            var resolution = SelectedWindowIndex switch
            {
                1 => TimelineResolution.Minute,
                2 => TimelineResolution.Minute,
                _ => TimelineResolution.Hour
            };
            var query = new TimelineQuery(from, now, resolution, 2000);

            TimelineSeriesResult? timeline = null;
            try
            {
                timeline = await _ipc.GetRecentTimelineAsync(query);
            }
            catch
            {
            }

            timeline ??= await _database.GetTimelineAsync(query);
            if (timeline.Buckets.Count == 0 && resolution != TimelineResolution.Raw)
            {
                timeline = await _database.GetTimelineAsync(query with { Resolution = TimelineResolution.Raw });
            }

            Apps.Clear();
            foreach (var a in items)
            {
                Apps.Add(a);
            }

            double appsSum = items.Sum(a => Math.Max(0.0, a.AttributedWatts));
            double monAndExt = snap is not null ? snap.Breakdown.PMonitorsWatts + snap.Breakdown.PExternalWatts : 0.0;
            double totalPcAc = timeline.Buckets.Count > 0
                ? Math.Max(appsSum, timeline.AvgWatts - monAndExt)
                : Math.Max(appsSum, snap?.Breakdown.PPcAcWatts ?? appsSum);

            double residual = Math.Max(0.0, totalPcAc - appsSum);
            double sysBg = 0.0;
            if (residual > 0.0 && snap is not null)
            {
                var localBaseline = await _liveProfiler.SampleProcessesAsync(snap.Breakdown, TimeSpan.FromSeconds(1));
                double denom = localBaseline.SystemBackgroundWatts + localBaseline.UnallocatedWatts;
                double sysShare = denom > 1e-6 ? Math.Clamp(localBaseline.SystemBackgroundWatts / denom, 0.0, 1.0) : 0.0;
                sysBg = residual * sysShare;
            }
            double unallocated = Math.Max(0.0, totalPcAc - appsSum - sysBg);

            TotalPcAcWatts = Math.Round(totalPcAc, 2);
            AppsSumWatts = Math.Round(appsSum, 2);
            SystemBackgroundWatts = Math.Round(sysBg, 2);
            UnallocatedWatts = Math.Round(unallocated, 2);
            StatusNote = $"{BasePrivacyNote} · Historical conservation across {(now - from).TotalHours:F0}h window.";
        }
        catch
        {
        }
    }
}
