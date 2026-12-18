using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.TariffUpdater;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class TariffManagerViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly SqliteTelemetryDatabase _database;
    private readonly ITariffUpdater _tariffUpdater;
    private readonly LocalizationService _localization;

    [ObservableProperty]
    private string _activeVersionId = string.Empty;

    [ObservableProperty]
    private string _verificationBadgeText = string.Empty;

    [ObservableProperty]
    private bool _isVerifiedFromOfficialWeb;

    [ObservableProperty]
    private bool _showOfflineFallbackBanner;

    [ObservableProperty]
    private string _sourceUrl = string.Empty;

    [ObservableProperty]
    private string _contentSha256 = string.Empty;

    [ObservableProperty]
    private string _effectiveFromText = string.Empty;

    [ObservableProperty]
    private string _vatRateText = "8%";

    [ObservableProperty]
    private string _lastCheckMessage = string.Empty;

    [ObservableProperty]
    private bool _isChecking;

    public ObservableCollection<TariffTier> ActiveTiers { get; } = [];
    public ObservableCollection<TariffSchedule> HistoricalTariffs { get; } = [];

    public TariffManagerViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        SqliteTelemetryDatabase database,
        ITariffUpdater tariffUpdater,
        LocalizationService localization)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _tariffUpdater = tariffUpdater;
        _localization = localization;

        _localization.LanguageChanged += (_, _) => BindActiveTariff(_store.ActiveTariff);
        BindActiveTariff(_store.ActiveTariff);
    }

    public async Task OnActivatedAsync()
    {
        await RefreshListAsync();
    }

    private void BindActiveTariff(TariffSchedule tariff)
    {
        ActiveVersionId = tariff.VersionId;
        IsVerifiedFromOfficialWeb = tariff.VerifiedFromOfficialWeb;
        ShowOfflineFallbackBanner = !tariff.VerifiedFromOfficialWeb;
        VerificationBadgeText = tariff.VerifiedFromOfficialWeb
            ? _localization.Get("Tariff.VerifiedBadge")
            : _localization.Get("Tariff.ReferenceSeedBadge");

        SourceUrl = tariff.SourceUrl;
        ContentSha256 = tariff.ContentSha256;
        EffectiveFromText = tariff.EffectiveFromUtc.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd HH:mm (+07)");
        VatRateText = $"{tariff.VatRate * 100m:F0}%";

        ActiveTiers.Clear();
        foreach (var t in tariff.Tiers)
        {
            ActiveTiers.Add(t);
        }
    }

    [RelayCommand]
    private async Task RefreshListAsync()
    {
        var active = await _database.GetActiveTariffAsync() ?? _store.ActiveTariff;
        BindActiveTariff(active);

        var all = await _database.ListTariffsAsync();
        HistoricalTariffs.Clear();
        foreach (var item in all)
        {
            HistoricalTariffs.Add(item);
        }
    }

    [RelayCommand]
    private async Task CheckOfficialUpdatesAsync()
    {
        IsChecking = true;
        LastCheckMessage = "Checking official EVN / MOIT / ChinhPhu sources...";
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
                    _ = await _ipc.ReloadConfigAsync();
                }
                BindActiveTariff(outcome.Schedule);
            }

            ShowOfflineFallbackBanner = outcome.Status == TariffUpdateStatus.OfflineCachedFallback || !IsVerifiedFromOfficialWeb;
            LastCheckMessage = $"[{outcome.Status}] {outcome.Message}";
            await RefreshListAsync();
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand]
    private async Task ImportLocalManifestAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON Tariff Manifest (*.json)|*.json",
            Title = "Select Checksummed EVN Tariff Manifest"
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        using var updater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            LocalManifestPath = dlg.FileName
        });
        var outcome = await updater.CheckForUpdatesAsync(force: true);
        if (outcome.Schedule is not null && outcome.Status == TariffUpdateStatus.Updated)
        {
            await _database.SaveTariffAsync(outcome.Schedule);
            _ = await _ipc.ReloadConfigAsync();
            BindActiveTariff(outcome.Schedule);
            await RefreshListAsync();
        }

        LastCheckMessage = $"[{outcome.Status}] {outcome.Message}";
    }
}
