using System.Windows;
using System.Windows.Controls;
using WattScope.UI.ViewModels;

namespace WattScope.UI.Views;

public partial class SmartMetersView : UserControl
{
    public SmartMetersView()
    {
        InitializeComponent();
    }

    private void OnSaveSmartMeterClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is SmartMetersViewModel vm)
        {
            string secret = SecretInputBox.Password;
            SecretInputBox.Clear();
            _ = vm.SaveSmartMeterConfigCommand.ExecuteAsync(secret);
        }
    }
}
