using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace WattScope.Hardware;

public sealed record GpuAdapterInfo(
    string Name,
    uint VendorId,
    uint DeviceId,
    ulong Luid,
    long DedicatedVramBytes,
    string? PnpDeviceId,
    bool IsPrimaryDisplay,
    bool IsSoftware);

/// <summary>
/// Reads WDDM adapter metadata (DXGI + WMI) and Windows "GPU Engine" performance counters
/// without Admin rights and without waking D3-suspended GPUs.
/// </summary>
public static class GpuEngineCounterReader
{
    public const uint VendorNvidia = 0x10DE;
    public const uint VendorAmd = 0x1002;
    public const uint VendorIntel = 0x8086;

    private static readonly Guid IID_IDXGIFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
    private const long AdapterCacheTtlMs = 30_000;
    private const long UtilCacheTtlMs = 1_500;

    private static readonly object CacheSync = new();
    private static IReadOnlyList<GpuAdapterInfo>? _cachedAdapters;
    private static long _adaptersCachedTickMs;
    private static PerformanceCounterCategory? _gpuEngineCategory;
    private static bool _gpuEngineCategoryMissing;
    private static Dictionary<ulong, double> _cachedLuidUtils = new();
    private static long _luidUtilsCachedTickMs;

    public static IReadOnlyList<GpuAdapterInfo> EnumerateAdapters(bool forceRefresh = false)
    {
        long nowMs = Environment.TickCount64;
        lock (CacheSync)
        {
            if (!forceRefresh && _cachedAdapters is not null && (nowMs - _adaptersCachedTickMs) < AdapterCacheTtlMs)
            {
                return _cachedAdapters;
            }
        }

        var pnpMap = QueryWmiVideoControllers();
        var results = new List<GpuAdapterInfo>();

        try
        {
            int hr = CreateDXGIFactory1(in IID_IDXGIFactory1, out IntPtr factoryPtr);
            if (hr >= 0 && factoryPtr != IntPtr.Zero)
            {
                try
                {
                    var factoryVtbl = Marshal.ReadIntPtr(factoryPtr);
                    // IDXGIFactory1::EnumAdapters1 is vtable slot 12 (IUnknown:3 + IDXGIObject:4 + IDXGIFactory:5 => index 12)
                    var enumAdapters1Ptr = Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size);
                    var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdapters1Ptr);

                    for (uint i = 0; i < 16; i++)
                    {
                        int enumHr = enumAdapters1(factoryPtr, i, out IntPtr adapterPtr);
                        if (enumHr < 0 || adapterPtr == IntPtr.Zero)
                        {
                            break;
                        }

                        try
                        {
                            var adapterVtbl = Marshal.ReadIntPtr(adapterPtr);
                            // IDXGIAdapter1::GetDesc1 is vtable slot 10 (IUnknown:3 + IDXGIObject:4 + IDXGIAdapter:3 => index 10)
                            var getDesc1Ptr = Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size);
                            var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1Ptr);

                            if (getDesc1(adapterPtr, out DxgiAdapterDesc1 desc) >= 0)
                            {
                                bool isSoftware = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0 || desc.VendorId == 0x1414;
                                if (isSoftware)
                                {
                                    continue;
                                }

                                ulong luid = ((ulong)(uint)desc.AdapterLuidHigh << 32) | (uint)desc.AdapterLuidLow;
                                string? pnpId = FindBestPnpMatch(pnpMap, desc.VendorId, desc.DeviceId, desc.Description);
                                bool isPrimary = i == 0;

                                results.Add(new GpuAdapterInfo(
                                    desc.Description.Trim(),
                                    desc.VendorId,
                                    desc.DeviceId,
                                    luid,
                                    (long)desc.DedicatedVideoMemory,
                                    pnpId,
                                    isPrimary,
                                    false));
                            }
                        }
                        finally
                        {
                            Marshal.Release(adapterPtr);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(factoryPtr);
                }
            }
        }
        catch
        {
            // Fall back to WMI-only enumeration below if DXGI unavailable (e.g. Session 0 headless).
        }

        if (results.Count == 0 && pnpMap.Count > 0)
        {
            for (int i = 0; i < pnpMap.Count; i++)
            {
                var item = pnpMap[i];
                results.Add(new GpuAdapterInfo(
                    item.Name,
                    item.VendorId,
                    item.DeviceId,
                    0,
                    item.AdapterRamBytes,
                    item.PnpDeviceId,
                    i == 0,
                    false));
            }
        }

        lock (CacheSync)
        {
            _cachedAdapters = results;
            _adaptersCachedTickMs = Environment.TickCount64;
        }

        return results;
    }

    /// <summary>
    /// Samples Windows "GPU Engine" utilization (%) grouped by adapter LUID (or total across engines).
    /// Cached across providers for 1.5s so multiple GPU/LHM providers share one OS counter read per poll cycle.
    /// Non-Admin compatible and does not wake suspended GPUs.
    /// </summary>
    public static Dictionary<ulong, double> SampleUtilizationByLuid()
    {
        long nowMs = Environment.TickCount64;
        lock (CacheSync)
        {
            if (_gpuEngineCategoryMissing)
            {
                return _cachedLuidUtils;
            }

            if (_luidUtilsCachedTickMs > 0 && (nowMs - _luidUtilsCachedTickMs) < UtilCacheTtlMs)
            {
                return _cachedLuidUtils;
            }

            var totalsByLuid = new Dictionary<ulong, double>();
            try
            {
                _gpuEngineCategory ??= new PerformanceCounterCategory("GPU Engine");
                var data = _gpuEngineCategory.ReadCategory();
                if (!data.Contains("Utilization Percentage"))
                {
                    _cachedLuidUtils = totalsByLuid;
                    _luidUtilsCachedTickMs = nowMs;
                    return totalsByLuid;
                }

                var instanceDataCollection = data["Utilization Percentage"];
                var byLuidEngine = new Dictionary<(ulong Luid, string Engine), double>();

                foreach (InstanceData instanceData in instanceDataCollection.Values)
                {
                    string name = instanceData.InstanceName;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    float val = CounterSample.Calculate(instanceData.Sample);
                    if (float.IsNaN(val) || float.IsInfinity(val) || val <= 0f)
                    {
                        continue;
                    }

                    if (!TryParseLuidAndEngine(name, out ulong luid, out string engine))
                    {
                        continue;
                    }

                    var key = (luid, engine);
                    byLuidEngine[key] = byLuidEngine.TryGetValue(key, out double cur) ? cur + val : val;
                }

                foreach (var kvp in byLuidEngine)
                {
                    ulong luid = kvp.Key.Luid;
                    double clampedEngine = Math.Clamp(kvp.Value, 0.0, 100.0);
                    if (!totalsByLuid.TryGetValue(luid, out double currentMax) || clampedEngine > currentMax)
                    {
                        totalsByLuid[luid] = clampedEngine;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                _gpuEngineCategoryMissing = true;
            }
            catch
            {
                // GPU Engine counter may be unavailable on some Server/older Windows builds.
            }

            _cachedLuidUtils = totalsByLuid;
            _luidUtilsCachedTickMs = Environment.TickCount64;
            return totalsByLuid;
        }
    }

    private static bool TryParseLuidAndEngine(string instanceName, out ulong luid, out string engine)
    {
        luid = 0;
        engine = "3D";

        // Format: pid_10704_luid_0x00000000_0x0000B97E_phys_0_eng_0_engtype_3D
        int luidIdx = instanceName.IndexOf("_luid_0x", StringComparison.OrdinalIgnoreCase);
        if (luidIdx < 0)
        {
            return false;
        }

        ReadOnlySpan<char> span = instanceName.AsSpan(luidIdx + 8);
        int sepIdx = span.IndexOf('_');
        if (sepIdx <= 0 || sepIdx + 3 >= span.Length)
        {
            return false;
        }

        ReadOnlySpan<char> highSpan = span[..sepIdx];
        ReadOnlySpan<char> rem = span[(sepIdx + 1)..];
        if (rem.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            rem = rem[2..];
        }

        int nextSep = rem.IndexOf('_');
        ReadOnlySpan<char> lowSpan = nextSep > 0 ? rem[..nextSep] : rem;

        if (!uint.TryParse(highSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint high) ||
            !uint.TryParse(lowSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint low))
        {
            return false;
        }

        luid = ((ulong)high << 32) | low;

        int engTypeIdx = instanceName.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
        if (engTypeIdx >= 0)
        {
            engine = instanceName[(engTypeIdx + 9)..];
        }

        return true;
    }

    private static string? FindBestPnpMatch(
        IReadOnlyList<(string Name, string PnpDeviceId, uint VendorId, uint DeviceId, long AdapterRamBytes)> wmiControllers,
        uint vendorId,
        uint deviceId,
        string dxgiName)
    {
        foreach (var item in wmiControllers)
        {
            if (item.VendorId == vendorId && item.DeviceId == deviceId)
            {
                return item.PnpDeviceId;
            }
        }

        foreach (var item in wmiControllers)
        {
            if (item.VendorId == vendorId &&
                (item.Name.Contains(dxgiName, StringComparison.OrdinalIgnoreCase) ||
                 dxgiName.Contains(item.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return item.PnpDeviceId;
            }
        }

        return wmiControllers.FirstOrDefault(x => x.VendorId == vendorId).PnpDeviceId;
    }

    private static List<(string Name, string PnpDeviceId, uint VendorId, uint DeviceId, long AdapterRamBytes)> QueryWmiVideoControllers()
    {
        var list = new List<(string, string, uint, uint, long)>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID, AdapterRAM FROM Win32_VideoController");
            using var collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
            {
                using (obj)
                {
                    string name = obj["Name"]?.ToString() ?? string.Empty;
                    string pnp = obj["PNPDeviceID"]?.ToString() ?? string.Empty;
                    long ram = obj["AdapterRAM"] is uint u ? u : (obj["AdapterRAM"] is ulong ul ? (long)ul : 0L);

                    ParsePciVenDev(pnp, out uint ven, out uint dev);
                    if (ven != 0)
                    {
                        list.Add((name, pnp, ven, dev, ram));
                    }
                }
            }
        }
        catch
        {
            // Ignore WMI failures cleanly.
        }

        return list;
    }

    public static void ParsePciVenDev(string pnpDeviceId, out uint vendorId, out uint deviceId)
    {
        vendorId = 0;
        deviceId = 0;
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return;
        }

        int venIdx = pnpDeviceId.IndexOf("VEN_", StringComparison.OrdinalIgnoreCase);
        if (venIdx >= 0 && venIdx + 8 <= pnpDeviceId.Length)
        {
            uint.TryParse(pnpDeviceId.AsSpan(venIdx + 4, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorId);
        }

        int devIdx = pnpDeviceId.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
        if (devIdx >= 0 && devIdx + 8 <= pnpDeviceId.Length)
        {
            uint.TryParse(pnpDeviceId.AsSpan(devIdx + 4, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out deviceId);
        }
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 pDesc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }
}
