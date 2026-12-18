using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class DiagnosticsViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly SqliteTelemetryDatabase _database;
    private readonly AnalyticsQueryService _analytics;
    private readonly ReportExporter _exporter;

    [ObservableProperty]
    private string _collectorMode = "—";

    [ObservableProperty]
    private string _elevationState = "—";

    [ObservableProperty]
    private string _databasePath = WattScopePaths.ResolveDatabasePath();

    [ObservableProperty]
    private string _dbSizeText = "—";

    [ObservableProperty]
    private string _ipcLatencyText = "—";

    [ObservableProperty]
    private string _activeProvidersText = "—";

    [ObservableProperty]
    private string _integrityStatusText = "Not checked yet";

    [ObservableProperty]
    private string _operationMessage = string.Empty;

    [ObservableProperty]
    private ExportFormat _selectedExportFormat = ExportFormat.Csv;

    [ObservableProperty]
    private DateTime _exportFromDate = DateTime.Today.AddDays(-7);

    [ObservableProperty]
    private DateTime _exportToDate = DateTime.Today;

    public IReadOnlyList<ExportFormat> ExportFormats { get; } = Enum.GetValues<ExportFormat>();
    public ObservableCollection<SensorCapabilityEntry> CapabilityMatrix { get; } = [];

    public DiagnosticsViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        SqliteTelemetryDatabase database,
        AnalyticsQueryService analytics,
        ReportExporter exporter)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _analytics = analytics;
        _exporter = exporter;
    }

    public Task OnActivatedAsync() => RefreshDiagnosticsAsync();

    [RelayCommand]
    private async Task RefreshDiagnosticsAsync()
    {
        try
        {
            var status = await _ipc.GetServiceStatusAsync();
            if (status is not null)
            {
                CollectorMode = status.Mode;
                ElevationState = status.IsElevated ? "Administrator" : "Standard User (Non-Admin)";
                DatabasePath = status.DatabasePath;
                DbSizeText = $"{status.DbSizeBytes / (1024.0 * 1024.0):F2} MB";
                IpcLatencyText = $"{_ipc.LastRoundtripMs:F2} ms";
                ActiveProvidersText = string.Join(", ", status.ActiveProviders);
            }
            else
            {
                CollectorMode = "Offline (Direct DB)";
                DatabasePath = _database.DatabasePath;
                DbSizeText = File.Exists(_database.DatabasePath)
                    ? $"{new FileInfo(_database.DatabasePath).Length / (1024.0 * 1024.0):F2} MB"
                    : "0 MB";
            }

            var caps = await _ipc.GetCapabilityMatrixAsync();
            if (caps.Count == 0 && _store.CurrentSnapshot is not null)
            {
                caps = _store.CurrentSnapshot.Capabilities;
            }

            CapabilityMatrix.Clear();
            foreach (var c in caps)
            {
                CapabilityMatrix.Add(c);
            }
        }
        catch (Exception ex)
        {
            OperationMessage = $"Diagnostics refresh note: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RunIntegrityCheckAsync()
    {
        try
        {
            DatabaseIntegrityReport? report = null;
            try
            {
                report = await _ipc.TriggerIntegrityCheckAsync();
            }
            catch
            {
                // Pipe offline or timed out: fall back cleanly to direct SQLite integrity check.
            }

            report ??= await _database.RunIntegrityCheckAsync();
            IntegrityStatusText = $"{(report.Passed ? "PASS" : "FAIL")} · {report.Detail} ({report.CheckedUtc:HH:mm:ss} UTC)";
        }
        catch (Exception ex)
        {
            IntegrityStatusText = $"Integrity check error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task HotBackupAsync()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "SQLite Database (*.db)|*.db",
            FileName = $"wattscope-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            bool ok = await _ipc.ExportBackupAsync(dlg.FileName);
            if (!ok)
            {
                await _database.BackupDatabaseAsync(dlg.FileName);
            }
            OperationMessage = $"Hot backup completed: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            OperationMessage = $"Backup failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RestoreBackupAsync()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "SQLite Database (*.db)|*.db",
            Title = "Select WattScope Backup Database to Restore"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var report = await _database.RestoreDatabaseAsync(dlg.FileName);
            OperationMessage = report.Passed
                ? $"Database restored & verified: {report.Detail}"
                : $"Restore rejected: {report.Detail}";
            _ = await _ipc.ReloadConfigAsync();
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            OperationMessage = $"Restore failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        var (ext, filter) = SelectedExportFormat switch
        {
            ExportFormat.Csv => (".csv", "CSV UTF-8 (*.csv)|*.csv"),
            ExportFormat.Json => (".json", "JSON (*.json)|*.json"),
            ExportFormat.ExcelXlsx => (".xlsx", "Excel Workbook (*.xlsx)|*.xlsx"),
            ExportFormat.Pdf => (".pdf", "PDF Report (*.pdf)|*.pdf"),
            _ => (".csv", "CSV (*.csv)|*.csv")
        };

        var dlg = new SaveFileDialog
        {
            Filter = filter,
            FileName = $"wattscope-report-{DateTime.Now:yyyyMMdd}{ext}"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var fromUtc = new DateTimeOffset(ExportFromDate.Date, TimeSpan.FromHours(7)).ToUniversalTime();
            var toUtc = new DateTimeOffset(ExportToDate.Date.AddDays(1).AddTicks(-1), TimeSpan.FromHours(7)).ToUniversalTime();
            var report = await _analytics.GetCustomRangeReportAsync(fromUtc, toUtc, _store.Settings);

            await _exporter.ExportAsync(new ExportRequest
            {
                Format = SelectedExportFormat,
                OutputPath = dlg.FileName,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                Language = _store.Settings.Language,
                IncludeApps = true,
                IncludeBilling = true,
                IncludeComponents = true,
                Schedule = _store.ActiveTariff
            }, report);

            OperationMessage = $"Exported {SelectedExportFormat} report to {dlg.FileName}";
        }
        catch (Exception ex)
        {
            OperationMessage = $"Export failed: {ex.Message}";
        }
    }
}
