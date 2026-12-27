using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace WattScope.Core.Runtime;

public readonly record struct MemoryTrimResult(
    bool Succeeded,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterBytes,
    long PrivateMemoryBytes);

/// <summary>
/// Cross-module Windows working-set trimmer and optional compacting GC helper.
/// Keeps long-running WattScope processes (BackgroundService and WPF UI) at minimal
/// physical RAM footprint without requiring external Scheduled Tasks or scripts.
/// </summary>
public static class MemoryTrimmer
{
    public static MemoryTrimResult TrimWorkingSet(bool compactGc = false)
    {
        long beforeWs = 0;
        long afterWs = 0;
        long privateBytes = 0;

        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            beforeWs = proc.WorkingSet64;

            if (compactGc)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            bool trimmed = false;
            if (OperatingSystem.IsWindows())
            {
                IntPtr handle = GetCurrentProcess();
                trimmed = EmptyWorkingSet(handle);
                if (!trimmed)
                {
                    trimmed = SetProcessWorkingSetSizeEx(handle, (IntPtr)(-1), (IntPtr)(-1), 0);
                }
            }

            proc.Refresh();
            afterWs = proc.WorkingSet64;
            privateBytes = proc.PrivateMemorySize64;
            return new MemoryTrimResult(trimmed, beforeWs, afterWs, privateBytes);
        }
        catch
        {
            return new MemoryTrimResult(false, beforeWs, afterWs, privateBytes);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);
}
