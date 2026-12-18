using System.Windows;
using Microsoft.Win32;

namespace WattScope.Installer;

public partial class InstallerWindow : Window
{
    private readonly InstallEngine _engine = new();
    private InstallerAction _mode;
    private bool _completed;

    public InstallerWindow(InstallOptions initialOptions)
    {
        InitializeComponent();

        InstallDirBox.Text = initialOptions.InstallDirectory;
        UninstallDirBox.Text = initialOptions.InstallDirectory;
        DesktopShortcutCheck.IsChecked = initialOptions.CreateDesktopShortcut;
        StartMenuShortcutCheck.IsChecked = initialOptions.CreateStartMenuShortcut;
        AutostartCheck.IsChecked = initialOptions.RegisterAutostart;
        ServiceCheck.IsChecked = initialOptions.InstallWindowsService;
        ServiceCheck.IsEnabled = InstallOptions.IsElevated();
        if (!ServiceCheck.IsEnabled)
        {
            ServiceCheck.Content = "Install & start Windows Service (run setup as Administrator to enable)";
        }
        PortableCheck.IsChecked = initialOptions.PortableMode;
        KeepDataRadio.IsChecked = initialOptions.KeepUserData;
        PurgeDataRadio.IsChecked = !initialOptions.KeepUserData;

        SetMode(initialOptions.Action);
    }

    private void SetMode(InstallerAction mode)
    {
        _mode = mode;
        if (mode == InstallerAction.Install)
        {
            InstallPanel.Visibility = Visibility.Visible;
            UninstallPanel.Visibility = Visibility.Collapsed;
            PrimaryButton.Content = "Install";
            SwitchModeButton.Content = "Uninstall Existing...";
            SubtitleText.Text = "Install WattScope – PC Energy Monitor (v1.0.0)";
        }
        else
        {
            UninstallDirBox.Text = InstallDirBox.Text;
            InstallPanel.Visibility = Visibility.Collapsed;
            UninstallPanel.Visibility = Visibility.Visible;
            PrimaryButton.Content = "Uninstall";
            SwitchModeButton.Content = "Back to Install";
            SubtitleText.Text = "Uninstall WattScope – PC Energy Monitor";
        }
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select WattScope Installation Folder",
            InitialDirectory = InstallDirBox.Text
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            InstallDirBox.Text = dlg.FolderName;
            UninstallDirBox.Text = dlg.FolderName;
        }
    }

    private void OnSwitchModeClick(object sender, RoutedEventArgs e)
    {
        SetMode(_mode == InstallerAction.Install ? InstallerAction.Uninstall : InstallerAction.Install);
    }

    private async void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            Close();
            return;
        }

        PrimaryButton.IsEnabled = false;
        SwitchModeButton.IsEnabled = false;
        CloseButton.IsEnabled = false;

        var progress = new Progress<(int Percent, string Message)>(p =>
        {
            Progress.Value = p.Percent;
            StatusText.Text = p.Message;
        });

        if (_mode == InstallerAction.Install)
        {
            var opts = new InstallOptions
            {
                Action = InstallerAction.Install,
                InstallDirectory = InstallDirBox.Text.Trim(),
                CreateDesktopShortcut = DesktopShortcutCheck.IsChecked == true,
                CreateStartMenuShortcut = StartMenuShortcutCheck.IsChecked == true,
                RegisterAutostart = AutostartCheck.IsChecked == true,
                InstallWindowsService = ServiceCheck.IsChecked == true,
                PortableMode = PortableCheck.IsChecked == true,
                LaunchAfterInstall = LaunchAfterCheck.IsChecked == true
            };

            var (ok, summary) = await _engine.InstallAsync(opts, progress);
            StatusText.Text = summary;
            _completed = ok;
            PrimaryButton.Content = ok ? "Finish" : "Retry";
            PrimaryButton.IsEnabled = true;
            CloseButton.IsEnabled = !ok;
            if (!ok)
            {
                MessageBox.Show(this, summary, "WattScope Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else
        {
            var opts = new InstallOptions
            {
                Action = InstallerAction.Uninstall,
                InstallDirectory = UninstallDirBox.Text.Trim(),
                KeepUserData = KeepDataRadio.IsChecked == true
            };

            var (ok, summary) = await _engine.UninstallAsync(opts, progress);
            StatusText.Text = summary;
            _completed = ok;
            PrimaryButton.Content = ok ? "Finish" : "Retry";
            PrimaryButton.IsEnabled = true;
            CloseButton.IsEnabled = !ok;
            if (!ok)
            {
                MessageBox.Show(this, summary, "WattScope Uninstall", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
