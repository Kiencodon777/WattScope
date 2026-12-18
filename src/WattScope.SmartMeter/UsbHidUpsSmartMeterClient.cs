using System.Runtime.InteropServices;
using System.Text;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public sealed class UsbHidUpsSmartMeterClient : SmartMeterClientBase
{
    private const ushort UsagePagePowerDevice = 0x0084;
    private const ushort UsagePageBatterySystem = 0x0085;

    private const ushort UsageVoltage = 0x0030;
    private const ushort UsageCurrent = 0x0031;
    private const ushort UsageApparentPower = 0x0033;
    private const ushort UsageActivePower = 0x0034;

    private readonly SmartMeterProviderType _providerType;

    public override SmartMeterProviderType ProviderType => _providerType;

    public UsbHidUpsSmartMeterClient(SmartMeterProviderType providerType = SmartMeterProviderType.UsbHidUps)
    {
        _providerType = providerType;
    }

    public override Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var providerName = _providerType == SmartMeterProviderType.DigitalPsu ? "DigitalPSU-HID" : "USB-HID-UPS";

        try
        {
            var reading = TryReadFirstHidPowerDevice(config.TopicOrEntityId);
            if (reading is null)
            {
                return Task.FromResult(BuildUnavailableSample(
                    config,
                    providerName,
                    "hid:none",
                    "USB HID Power Device",
                    SensorStatus.Disconnected,
                    "No active USB HID Power Device (Usage Page 0x84/0x85) found."));
            }

            if (!reading.Success)
            {
                return Task.FromResult(BuildUnavailableSample(
                    config,
                    providerName,
                    reading.DeviceId,
                    reading.DeviceName,
                    SensorStatus.Faulted,
                    reading.Diagnostic ?? "USB HID Power Device read failed."));
            }

            var sample = BuildSampleFromQuantities(
                config,
                providerName,
                reading.DeviceId,
                reading.DeviceName,
                reading.ActiveWatts,
                reading.ApparentVa,
                null,
                reading.VoltageVolts,
                reading.CurrentAmps,
                null,
                DateTimeOffset.UtcNow,
                reading.Diagnostic);

            return Task.FromResult(sample);
        }
        catch (Exception ex)
        {
            return Task.FromResult(BuildUnavailableSample(
                config,
                providerName,
                "hid:error",
                "USB HID Power Device",
                SensorStatus.Faulted,
                $"USB HID enumeration error: {ex.Message}"));
        }
    }

    private static HidPowerReading? TryReadFirstHidPowerDevice(string? preferredFilter)
    {
        HidD_GetHidGuid(out var hidGuid);
        var devInfoSet = SetupDiGetClassDevsW(
            ref hidGuid,
            null,
            IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);

        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
        {
            return null;
        }

        try
        {
            var interfaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            uint index = 0;
            while (SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref hidGuid, index, ref interfaceData))
            {
                index++;
                var devicePath = GetDeviceInterfacePath(devInfoSet, ref interfaceData);
                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(preferredFilter)
                    && !devicePath.Contains(preferredFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var reading = ProbeDevicePath(devicePath);
                if (reading is not null)
                {
                    return reading;
                }
            }

            return null;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static HidPowerReading? ProbeDevicePath(string devicePath)
    {
        // Open passively with read-only / query-only access; never write output reports
        var handle = CreateFileW(
            devicePath,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle == InvalidHandleValue || handle == IntPtr.Zero)
        {
            handle = CreateFileW(
                devicePath,
                0,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
        }

        if (handle == InvalidHandleValue || handle == IntPtr.Zero)
        {
            return null;
        }

        var preparsedData = IntPtr.Zero;
        try
        {
            if (!HidD_GetPreparsedData(handle, out preparsedData) || preparsedData == IntPtr.Zero)
            {
                return null;
            }

            if (HidP_GetCaps(preparsedData, out var caps) != HidpStatusSuccess)
            {
                return null;
            }

            if (caps.UsagePage != UsagePagePowerDevice && caps.UsagePage != UsagePageBatterySystem)
            {
                return null;
            }

            var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            HidD_GetAttributes(handle, ref attrs);

            var productName = ReadProductString(handle) ?? $"USB HID Power Device ({attrs.VendorID:X4}:{attrs.ProductID:X4})";
            var deviceId = $"hid:{attrs.VendorID:X4}:{attrs.ProductID:X4}";

            double? activeW = null, apparentVa = null, voltageV = null, currentA = null;

            // Read passive Feature Reports (ReportType = 2) first, then Input Reports (ReportType = 0)
            if (caps.NumberFeatureValueCaps > 0 && caps.FeatureReportByteLength > 0)
            {
                ReadValueCaps(handle, preparsedData, HidpReportType.Feature, caps.NumberFeatureValueCaps, caps.FeatureReportByteLength,
                    ref activeW, ref apparentVa, ref voltageV, ref currentA);
            }

            if (activeW is null && apparentVa is null && caps.NumberInputValueCaps > 0 && caps.InputReportByteLength > 0)
            {
                ReadValueCaps(handle, preparsedData, HidpReportType.Input, caps.NumberInputValueCaps, caps.InputReportByteLength,
                    ref activeW, ref apparentVa, ref voltageV, ref currentA);
            }

            if (activeW is null && apparentVa is null)
            {
                return new HidPowerReading(
                    false,
                    deviceId,
                    productName,
                    null,
                    null,
                    voltageV,
                    currentA,
                    "HID Power Device detected, but ActivePower (0x84:0x34) and ApparentPower (0x84:0x33) reports were unavailable.");
            }

            return new HidPowerReading(true, deviceId, productName, activeW, apparentVa, voltageV, currentA, null);
        }
        finally
        {
            if (preparsedData != IntPtr.Zero)
            {
                HidD_FreePreparsedData(preparsedData);
            }

            CloseHandle(handle);
        }
    }

    private static void ReadValueCaps(
        IntPtr handle,
        IntPtr preparsedData,
        HidpReportType reportType,
        ushort numValueCaps,
        ushort reportByteLength,
        ref double? activeW,
        ref double? apparentVa,
        ref double? voltageV,
        ref double? currentA)
    {
        var capCount = numValueCaps;
        var caps = new HIDP_VALUE_CAPS[capCount];
        if (HidP_GetValueCaps(reportType, caps, ref capCount, preparsedData) != HidpStatusSuccess)
        {
            return;
        }

        var reportCache = new Dictionary<byte, byte[]>();

        for (var i = 0; i < capCount; i++)
        {
            var vc = caps[i];
            if (vc.UsagePage != UsagePagePowerDevice || vc.IsRange != 0)
            {
                continue;
            }

            if (vc.Usage is not (UsageActivePower or UsageApparentPower or UsageVoltage or UsageCurrent))
            {
                continue;
            }

            if (!reportCache.TryGetValue(vc.ReportID, out var reportBuf))
            {
                reportBuf = new byte[reportByteLength];
                reportBuf[0] = vc.ReportID;
                var ok = reportType == HidpReportType.Feature
                    ? HidD_GetFeature(handle, reportBuf, (uint)reportBuf.Length)
                    : HidD_GetInputReport(handle, reportBuf, (uint)reportBuf.Length);

                if (!ok)
                {
                    reportCache[vc.ReportID] = Array.Empty<byte>();
                    continue;
                }
                reportCache[vc.ReportID] = reportBuf;
            }

            if (reportBuf.Length == 0)
            {
                continue;
            }

            if (HidP_GetUsageValue(reportType, vc.UsagePage, vc.LinkCollection, vc.Usage, out var rawVal, preparsedData, reportBuf, (uint)reportBuf.Length) != HidpStatusSuccess)
            {
                continue;
            }

            var scaled = ScaleHidValue(rawVal, vc);
            switch (vc.Usage)
            {
                case UsageActivePower:
                    activeW ??= scaled;
                    break;
                case UsageApparentPower:
                    apparentVa ??= scaled;
                    break;
                case UsageVoltage:
                    voltageV ??= scaled;
                    break;
                case UsageCurrent:
                    currentA ??= scaled;
                    break;
            }
        }
    }

    private static double ScaleHidValue(uint rawVal, HIDP_VALUE_CAPS vc)
    {
        double val = rawVal;
        if (vc.PhysicalMax > vc.PhysicalMin && vc.LogicalMax > vc.LogicalMin)
        {
            var ratio = (val - vc.LogicalMin) / (vc.LogicalMax - vc.LogicalMin);
            val = vc.PhysicalMin + ratio * (vc.PhysicalMax - vc.PhysicalMin);
        }

        return val;
    }

    private static string? ReadProductString(IntPtr handle)
    {
        var buf = new byte[256];
        if (!HidD_GetProductString(handle, buf, (uint)buf.Length))
        {
            return null;
        }

        var str = Encoding.Unicode.GetString(buf);
        var nul = str.IndexOf('\0');
        if (nul >= 0) str = str[..nul];
        return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
    }

    private static string? GetDeviceInterfacePath(IntPtr devInfoSet, ref SP_DEVICE_INTERFACE_DATA interfaceData)
    {
        SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);
        if (requiredSize <= 4 || requiredSize > 4096)
        {
            return null;
        }

        var detailPtr = Marshal.AllocHGlobal((int)requiredSize);
        try
        {
            Marshal.WriteInt32(detailPtr, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, detailPtr, requiredSize, out _, IntPtr.Zero))
            {
                return null;
            }

            return Marshal.PtrToStringUni(IntPtr.Add(detailPtr, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(detailPtr);
        }
    }

    private sealed record HidPowerReading(
        bool Success,
        string DeviceId,
        string DeviceName,
        double? ActiveWatts,
        double? ApparentVa,
        double? VoltageVolts,
        double? CurrentAmps,
        string? Diagnostic);

    #region Win32 HID / SetupAPI P/Invoke

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const int HidpStatusSuccess = 0x00110000;

    private enum HidpReportType
    {
        Input = 0,
        Output = 1,
        Feature = 2
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct HIDP_VALUE_CAPS
    {
        [FieldOffset(0)] public ushort UsagePage;
        [FieldOffset(2)] public byte ReportID;
        [FieldOffset(3)] public byte IsAlias;
        [FieldOffset(4)] public ushort BitField;
        [FieldOffset(6)] public ushort LinkCollection;
        [FieldOffset(8)] public ushort LinkUsage;
        [FieldOffset(10)] public ushort LinkUsagePage;
        [FieldOffset(12)] public byte IsRange;
        [FieldOffset(13)] public byte IsStringRange;
        [FieldOffset(14)] public byte IsDesignatorRange;
        [FieldOffset(15)] public byte IsAbsolute;
        [FieldOffset(16)] public byte HasNull;
        [FieldOffset(17)] public byte Reserved;
        [FieldOffset(18)] public ushort BitSize;
        [FieldOffset(20)] public ushort ReportCount;
        [FieldOffset(32)] public uint UnitsExp;
        [FieldOffset(36)] public uint Units;
        [FieldOffset(40)] public int LogicalMin;
        [FieldOffset(44)] public int LogicalMax;
        [FieldOffset(48)] public int PhysicalMin;
        [FieldOffset(52)] public int PhysicalMax;
        [FieldOffset(56)] public ushort Usage;
    }

    [DllImport("hid.dll", SetLastError = true)]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetProductString(IntPtr hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(IntPtr hidDeviceObject, [In, Out] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetInputReport(IntPtr hidDeviceObject, [In, Out] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetValueCaps(
        HidpReportType reportType,
        [Out] HIDP_VALUE_CAPS[] valueCaps,
        ref ushort valueCapsLength,
        IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetUsageValue(
        HidpReportType reportType,
        ushort usagePage,
        ushort linkCollection,
        ushort usage,
        out uint usageValue,
        IntPtr preparsedData,
        [In] byte[] report,
        uint reportLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
