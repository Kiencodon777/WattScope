using System.IO;
using System.Security.Principal;

namespace WattScope.Installer;

public enum InstallerAction
{
    Install,
    Uninstall
}

public sealed record InstallOptions
{
    public InstallerAction Action { get; init; } = InstallerAction.Install;
    public bool Unattended { get; init; }
    public string InstallDirectory { get; init; } = GetDefaultInstallDirectory();
    public bool CreateDesktopShortcut { get; init; } = true;
    public bool CreateStartMenuShortcut { get; init; } = true;
    public bool RegisterAutostart { get; init; }
    public bool InstallWindowsService { get; init; }
    public bool PortableMode { get; init; }
    public bool KeepUserData { get; init; } = true;
    public bool LaunchAfterInstall { get; init; }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string GetDefaultInstallDirectory()
    {
        if (IsElevated())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WattScope");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WattScope", "App");
    }

    public static InstallOptions ParseArgs(string[] args)
    {
        var action = InstallerAction.Install;
        var exeName = Path.GetFileName(Environment.ProcessPath ?? string.Empty);
        if (exeName.Contains("Uninstall", StringComparison.OrdinalIgnoreCase))
        {
            action = InstallerAction.Uninstall;
        }

        bool unattended = false;
        string? dir = null;
        bool desktop = false;
        bool startMenu = true;
        bool autostart = false;
        bool service = false;
        bool portable = false;
        bool keepData = true;
        bool explicitKeepOrPurge = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--install", StringComparison.OrdinalIgnoreCase))
            {
                action = InstallerAction.Install;
                unattended = true;
            }
            else if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase))
            {
                action = InstallerAction.Uninstall;
                unattended = true;
            }
            else if (string.Equals(arg, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                dir = args[++i].Trim('"');
            }
            else if (arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
            {
                dir = arg["--dir=".Length..].Trim('"');
            }
            else if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
            {
                autostart = true;
            }
            else if (string.Equals(arg, "--service", StringComparison.OrdinalIgnoreCase))
            {
                service = true;
            }
            else if (string.Equals(arg, "--portable", StringComparison.OrdinalIgnoreCase))
            {
                portable = true;
            }
            else if (string.Equals(arg, "--desktop-shortcut", StringComparison.OrdinalIgnoreCase))
            {
                desktop = true;
            }
            else if (string.Equals(arg, "--no-startmenu", StringComparison.OrdinalIgnoreCase))
            {
                startMenu = false;
            }
            else if (string.Equals(arg, "--keep-data", StringComparison.OrdinalIgnoreCase))
            {
                keepData = true;
                explicitKeepOrPurge = true;
            }
            else if (string.Equals(arg, "--purge-data", StringComparison.OrdinalIgnoreCase))
            {
                keepData = false;
                explicitKeepOrPurge = true;
            }
            else if (string.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "--quiet", StringComparison.OrdinalIgnoreCase))
            {
                unattended = true;
            }
        }

        // If launched as WattScopeUninstall.exe without CLI flags, infer dir from current executable directory
        if (string.IsNullOrWhiteSpace(dir))
        {
            var procDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (action == InstallerAction.Uninstall && !string.IsNullOrWhiteSpace(procDir) &&
                File.Exists(Path.Combine(procDir, "WattScope.exe")))
            {
                dir = procDir;
            }
            else
            {
                dir = GetDefaultInstallDirectory();
            }
        }

        // In unattended mode without --desktop-shortcut/--no-startmenu, default shortcuts sensibly
        if (!unattended && !explicitKeepOrPurge)
        {
            desktop = true;
        }

        return new InstallOptions
        {
            Action = action,
            Unattended = unattended,
            InstallDirectory = Path.GetFullPath(dir),
            CreateDesktopShortcut = desktop,
            CreateStartMenuShortcut = startMenu,
            RegisterAutostart = autostart,
            InstallWindowsService = service,
            PortableMode = portable,
            KeepUserData = keepData
        };
    }
}
