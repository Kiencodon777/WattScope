using System.ComponentModel;
using System.Windows;
using WattScope.UI.Services;
using WattScope.UI.ViewModels;

namespace WattScope.UI;

public partial class MainWindow : Window
{
    private readonly AppStateStore _store;
    private readonly ThemeService _themeService;

    public bool AllowRealClose { get; set; }

    public MainWindow(MainViewModel viewModel, AppStateStore store, ThemeService themeService)
    {
        InitializeComponent();
        DataContext = viewModel;
        _store = store;
        _themeService = themeService;

        Loaded += (_, _) =>
        {
            _themeService.ApplyBackdrop(this);
            viewModel.UpdateSidebarForWidth(ActualWidth);
        };
        SizeChanged += (_, e) => viewModel.UpdateSidebarForWidth(e.NewSize.Width);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowRealClose && _store.Settings.MinimizeToTray && !_store.Settings.CloseUiFreesMemory)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disp)
        {
            disp.Dispose();
        }
        DataContext = null;
        base.OnClosed(e);
    }
}
