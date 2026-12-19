using System.Windows;
using WattScope.UI.Services;
using WattScope.UI.ViewModels;

namespace WattScope.UI.Windows;

public partial class FirstRunWindow : Window
{
    public FirstRunWindow(FirstRunViewModel viewModel, ThemeService themeService)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.WizardCompleted += (_, _) =>
        {
            DialogResult = true;
            Close();
        };
        Loaded += (_, _) => themeService.ApplyBackdrop(this);
    }
}
