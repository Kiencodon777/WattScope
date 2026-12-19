using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;
using Serilog;

namespace WattScope.UI.Services;

public sealed record AutoStartApplyResult(bool Success, bool RequiresElevationForService, string? Notice);

public static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WattScope";

    public static bool IsUserRunAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static AutoStartApplyResult SetAutoStart(bool enabled, bool isWindowsServiceActive, bool isVietnamese = true)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null)
            {
                return new AutoStartApplyResult(false, false, "Cannot open HKCU Run key.");
            }

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    exePath = Path.Combine(AppContext.BaseDirectory, "WattScope.exe");
                }
                key.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            if (isWindowsServiceActive && !IsProcessElevated())
            {
                var notice = isVietnamese
                    ? "Đã cập nhật khởi động cùng Windows (khay hệ thống). Thay đổi chế độ tự khởi động Windows Service cần quyền Quản trị viên."
                    : "Updated user auto-start (--minimized). Changing Windows Service SCM startup requires Administrator rights.";
                return new AutoStartApplyResult(true, true, notice);
            }

            return new AutoStartApplyResult(true, false, null);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to update HKCU auto-start registry key.");
            return new AutoStartApplyResult(false, false, ex.Message);
        }
    }

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
