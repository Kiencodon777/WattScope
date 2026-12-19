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
            ServiceCheck.Content = "Cài đặt Windows Service tự phục hồi (chạy với quyền Administrator để bật)";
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
            PrimaryButton.Content = "Cài đặt";
            SwitchModeButton.Content = "Gỡ cài đặt...";
            SubtitleText.Text = $"Cài đặt WattScope V2 – Minimal Liquid Glass Edition (v{InstallEngine.AppVersion})";
        }
        else
        {
            UninstallDirBox.Text = InstallDirBox.Text;
            InstallPanel.Visibility = Visibility.Collapsed;
            UninstallPanel.Visibility = Visibility.Visible;
            PrimaryButton.Content = "Gỡ cài đặt";
            SwitchModeButton.Content = "Quay lại Cài đặt";
            SubtitleText.Text = $"Gỡ cài đặt WattScope V2 (v{InstallEngine.AppVersion})";
        }
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục cài đặt WattScope V2",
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
            PrimaryButton.Content = ok ? "Hoàn tất" : "Thử lại";
            PrimaryButton.IsEnabled = true;
            CloseButton.IsEnabled = !ok;
            if (!ok)
            {
                MessageBox.Show(this, summary, "Cài đặt WattScope V2", MessageBoxButton.OK, MessageBoxImage.Error);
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
            PrimaryButton.Content = ok ? "Hoàn tất" : "Thử lại";
            PrimaryButton.IsEnabled = true;
            CloseButton.IsEnabled = !ok;
            if (!ok)
            {
                MessageBox.Show(this, summary, "Gỡ cài đặt WattScope V2", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
