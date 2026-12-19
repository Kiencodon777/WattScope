using System.Windows;
using System.Windows.Input;
using WattScope.UI.ViewModels;

namespace WattScope.UI.Windows;

public partial class MiniMonitorWindow : Window
{
    public MiniMonitorWindow(MiniMonitorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Left = SystemParameters.WorkArea.Right - Width - 20;
        Top = SystemParameters.WorkArea.Bottom - Height - 20;
    }

    private void OnBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed &&
            DataContext is MiniMonitorViewModel vm &&
            !vm.IsPositionLocked)
        {
            DragMove();
        }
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
