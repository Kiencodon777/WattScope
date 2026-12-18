using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace WattScope.Hardware;

public enum GpuDevicePowerState
{
    Unknown = 0,
    D0Active = 1,
    D1LowPower = 2,
    D2LowPower = 3,
    D3Suspended = 4
}

public enum StoragePowerMode
{
    Unknown = 0,
    ActiveOrIdle = 1,
    StandbySleeping = 2
}

/// <summary>
/// Non-waking hardware state probes using Windows SetupAPI/CfgMgr32, IOCTL_STORAGE_CHECK_POWER_MODE,
/// and passive performance counters. Never triggers dGPU wake-up or HDD spin-up.
/// </summary>
public static class PassivePowerStateProbe
{
    private const uint CR_SUCCESS = 0x00000000;
    private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    private const uint DEVPROP_TYPE_BINARY = 0x00000019;

    // DEVPKEY_Device_PowerData: {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 32
    private static readonly DevPropKey DevPkeyDevicePowerData = new()
    {
        FmtId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 32
    };

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_CHECK_POWER_MODE = 0x002D4804;

    private const int PowerDeviceD0 = 1;
    private const int PowerDeviceD1 = 2;
    private const int PowerDeviceD2 = 3;
    private const int PowerDeviceD3 = 4;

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

    /// <summary>
    /// Queries CM_Get_DevNode_Property(DEVPKEY_Device_PowerData) for the given PnP instance ID.
    /// Does not send D0 wake IRPs to the device.
    /// </summary>
    public static GpuDevicePowerState GetDevicePowerState(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return GpuDevicePowerState.Unknown;
        }

        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, pnpDeviceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
            {
                return GpuDevicePowerState.Unknown;
            }

            uint bufferSize = 64;
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                uint result = CM_Get_DevNode_PropertyW(
                    devInst,
                    in DevPkeyDevicePowerData,
                    out uint propType,
                    buffer,
                    ref bufferSize,
                    0);

                if (result == 0x0000001A && bufferSize > 64 && bufferSize <= 4096) // CR_BUFFER_SMALL
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = Marshal.AllocHGlobal((int)bufferSize);
                    result = CM_Get_DevNode_PropertyW(
                        devInst,
                        in DevPkeyDevicePowerData,
                        out propType,
                        buffer,
                        ref bufferSize,
                        0);
                }

                if (result != CR_SUCCESS || propType != DEVPROP_TYPE_BINARY || bufferSize < 12)
                {
                    return GpuDevicePowerState.Unknown;
                }

                // CM_POWER_DATA layout:
                // DWORD PD_Size (0)
                // DEVICE_POWER_STATE PD_MostRecentPowerState (4)
                // DWORD PD_Capabilities (8)
                int mostRecentState = Marshal.ReadInt32(buffer, 4);
                return mostRecentState switch
                {
                    PowerDeviceD0 => GpuDevicePowerState.D0Active,
                    PowerDeviceD1 => GpuDevicePowerState.D1LowPower,
                    PowerDeviceD2 => GpuDevicePowerState.D2LowPower,
                    PowerDeviceD3 => GpuDevicePowerState.D3Suspended,
                    _ => GpuDevicePowerState.Unknown
                };
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return GpuDevicePowerState.Unknown;
        }
    }

    /// <summary>
    /// Checks whether a secondary dGPU appears sleeping/suspended based on passive PnP power data
    /// and GPU Engine activity counters. Never calls vendor APIs that could trigger D3->D0 transition.
    /// </summary>
    public static bool IsGpuSleepingPassive(string? pnpDeviceId, double? gpuEngineUtilPercent, bool isPrimaryDisplayGpu)
    {
        var powerState = GetDevicePowerState(pnpDeviceId);
        if (powerState == GpuDevicePowerState.D3Suspended)
        {
            // If GPU Engine reports active utilization (>0.5%), D3 state may be stale; otherwise honor D3.
            if (!gpuEngineUtilPercent.HasValue || gpuEngineUtilPercent.Value <= 0.5)
            {
                return true;
            }
        }

        // Primary display adapter driving active desktop is not D3cold, even if idle.
        if (isPrimaryDisplayGpu)
        {
            return false;
        }

        return powerState == GpuDevicePowerState.D3Suspended;
    }

    /// <summary>
    /// Checks physical disk power mode via IOCTL_STORAGE_CHECK_POWER_MODE (non-waking when driver supports it)
    /// and passive PhysicalDisk activity check. Avoids ATA IDENTIFY/SMART polls.
    /// </summary>
    public static StoragePowerMode CheckStoragePowerMode(int physicalDriveIndex, double? physicalDiskBusyPercent = null)
    {
        // If Windows PhysicalDisk counter already observes recent disk I/O, drive is active without needing an IOCTL.
        if (physicalDiskBusyPercent.HasValue && physicalDiskBusyPercent.Value > 0.1)
        {
            return StoragePowerMode.ActiveOrIdle;
        }

        string devicePath = $@"\\.\PhysicalDrive{physicalDriveIndex}";
        try
        {
            // Open with 0 desired access (metadata/IOCTL query where permitted) or GENERIC_READ fallback.
            using SafeFileHandle handle = CreateFileW(
                devicePath,
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                using SafeFileHandle readHandle = CreateFileW(
                    devicePath,
                    GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (readHandle.IsInvalid)
                {
                    return StoragePowerMode.Unknown;
                }

                return QueryCheckPowerModeIoctl(readHandle);
            }

            return QueryCheckPowerModeIoctl(handle);
        }
        catch
        {
            return StoragePowerMode.Unknown;
        }
    }

    private static StoragePowerMode QueryCheckPowerModeIoctl(SafeFileHandle handle)
    {
        // STORAGE_POWER_MODE or single BYTE/DWORD status depending on miniport:
        // Windows IOCTL_STORAGE_CHECK_POWER_MODE returns 1 byte or DWORD:
        // 0x00 = Standby/Sleep, 0x80 = Idle, 0xFF = Active/Idle
        byte[] outBuffer = new byte[4];
        bool ok = DeviceIoControl(
            handle,
            IOCTL_STORAGE_CHECK_POWER_MODE,
            IntPtr.Zero,
            0,
            outBuffer,
            (uint)outBuffer.Length,
            out uint bytesReturned,
            IntPtr.Zero);

        if (!ok || bytesReturned == 0)
        {
            return StoragePowerMode.Unknown;
        }

        byte mode = outBuffer[0];
        return mode == 0x00 ? StoragePowerMode.StandbySleeping : StoragePowerMode.ActiveOrIdle;
    }

    /// <summary>
    /// Checks if any monitor session display is actively powered on using WMI / Win32 desktop state.
    /// </summary>
    public static bool IsAnyDisplayActive()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT Active FROM WmiMonitorBasicDisplayParams");
            foreach (ManagementBaseObject obj in searcher.Get())
            {
                using (obj)
                {
                    if (obj["Active"] is bool active && active)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore WMI errors in headless/Service session and assume active if desktop monitors exist.
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(
        out uint pdnDevInst,
        string pDeviceID,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DevPropKey propertyKey,
        out uint propertyType,
        IntPtr propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
