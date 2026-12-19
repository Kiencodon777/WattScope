using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Enumerates connected monitors via Win32 EnumDisplayMonitors + dxva2.dll DDC/CI
/// (GetNumberOfPhysicalMonitorsFromHMONITOR, GetPhysicalMonitorsFromHMONITOR,
/// GetMonitorCapabilities, GetMonitorBrightness, DestroyPhysicalMonitors) with WmiMonitorID
/// and WmiMonitorBrightness fallback for laptop eDP panels and Session 0 services.
/// </summary>
public sealed class DdcCiMonitorProvider : IHardwareSensorProvider
{
    private const uint McCapsBrightness = 0x00000002;
    private const byte VcpPowerMode = 0xD6;
    private const double DefaultMinWatts = 12.0;
    private const double DefaultMaxWatts = 32.0;
    private const double DefaultStandbyWatts = 0.5;
    private const double DefaultFallbackBrightnessPct = 70.0;
    private const long PollCacheTtlMs = 5_000;

    private readonly object _sync = new();
    private List<WmiMonitorInfo> _wmiMonitors = [];
    private bool _initialized;
    private bool _wmiBrightnessSupported = true;
    private List<TelemetrySample>? _cachedSamples;
    private long _cachedSamplesTickMs;

    public string Name => "DdcCiMonitorProvider";
    public int Priority => 75;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _wmiMonitors = QueryWmiMonitors();
            _wmiBrightnessSupported = QueryWmiBrightnessMap().Count > 0;
            _cachedSamples = null;
            _cachedSamplesTickMs = 0;
            _initialized = true;
        }
        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _wmiMonitors = QueryWmiMonitors();
            _wmiBrightnessSupported = QueryWmiBrightnessMap().Count > 0;
            _cachedSamples = null;
            _cachedSamplesTickMs = 0;
        }
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var samples = await PollAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<SensorCapabilityEntry>(samples.Count);

        foreach (var s in samples)
        {
            var availability = s.Status switch
            {
                SensorStatus.Ok => SensorAvailability.EstimatedOnly,
                SensorStatus.Sleeping => SensorAvailability.Sleeping,
                SensorStatus.Unsupported => SensorAvailability.Unsupported,
                _ => SensorAvailability.Error
            };

            entries.Add(new SensorCapabilityEntry(
                Name,
                s.DeviceId,
                s.SensorName,
                s.Category,
                s.MeasurementScope,
                availability,
                s.DiagnosticDetail ?? "Monitor DDC/CI & brightness power model"));
        }

        return entries;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        long nowMs = Environment.TickCount64;

        List<WmiMonitorInfo> wmiMonitors;
        bool checkWmiBrightness;
        lock (_sync)
        {
            if (!_initialized)
            {
                _wmiMonitors = QueryWmiMonitors();
                _wmiBrightnessSupported = QueryWmiBrightnessMap().Count > 0;
                _initialized = true;
            }

            if (_cachedSamples is not null && (nowMs - _cachedSamplesTickMs) < PollCacheTtlMs)
            {
                var reStamped = new List<TelemetrySample>(_cachedSamples.Count);
                foreach (var s in _cachedSamples)
                {
                    reStamped.Add(s with { TimestampUtc = now, MonotonicTicks = ticks });
                }
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(reStamped);
            }

            wmiMonitors = [.. _wmiMonitors];
            checkWmiBrightness = _wmiBrightnessSupported;
        }

        var samples = new List<TelemetrySample>();
        var wmiBrightness = checkWmiBrightness ? QueryWmiBrightnessMap() : new Dictionary<string, double>();
        var wmiActive = QueryWmiDisplayActiveMap();
        var hmonitors = EnumerateWin32Monitors();

        if (hmonitors.Count > 0)
        {
            for (int i = 0; i < hmonitors.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mon = hmonitors[i];
                var ddcList = QueryDdcCiPhysicalMonitors(mon.HMonitor);

                if (ddcList.Count > 0)
                {
                    foreach (var phys in ddcList)
                    {
                        string friendlyName = ResolveFriendlyName(phys.Description, wmiMonitors, i);
                        string monId = $"monitor:{SanitizeId(friendlyName)}:{i}";
                        bool isActive = ResolveDisplayActive(wmiActive, i) && phys.PowerOn;
                        double? brightness = phys.BrightnessPct;
                        if (!brightness.HasValue && wmiBrightness.Count > 0)
                        {
                            brightness = wmiBrightness.Values.FirstOrDefault();
                        }

                        samples.Add(BuildMonitorSample(
                            monId,
                            friendlyName,
                            brightness,
                            phys.DdcSupported,
                            isActive,
                            now,
                            ticks));
                    }
                }
                else
                {
                    string friendlyName = ResolveFriendlyName(mon.DeviceName, wmiMonitors, i);
                    string monId = $"monitor:{SanitizeId(friendlyName)}:{i}";
                    bool isActive = ResolveDisplayActive(wmiActive, i);
                    double? brightness = wmiBrightness.Count > 0 ? wmiBrightness.Values.FirstOrDefault() : null;

                    samples.Add(BuildMonitorSample(
                        monId,
                        friendlyName,
                        brightness,
                        ddcSupported: false,
                        isActive,
                        now,
                        ticks));
                }
            }
        }
        else if (wmiMonitors.Count > 0)
        {
            // Headless / Session 0 fallback: use WmiMonitorID + WmiMonitorBrightness
            for (int i = 0; i < wmiMonitors.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wm = wmiMonitors[i];
                string monId = $"monitor:{SanitizeId(wm.InstanceName)}:{i}";
                bool isActive = !wmiActive.TryGetValue(wm.InstanceName, out bool act) || act;
                double? brightness = wmiBrightness.TryGetValue(wm.InstanceName, out double b) ? b : null;

                samples.Add(BuildMonitorSample(
                    monId,
                    wm.DisplayName,
                    brightness,
                    ddcSupported: false,
                    isActive,
                    now,
                    ticks));
            }
        }

        lock (_sync)
        {
            _cachedSamples = samples;
            _cachedSamplesTickMs = Environment.TickCount64;
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(samples);
    }

    private TelemetrySample BuildMonitorSample(
        string monitorId,
        string displayName,
        double? brightnessPct,
        bool ddcSupported,
        bool isDisplayActive,
        DateTimeOffset now,
        long ticks)
    {
        double effectiveBrightness = brightnessPct ?? DefaultFallbackBrightnessPct;
        var matchedSpec = MonitorProfileCatalog.Match(displayName);
        double minW = matchedSpec?.MinWatts ?? DefaultMinWatts;
        double maxW = matchedSpec?.MaxWatts ?? DefaultMaxWatts;
        double standbyW = matchedSpec?.StandbyWatts ?? DefaultStandbyWatts;
        bool profileMatched = matchedSpec is not null;

        var extra = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["brightness_pct"] = Math.Round(effectiveBrightness, 1),
            ["brightness_measured"] = brightnessPct.HasValue ? 1.0 : 0.0,
            ["ddc_ci_supported"] = ddcSupported ? 1.0 : 0.0,
            ["screen_on"] = isDisplayActive ? 1.0 : 0.0,
            ["display_active"] = isDisplayActive ? 1.0 : 0.0,
            ["profile_matched"] = profileMatched ? 1.0 : 0.0,
            ["p_min_watts"] = minW,
            ["p_max_watts"] = maxW,
            ["p_standby_watts"] = standbyW
        };

        string methodDesc = ddcSupported && brightnessPct.HasValue
            ? $"DDC/CI brightness={effectiveBrightness:F0}%"
            : brightnessPct.HasValue
                ? $"WMI panel brightness={effectiveBrightness:F0}%"
                : $"Brightness unavailable (assumed {effectiveBrightness:F0}%)";

        string rangeDesc = profileMatched
            ? $"matched profile '{matchedSpec!.DisplayName}' {minW:F1}-{maxW:F1} W, standby {standbyW:F1} W"
            : $"generic LCD range {minW:F0}-{maxW:F0} W, standby {standbyW:F1} W";

        return new TelemetrySample
        {
            DeviceId = monitorId,
            ComponentId = monitorId,
            SensorId = $"{monitorId}:ac_power",
            SensorName = displayName,
            Provider = Name,
            Category = ComponentCategory.Monitor,
            TimestampUtc = now,
            MonotonicTicks = ticks,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.MonitorAc,
            MeasurementType = MeasurementType.Estimated,
            Confidence = ConfidenceInfo.Medium(
                profileMatched && brightnessPct.HasValue ? 15.0 : (brightnessPct.HasValue ? 20.0 : 30.0),
                $"Monitor power model ({methodDesc}; {rangeDesc})"),
            SampleAge = TimeSpan.Zero,
            Status = isDisplayActive ? SensorStatus.Ok : SensorStatus.Sleeping,
            DiagnosticDetail = $"{methodDesc}, Active={isDisplayActive}, ProfileMatched={profileMatched}",
            ExtraMetrics = extra
        };
    }

    private static List<DdcPhysicalMonitorReading> QueryDdcCiPhysicalMonitors(IntPtr hMonitor)
    {
        var list = new List<DdcPhysicalMonitorReading>();
        try
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0 || count > 16)
            {
                return list;
            }

            var physMonitors = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physMonitors))
            {
                return list;
            }

            try
            {
                foreach (var pm in physMonitors)
                {
                    bool brightnessSupported = false;
                    double? brightnessPct = null;
                    bool powerOn = true;

                    try
                    {
                        if (GetMonitorCapabilities(pm.hPhysicalMonitor, out uint caps, out _))
                        {
                            brightnessSupported = (caps & McCapsBrightness) != 0;
                        }

                        if (brightnessSupported &&
                            GetMonitorBrightness(pm.hPhysicalMonitor, out uint minB, out uint curB, out uint maxB) &&
                            maxB > minB)
                        {
                            brightnessPct = Math.Clamp((curB - minB) * 100.0 / (maxB - minB), 0.0, 100.0);
                        }

                        if (caps != 0 &&
                            GetVCPFeatureAndVCPFeatureReply(pm.hPhysicalMonitor, VcpPowerMode, IntPtr.Zero, out uint powerMode, out _) &&
                            powerMode > 1)
                        {
                            powerOn = false;
                        }
                    }
                    catch
                    {
                        // Some monitors expose DDC handle but fail I2C transaction cleanly.
                    }

                    list.Add(new DdcPhysicalMonitorReading(
                        pm.szPhysicalMonitorDescription?.Trim() ?? "Generic Monitor",
                        brightnessSupported,
                        brightnessPct,
                        powerOn));
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, physMonitors);
            }
        }
        catch
        {
            // Ignore dxva2 errors cleanly (e.g. headless / Session 0).
        }

        return list;
    }

    private static List<(IntPtr HMonitor, string DeviceName)> EnumerateWin32Monitors()
    {
        var monitors = new List<(IntPtr, string)>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
            {
                var info = new MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
                string devName = GetMonitorInfoW(hMon, ref info)
                    ? info.szDevice?.Trim() ?? "DISPLAY"
                    : "DISPLAY";
                monitors.Add((hMon, devName));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Ignore in Session 0
        }

        return monitors;
    }

    private static List<WmiMonitorInfo> QueryWmiMonitors()
    {
        var list = new List<WmiMonitorInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, ManufacturerName, UserFriendlyName FROM WmiMonitorID");
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    string instance = obj["InstanceName"]?.ToString() ?? string.Empty;
                    string mfg = DecodeWmiUshortString(obj["ManufacturerName"] as ushort[]);
                    string model = DecodeWmiUshortString(obj["UserFriendlyName"] as ushort[]);
                    string display = string.IsNullOrWhiteSpace(model)
                        ? (string.IsNullOrWhiteSpace(mfg) ? "Monitor" : mfg)
                        : (!string.IsNullOrWhiteSpace(mfg) && !model.StartsWith(mfg, StringComparison.OrdinalIgnoreCase)
                            ? $"{mfg} {model}".Trim()
                            : model);
                    list.Add(new WmiMonitorInfo(instance, display));
                }
            }
        }
        catch
        {
            // WmiMonitorID may not be populated on headless VMs.
        }

        return list;
    }

    private static Dictionary<string, double> QueryWmiBrightnessMap()
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(inst) && obj["CurrentBrightness"] is not null)
                    {
                        map[inst] = Convert.ToDouble(obj["CurrentBrightness"]);
                    }
                }
            }
        }
        catch { }

        return map;
    }

    private static Dictionary<string, bool> QueryWmiDisplayActiveMap()
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, Active FROM WmiMonitorBasicDisplayParams");
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(inst) && obj["Active"] is bool active)
                    {
                        map[inst] = active;
                    }
                }
            }
        }
        catch { }

        return map;
    }

    private static string ResolveFriendlyName(string rawName, List<WmiMonitorInfo> wmiMonitors, int index)
    {
        if (index < wmiMonitors.Count && !string.IsNullOrWhiteSpace(wmiMonitors[index].DisplayName))
        {
            return wmiMonitors[index].DisplayName;
        }
        return string.IsNullOrWhiteSpace(rawName) ? $"Monitor {index + 1}" : rawName;
    }

    private static bool ResolveDisplayActive(Dictionary<string, bool> wmiActive, int index)
    {
        if (wmiActive.Count == 0)
        {
            return true;
        }

        int i = 0;
        foreach (bool active in wmiActive.Values)
        {
            if (i == index)
            {
                return active;
            }
            i++;
        }

        return wmiActive.Values.Any(v => v);
    }

    private static string DecodeWmiUshortString(ushort[]? chars)
    {
        if (chars is null || chars.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(chars.Length);
        foreach (ushort c in chars)
        {
            if (c == 0)
            {
                break;
            }
            sb.Append((char)c);
        }
        return sb.ToString().Trim();
    }

    private static string SanitizeId(string s) =>
        new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');

    private sealed record WmiMonitorInfo(string InstanceName, string DisplayName);
    private sealed record DdcPhysicalMonitorReading(string Description, bool DdcSupported, double? BrightnessPct, bool PowerOn);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorCapabilities(IntPtr hMonitor, out uint pdwMonitorCapabilities, out uint pdwSupportedColorTemperatures);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte bVCPCode, IntPtr pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }
}
