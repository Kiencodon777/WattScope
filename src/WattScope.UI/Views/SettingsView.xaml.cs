using System.Windows;
using System.Windows.Controls;
using WattScope.UI.ViewModels;

namespace WattScope.UI.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            _ = vm.SaveSettingsCommand.ExecuteAsync(SmartMeterSecretBox.Password);
        }
    }
}
