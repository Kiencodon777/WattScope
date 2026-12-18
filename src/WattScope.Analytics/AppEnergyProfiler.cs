using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed record ProcessActivityMetric(
    int Pid,
    string ProcessName,
    bool IsSystemProcess,
    double CpuPercent,
    double GpuPercent,
    double DiskBytesPerSec,
    double MemoryMb);

public interface IProcessMetricsSource
{
    IReadOnlyList<ProcessActivityMetric> SampleProcesses(TimeSpan delta);
}

public sealed class WindowsProcessMetricsSource : IProcessMetricsSource
{
    private static readonly HashSet<string> KernelOrSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "Secure System",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "fontdrvhost",
        "dwm",
        "WmiPrvSE",
        "audiodg"
    };

    private readonly Dictionary<int, (string Name, TimeSpan CpuTime, ulong IoBytes, DateTimeOffset SampledUtc)> _prev = new();
    private readonly List<int> _stalePidBuffer = new();
    private readonly HashSet<int> _currentPidsBuffer = new();
    private readonly Func<IReadOnlyDictionary<int, double>>? _gpuPercentProvider;
    private readonly object _lock = new();

    public WindowsProcessMetricsSource(Func<IReadOnlyDictionary<int, double>>? gpuPercentProvider = null)
    {
        _gpuPercentProvider = gpuPercentProvider;
    }

    public IReadOnlyList<ProcessActivityMetric> SampleProcesses(TimeSpan delta)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var gpuByPid = _gpuPercentProvider?.Invoke();
        var processes = Process.GetProcesses();
        var result = new List<ProcessActivityMetric>(processes.Length);

        lock (_lock)
        {
            _currentPidsBuffer.Clear();
            foreach (var proc in processes)
            {
                try
                {
                    var pid = proc.Id;
                    _currentPidsBuffer.Add(pid);

                    // Privacy invariant: strictly read ProcessName, Id, WorkingSet64, TotalProcessorTime, and IO_COUNTERS.
                    // NEVER access MainWindowTitle, window titles, keystrokes, browser history, or file contents.
                    var name = proc.ProcessName;
                    var memMb = Math.Max(0.0, proc.WorkingSet64 / (1024.0 * 1024.0));
                    var isSystem = pid is 0 or 4 || KernelOrSystemProcessNames.Contains(name);

                    TimeSpan? cpuTime = null;
                    try
                    {
                        cpuTime = proc.TotalProcessorTime;
                    }
                    catch (Win32Exception)
                    {
                        isSystem = true;
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        isSystem = true;
                    }

                    ulong ioBytes = 0;
                    try
                    {
                        if (GetProcessIoCounters(proc.Handle, out var io))
                        {
                            ioBytes = io.ReadTransferCount + io.WriteTransferCount;
                        }
                    }
                    catch
                    {
                        // Protected processes may deny PROCESS_QUERY_INFORMATION; fall back to 0 I/O bytes cleanly.
                    }

                    double cpuPct = 0.0;
                    double diskBps = 0.0;

                    if (cpuTime is TimeSpan currCpu && _prev.TryGetValue(pid, out var prev) && string.Equals(prev.Name, name, StringComparison.Ordinal))
                    {
                        var elapsedSec = Math.Max(0.05, (nowUtc - prev.SampledUtc).TotalSeconds);
                        var dCpuMs = Math.Max(0.0, (currCpu - prev.CpuTime).TotalMilliseconds);
                        cpuPct = Math.Clamp(dCpuMs / (elapsedSec * 1000.0 * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0.0, 100.0);

                        if (ioBytes >= prev.IoBytes)
                        {
                            diskBps = (ioBytes - prev.IoBytes) / elapsedSec;
                        }
                    }

                    if (cpuTime is TimeSpan t)
                    {
                        _prev[pid] = (name, t, ioBytes, nowUtc);
                    }

                    double gpuPct = 0.0;
                    if (gpuByPid is not null && gpuByPid.TryGetValue(pid, out var g))
                    {
                        gpuPct = Math.Clamp(g, 0.0, 100.0);
                    }

                    result.Add(new ProcessActivityMetric(pid, name, isSystem, cpuPct, gpuPct, diskBps, memMb));
                }
                catch
                {
                    // Process exited during enumeration
                }
                finally
                {
                    proc.Dispose();
                }
            }

            // Prune exited PIDs so state remains bounded without extra LINQ allocations
            _stalePidBuffer.Clear();
            foreach (var key in _prev.Keys)
            {
                if (!_currentPidsBuffer.Contains(key))
                {
                    _stalePidBuffer.Add(key);
                }
            }
            for (int i = 0; i < _stalePidBuffer.Count; i++)
            {
                _prev.Remove(_stalePidBuffer[i]);
            }
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);
}

public sealed class AppEnergyProfiler : IAppEnergyProfiler
{
    public const double CpuWeight = 0.55;
    public const double GpuWeight = 0.30;
    public const double DiskWeight = 0.10;
    public const double MemWeight = 0.05;

    private readonly IProcessMetricsSource _metricsSource;

    public AppEnergyProfiler(IProcessMetricsSource? metricsSource = null)
    {
        _metricsSource = metricsSource ?? new WindowsProcessMetricsSource();
    }

