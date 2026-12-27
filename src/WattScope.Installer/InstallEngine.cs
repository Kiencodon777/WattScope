using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using WattScope.Core.Constants;

namespace WattScope.Installer;

public sealed class InstallEngine
{
    public const string EmbeddedPayloadResourceName = "WattScope.Installer.payload.zip";
    private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WattScope";
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "WattScope";
    private const string InstalledManifestName = "wattscope.install.manifest";
    public const string AppVersion = "2.2.0";

    public async Task<(bool Success, string Summary)> InstallAsync(
        InstallOptions options,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            string targetDir = Path.GetFullPath(options.InstallDirectory);
            progress?.Report((5, $"Preparing installation target: {targetDir}"));

            StopRunningInstances(targetDir);
            Directory.CreateDirectory(targetDir);

            progress?.Report((20, "Extracting WattScope application payload..."));
            int fileCount = await ExtractPayloadAsync(targetDir, ct).ConfigureAwait(false);

            string uiExe = Path.Combine(targetDir, "WattScope.exe");
            if (!File.Exists(uiExe))
            {
                return (false, $"Installation payload is incomplete: missing '{uiExe}'.");
            }

            if (options.PortableMode)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(targetDir, WattScopePaths.PortableFlagFileName),
                    "portable=true\r\n",
                    ct).ConfigureAwait(false);
            }
            else
            {
                string portableFlag = Path.Combine(targetDir, WattScopePaths.PortableFlagFileName);
                if (File.Exists(portableFlag))
                {
                    File.Delete(portableFlag);
                }
            }

            progress?.Report((55, "Configuring data directory permissions..."));
            ConfigureDataDirectories(targetDir, options.PortableMode);

            progress?.Report((70, "Creating uninstaller executable..."));
            string uninstallExe = Path.Combine(targetDir, "WattScopeUninstall.exe");
            CopySelfAsUninstaller(uninstallExe);

            // Save install manifest so uninstaller knows which shortcuts/service/mode were installed
            var manifestLines = new[]
            {
                $"InstallDir={targetDir}",
                $"Portable={options.PortableMode}",
                $"DesktopShortcut={options.CreateDesktopShortcut}",
                $"StartMenuShortcut={options.CreateStartMenuShortcut}",
                $"Autostart={options.RegisterAutostart}",
                $"WindowsService={options.InstallWindowsService}"
            };
            await File.WriteAllLinesAsync(Path.Combine(targetDir, InstalledManifestName), manifestLines, ct).ConfigureAwait(false);

            progress?.Report((82, "Registering shortcuts and Windows Uninstall metadata..."));
            if (options.CreateDesktopShortcut)
            {
                string desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "WattScope – PC Energy Monitor.lnk");
                TryCreateShortcut(desktopLnk, uiExe, targetDir, string.Empty, "WattScope – PC Energy Monitor");
            }

            if (options.CreateStartMenuShortcut)
            {
                string startDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "WattScope");
                Directory.CreateDirectory(startDir);
                TryCreateShortcut(
                    Path.Combine(startDir, "WattScope – PC Energy Monitor.lnk"),
                    uiExe,
                    targetDir,
                    string.Empty,
                    "WattScope – PC Energy Monitor");
                TryCreateShortcut(
                    Path.Combine(startDir, "Uninstall WattScope.lnk"),
                    uninstallExe,
                    targetDir,
                    $"--uninstall --dir \"{targetDir}\"",
                    "Uninstall WattScope");
            }

            if (options.RegisterAutostart)
            {
                RegisterAutostart(uiExe);
            }

            if (options.InstallWindowsService && InstallOptions.IsElevated())
            {
                string svcExe = Path.Combine(targetDir, "WattScope.BackgroundService.exe");
                if (File.Exists(svcExe))
                {
                    TryInstallAndStartWindowsService(svcExe);
                }
            }

            RegisterUninstallEntry(targetDir, uiExe, uninstallExe);

            progress?.Report((100, $"Installed {fileCount} files to '{targetDir}'."));

            if (options.LaunchAfterInstall && File.Exists(uiExe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uiExe,
                    WorkingDirectory = targetDir,
                    UseShellExecute = true
                });
            }

            return (true, $"WattScope installed cleanly ({fileCount} files) to {targetDir}.");
        }
        catch (Exception ex)
        {
            return (false, $"Installation failed: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Summary)> UninstallAsync(
        InstallOptions options,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            string targetDir = Path.GetFullPath(options.InstallDirectory);
            progress?.Report((10, $"Stopping running WattScope processes in {targetDir}..."));
            StopRunningInstances(targetDir);

            if (InstallOptions.IsElevated())
            {
                TryStopAndDeleteWindowsService();
            }

            progress?.Report((35, "Removing shortcuts and startup registrations..."));
            RemoveAutostart();
            RemoveUninstallEntry();
            RemoveShortcuts();

            bool wasPortable = File.Exists(Path.Combine(targetDir, WattScopePaths.PortableFlagFileName));
            if (File.Exists(Path.Combine(targetDir, InstalledManifestName)))
            {
                try
                {
                    foreach (string line in await File.ReadAllLinesAsync(Path.Combine(targetDir, InstalledManifestName), ct).ConfigureAwait(false))
                    {
                        if (line.StartsWith("Portable=", StringComparison.OrdinalIgnoreCase))
                        {
                            bool.TryParse(line["Portable=".Length..], out wasPortable);
                        }
                    }
                }
                catch
                {
                }
            }

            progress?.Report((60, "Removing application binaries..."));
            string currentProcessPath = Path.GetFullPath(Environment.ProcessPath ?? string.Empty);
            bool runningInsideTarget = !string.IsNullOrEmpty(currentProcessPath) &&
                                       currentProcessPath.StartsWith(targetDir, StringComparison.OrdinalIgnoreCase);

            if (Directory.Exists(targetDir))
            {
                foreach (string file in Directory.EnumerateFiles(targetDir, "*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.Equals(Path.GetFullPath(file), currentProcessPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    TryDeleteFile(file);
                }

                foreach (string subDir in Directory.EnumerateDirectories(targetDir))
                {
                    string dirName = Path.GetFileName(subDir);
                    if (options.KeepUserData && string.Equals(dirName, "data", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    TryDeleteDirectory(subDir);
                }
            }

            if (!options.KeepUserData)
            {
                progress?.Report((85, "Purging user energy history database, logs, and settings..."));
                PurgeUserDataDirectories(targetDir);
            }
            else
            {
                progress?.Report((85, "Preserving user energy history database and settings (--keep-data)..."));
            }

            if (runningInsideTarget)
            {
                ScheduleSelfDelete(currentProcessPath, options.KeepUserData ? null : targetDir);
            }
            else if (Directory.Exists(targetDir))
            {
                bool hasSubEntries = Directory.EnumerateFileSystemEntries(targetDir).Any();
                if (!hasSubEntries)
                {
                    TryDeleteDirectory(targetDir);
                }
            }

            string dataNote = options.KeepUserData
                ? "User history DB & settings were preserved."
                : "All user history DB, logs & settings were deleted.";
            progress?.Report((100, $"Uninstall completed. {dataNote}"));
            return (true, $"WattScope uninstalled from {targetDir}. {dataNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Uninstall failed: {ex.Message}");
        }
    }

    private static async Task<int> ExtractPayloadAsync(string targetDir, CancellationToken ct)
    {
        var asm = Assembly.GetExecutingAssembly();
        using Stream? embedded = asm.GetManifestResourceStream(EmbeddedPayloadResourceName);
        if (embedded is not null)
        {
            using var archive = new ZipArchive(embedded, ZipArchiveMode.Read, leaveOpen: false);
            int count = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                string destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                if (!destPath.StartsWith(targetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(destPath, targetDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Blocked unsafe archive entry path: {entry.FullName}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
                count++;
            }
            return count;
        }

        // Fallback 1: adjacent payload.zip next to setup exe
        string baseDir = AppContext.BaseDirectory;
        string adjacentZip = Path.Combine(baseDir, "payload.zip");
        if (File.Exists(adjacentZip))
        {
            using var archive = ZipFile.OpenRead(adjacentZip);
            archive.ExtractToDirectory(targetDir, overwriteFiles: true);
            return archive.Entries.Count(e => !string.IsNullOrEmpty(e.Name));
        }

        // Fallback 2: adjacent app\ directory
        string adjacentApp = Path.Combine(baseDir, "app");
        if (Directory.Exists(adjacentApp))
        {
            int copied = 0;
            foreach (string srcFile in Directory.EnumerateFiles(adjacentApp, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(adjacentApp, srcFile);
                string dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                await using var srcStream = File.OpenRead(srcFile);
                await using var dstStream = File.Create(dst);
                await srcStream.CopyToAsync(dstStream, ct).ConfigureAwait(false);
                copied++;
            }
            return copied;
        }

        throw new FileNotFoundException("Installer payload not found (neither embedded resource nor adjacent payload.zip/app folder exists).");
    }

    private static void ConfigureDataDirectories(string targetDir, bool portable)
    {
        if (portable)
        {
            Directory.CreateDirectory(Path.Combine(targetDir, "data"));
            return;
        }

        if (InstallOptions.IsElevated())
        {
            string programDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                WattScopePaths.AppFolderName);
            Directory.CreateDirectory(programDataDir);

            try
            {
                var info = new DirectoryInfo(programDataDir);
                var security = info.GetAccessControl();
                var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                security.AddAccessRule(new FileSystemAccessRule(
                    usersSid,
                    FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            catch
            {
                // Ignore ACL update errors if restricted
            }
        }
        else
        {
            string localAppDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                WattScopePaths.AppFolderName);
            Directory.CreateDirectory(localAppDataDir);
        }
    }

    private static void PurgeUserDataDirectories(string targetDir)
    {
        string portableData = Path.Combine(targetDir, "data");
        if (Directory.Exists(portableData))
        {
            TryDeleteDirectory(portableData);
        }

        string localData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            WattScopePaths.AppFolderName);
        if (Directory.Exists(localData) && !string.Equals(localData, targetDir, StringComparison.OrdinalIgnoreCase))
        {
            // Only remove WattScope data files inside LocalAppData\WattScope (preserve App dir removal separately)
            foreach (string name in new[] { "wattscope.db", "wattscope.db-wal", "wattscope.db-shm", "tariff-cache.json", "calibration.json", "runtime_state.json", "clean_shutdown.marker", "user_secrets.dat" })
            {
                TryDeleteFile(Path.Combine(localData, name));
            }
            TryDeleteDirectory(Path.Combine(localData, "logs"));
            TryDeleteDirectory(Path.Combine(localData, "backups"));
            if (!Directory.EnumerateFileSystemEntries(localData).Any())
            {
                TryDeleteDirectory(localData);
            }
        }

        if (InstallOptions.IsElevated())
        {
            string progData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                WattScopePaths.AppFolderName);
            if (Directory.Exists(progData))
            {
                TryDeleteDirectory(progData);
            }
        }
    }

    private static void CopySelfAsUninstaller(string uninstallExePath)
    {
        string? self = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(self) || !File.Exists(self))
        {
            return;
        }

        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(uninstallExePath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(self, uninstallExePath, overwrite: true);
        }
    }

    private static void StopRunningInstances(string targetDir)
    {
        TryStopWindowsServiceAndWait();

        foreach (string procName in new[] { "WattScope", "WattScope.BackgroundService" })
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        string? mainPath = proc.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(mainPath) ||
                            mainPath.StartsWith(targetDir, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void TryCreateShortcut(string shortcutPath, string targetExe, string workingDir, string arguments, string description)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return;
            }

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return;
            }

            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = workingDir;
            shortcut.Arguments = arguments;
            shortcut.Description = description;
            shortcut.IconLocation = targetExe + ",0";
            shortcut.Save();
        }
        catch
        {
        }
    }

    private static void RemoveShortcuts()
    {
        string desktopLnk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "WattScope – PC Energy Monitor.lnk");
        TryDeleteFile(desktopLnk);

        string startDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "WattScope");
        TryDeleteDirectory(startDir);
    }

    private static void RegisterAutostart(string uiExe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistrySubKey);
            key?.SetValue(RunValueName, $"\"{uiExe}\" --minimized");
        }
        catch
        {
        }
    }

    private static void RemoveAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }

    private static void RegisterUninstallEntry(string targetDir, string uiExe, string uninstallExe)
    {
        try
        {
            RegistryKey root = InstallOptions.IsElevated() ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.CreateSubKey(UninstallRegistrySubKey);
            if (key is null)
            {
                return;
            }

            key.SetValue("DisplayName", "WattScope V2 – Giám sát điện năng PC");
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", "WattScope");
            key.SetValue("DisplayIcon", uiExe);
            key.SetValue("InstallLocation", targetDir);
            key.SetValue("UninstallString", $"\"{uninstallExe}\" --uninstall --dir \"{targetDir}\"");
            key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" --uninstall --dir \"{targetDir}\" --keep-data --silent");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch
        {
        }
    }

    private static void RemoveUninstallEntry()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
        }
        catch
        {
        }

        if (InstallOptions.IsElevated())
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
            }
            catch
            {
            }
        }
    }

    private static void TryInstallAndStartWindowsService(string svcExe)
    {
        try
        {
            string binPathArg = $"\"\\\"{svcExe}\\\" --service\"";
            var (queryExit, _) = RunScWithOutput($"query {PipeConstants.WindowsServiceName}");
            if (queryExit == 0)
            {
                RunSc($"config {PipeConstants.WindowsServiceName} binPath= {binPathArg} start= auto DisplayName= \"{PipeConstants.WindowsServiceDisplayName}\"");
            }
            else
            {
                RunSc($"create {PipeConstants.WindowsServiceName} binPath= {binPathArg} start= auto DisplayName= \"{PipeConstants.WindowsServiceDisplayName}\"");
            }

            RunSc($"description {PipeConstants.WindowsServiceName} \"WattScope V2 – Dịch vụ nền giám sát công suất và điện năng PC liên tục.\"");
            RunSc($"failure {PipeConstants.WindowsServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000");
            RunSc($"start {PipeConstants.WindowsServiceName}");
        }
        catch
        {
        }
    }

    private static void TryStopAndDeleteWindowsService()
    {
        try
        {
            TryStopWindowsServiceAndWait();
            RunSc($"delete {PipeConstants.WindowsServiceName}");
        }
        catch
        {
        }
    }

    private static void TryStopWindowsServiceAndWait()
    {
        try
        {
            var (queryExit, queryOutput) = RunScWithOutput($"query {PipeConstants.WindowsServiceName}");
            if (queryExit != 0)
            {
                return;
            }

            if (queryOutput.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            RunSc($"stop {PipeConstants.WindowsServiceName}");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000)
            {
                var (exit, output) = RunScWithOutput($"query {PipeConstants.WindowsServiceName}");
                if (exit != 0 || output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                Thread.Sleep(250);
            }
        }
        catch
        {
        }
    }

    private static void RunSc(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        p?.WaitForExit(5000);
    }

    private static (int ExitCode, string Output) RunScWithOutput(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "sc.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (p is null)
        {
            return (-1, string.Empty);
        }

        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(5000);
        return (p.ExitCode, stdout + Environment.NewLine + stderr);
    }

    private static void ScheduleSelfDelete(string exePath, string? removeDirIfEmpty)
    {
        try
        {
            string rmdirCmd = string.IsNullOrWhiteSpace(removeDirIfEmpty)
                ? string.Empty
                : $" & rmdir \"{removeDirIfEmpty}\" 2>nul";
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{exePath}\" 2>nul{rmdirCmd}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
