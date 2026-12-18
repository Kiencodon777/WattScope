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

        Loaded += (_, _) => _themeService.ApplyBackdrop(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowRealClose && _store.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