    public Task<AppAttributionResult> SampleProcessesAsync(
        PowerBreakdown breakdown,
        TimeSpan delta,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var totalPcAcWatts = Math.Max(0.0, breakdown.PPcAcWatts);
        var metrics = _metricsSource.SampleProcesses(delta);
        var hours = Math.Max(0.0, delta.TotalHours);

        if (metrics.Count == 0 || totalPcAcWatts <= 0.0)
        {
            return Task.FromResult(new AppAttributionResult(
                breakdown.TimestampUtc,
                totalPcAcWatts,
                Array.Empty<AppEnergySample>(),
                0.0,
                totalPcAcWatts));
        }

        var (pCpu, pGpu, pDisk, pRam) = ExtractSubsystemPowers(breakdown);

        var totalCpu = metrics.Sum(m => Math.Max(0.0, m.CpuPercent));
        var totalGpu = metrics.Sum(m => Math.Max(0.0, m.GpuPercent));
        var totalDisk = metrics.Sum(m => Math.Max(0.0, m.DiskBytesPerSec));
        var totalMem = metrics.Sum(m => Math.Max(0.0, m.MemoryMb));

        var rawAppScores = new List<(ProcessActivityMetric Metric, double Watts)>(metrics.Count);
        double systemBackgroundWatts = 0.0;
        double sumAppWatts = 0.0;

        foreach (var m in metrics)
        {
            double w = 0.0;
            if (totalCpu > 0 && pCpu > 0)
            {
                w += CpuWeight * (Math.Max(0.0, m.CpuPercent) / totalCpu) * pCpu;
            }
            if (totalGpu > 0 && pGpu > 0)
            {
                w += GpuWeight * (Math.Max(0.0, m.GpuPercent) / totalGpu) * pGpu;
            }
            if (totalDisk > 0 && pDisk > 0)
            {
                w += DiskWeight * (Math.Max(0.0, m.DiskBytesPerSec) / totalDisk) * pDisk;
            }
            if (totalMem > 0 && pRam > 0)
            {
                w += MemWeight * (Math.Max(0.0, m.MemoryMb) / totalMem) * pRam;
            }

            if (m.IsSystemProcess)
            {
                systemBackgroundWatts += w;
            }
            else
            {
                rawAppScores.Add((m, w));
                sumAppWatts += w;
            }
        }

        // Enforce strict conservation: sum(Apps) + SystemBackground + Unallocated == P_PC_AC
        var totalAttributed = sumAppWatts + systemBackgroundWatts;
        if (totalAttributed > totalPcAcWatts && totalAttributed > 0)
        {
            var scale = totalPcAcWatts / totalAttributed;
            systemBackgroundWatts *= scale;
            for (var i = 0; i < rawAppScores.Count; i++)
            {
                rawAppScores[i] = (rawAppScores[i].Metric, rawAppScores[i].Watts * scale);
            }
            sumAppWatts *= scale;
        }

        var unallocatedWatts = Math.Max(0.0, totalPcAcWatts - sumAppWatts - systemBackgroundWatts);

        var apps = rawAppScores
            .Select(item => new AppEnergySample(
                breakdown.TimestampUtc,
                item.Metric.ProcessName,
                item.Metric.Pid,
                item.Metric.CpuPercent,
                item.Metric.GpuPercent,
                item.Metric.DiskBytesPerSec,
                item.Metric.MemoryMb,
                item.Watts,
                item.Watts * hours))
            .OrderByDescending(a => a.AttributedWatts)
            .ThenByDescending(a => a.CpuPercent)
            .ToList();

        return Task.FromResult(new AppAttributionResult(
            breakdown.TimestampUtc,
            totalPcAcWatts,
            apps,
            systemBackgroundWatts,
            unallocatedWatts));
    }

    private static (double CpuWatts, double GpuWatts, double DiskWatts, double RamWatts) ExtractSubsystemPowers(PowerBreakdown breakdown)
    {
        var excluded = new HashSet<string>(breakdown.ExcludedSensorIds, StringComparer.OrdinalIgnoreCase);
        double cpuPkg = 0, cpuSub = 0, gpuBoard = 0, gpuSub = 0, disk = 0, ram = 0;
        var hasCpuPkg = false;
        var hasGpuBoard = false;

        foreach (var s in breakdown.ComponentSamples)
        {
            if (excluded.Contains(s.SensorId) || s.PowerWatts is not double w || !double.IsFinite(w) || w < 0)
            {
                continue;
            }

            switch (s.Category)
            {
                case ComponentCategory.CpuPackage:
                    cpuPkg += w;
                    hasCpuPkg = true;
                    break;
                case ComponentCategory.CpuCore:
                case ComponentCategory.CpuUncore:
                case ComponentCategory.CpuIGpu:
                    cpuSub += w;
                    break;
                case ComponentCategory.GpuBoard:
                    gpuBoard += w;
                    hasGpuBoard = true;
                    break;
                case ComponentCategory.GpuCore:
                case ComponentCategory.GpuVram:
                    gpuSub += w;
                    break;
                case ComponentCategory.StorageNvme:
                case ComponentCategory.StorageSataSsd:
                case ComponentCategory.StorageHdd:
                case ComponentCategory.StorageExternal:
                    disk += w;
                    break;
                case ComponentCategory.CpuDram:
                case ComponentCategory.Ram:
                    ram += w;
                    break;
            }
        }

        var finalCpu = hasCpuPkg ? cpuPkg : cpuSub;
        var finalGpu = hasGpuBoard ? gpuBoard : gpuSub;
        return (finalCpu, finalGpu, disk, ram);
    }
}
