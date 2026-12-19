using System.ComponentModel;
using System.Runtime.InteropServices;
using Serilog;
using WattScope.Core.Enums;

namespace WattScope.BackgroundService;

/// <summary>
/// Monitors Windows power transitions (WM_POWERBROADCAST / WM_QUERYENDSESSION / WM_ENDSESSION)
/// and hardware hot-plug events (WM_DEVICECHANGE + RegisterDeviceNotificationW for Monitor/HID/USB)
/// using a lightweight native Win32 hidden top-level window without WPF dependencies.
/// </summary>
public sealed class SystemLifecycleMonitor : IDisposable
{
    private const int WmDestroy = 0x0002;
    private const int WmClose = 0x0010;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const int WmPowerBroadcast = 0x0218;
    private const int WmDeviceChange = 0x0219;

    private const int PbtApmSuspend = 0x0004;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmResumeAutomatic = 0x0012;

    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007;

    private const uint DeviceNotifyWindowHandle = 0x00000000;
    private const uint DbtDevTypDeviceInterface = 0x00000005;

    private static readonly Guid GuidDevInterfaceMonitor = new("E6F07B5F-EE97-4a90-B076-33F57BF4EAA7");
    private static readonly Guid GuidDevInterfaceHid = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    private static readonly Guid GuidDevInterfaceUsbDevice = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    private const int DeviceChangeDebounceMs = 2500;

    private readonly object _sync = new();
    private readonly List<IntPtr> _deviceNotifyHandles = [];
    private readonly string _windowClassName = "WattScopeHiddenLifecycle_" + Guid.NewGuid().ToString("N");
    private readonly WndProcDelegate _wndProcDelegate;

    private Thread? _windowThread;
    private IntPtr _hwnd;
    private IntPtr _hInstance;
    private ushort _classAtom;
    private Timer? _debounceTimer;
    private bool _inSuspend;
    private long _lastResumeTickMs;
    private bool _started;
    private bool _disposed;

    public SystemLifecycleMonitor()
    {
        _wndProcDelegate = WndProc;
    }

    public event Action<PowerTransitionKind>? PowerModeChanged;
    public event Action? DeviceTopologyChanged;

    public void Start()
    {
        lock (_sync)
        {
            if (_started || _disposed)
            {
                return;
            }
            _started = true;
        }

        using var ready = new ManualResetEventSlim(false);
        _windowThread = new Thread(() => RunMessageLoop(ready))
        {
            Name = "WattScope.Win32LifecycleLoop",
            IsBackground = true
        };
        _windowThread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void RunMessageLoop(ManualResetEventSlim ready)
    {
        try
        {
            _hInstance = GetModuleHandleW(null);
            var wndClass = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = _hInstance,
                lpszClassName = _windowClassName
            };

            _classAtom = RegisterClassExW(ref wndClass);
            if (_classAtom == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassExW failed.");
            }

            // Must be a top-level hidden window (hWndParent = IntPtr.Zero, NOT HWND_MESSAGE)
            // so Windows delivers broadcast WM_POWERBROADCAST / WM_ENDSESSION / WM_DEVICECHANGE messages.
            var hwnd = CreateWindowExW(
                dwExStyle: 0,
                lpClassName: _windowClassName,
                lpWindowName: "WattScopeHiddenDeviceMonitor",
                dwStyle: 0,
                x: 0,
                y: 0,
                nWidth: 0,
                nHeight: 0,
                hWndParent: IntPtr.Zero,
                hMenu: IntPtr.Zero,
                hInstance: _hInstance,
                lpParam: IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW failed.");
            }

            bool shouldCloseImmediately;
            lock (_sync)
            {
                _hwnd = hwnd;
                shouldCloseImmediately = _disposed;
            }

            if (shouldCloseImmediately)
            {
                DestroyWindow(hwnd);
                ready.Set();
                return;
            }

            RegisterInterfaceNotification(hwnd, GuidDevInterfaceMonitor);
            RegisterInterfaceNotification(hwnd, GuidDevInterfaceHid);
            RegisterInterfaceNotification(hwnd, GuidDevInterfaceUsbDevice);

            ready.Set();

            while (true)
            {
                int ret = GetMessageW(out var msg, IntPtr.Zero, 0, 0);
                if (ret <= 0)
                {
                    if (ret == -1)
                    {
                        Log.Warning("GetMessageW returned -1 (Win32 error {Error}) in SystemLifecycleMonitor.", Marshal.GetLastWin32Error());
                    }
                    break;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Hidden Win32 lifecycle window initialization degraded; 30s topology fallback remains active.");
            ready.Set();
        }
        finally
        {
            CleanupWindowHandles();
        }
    }

    private void RegisterInterfaceNotification(IntPtr hwnd, Guid interfaceGuid)
    {
        try
        {
            var filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DbtDevTypDeviceInterface,
                dbcc_reserved = 0,
                dbcc_classguid = interfaceGuid,
                dbcc_name = '\0'
            };

            IntPtr ptr = Marshal.AllocHGlobal(filter.dbcc_size);
            try
            {
                Marshal.StructureToPtr(filter, ptr, fDeleteOld: false);
                IntPtr hNotify = RegisterDeviceNotificationW(hwnd, ptr, DeviceNotifyWindowHandle);
                if (hNotify != IntPtr.Zero)
                {
                    lock (_sync)
                    {
                        _deviceNotifyHandles.Add(hNotify);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            // Ignore per-interface registration failure
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmDeviceChange:
            {
                int evt = unchecked((int)wParam.ToInt64());
                if (evt is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevNodesChanged)
                {
                    ScheduleDebouncedTopologyNotification();
                }
                return IntPtr.Zero;
            }

            case WmPowerBroadcast:
            {
                int pbt = unchecked((int)wParam.ToInt64());
                if (pbt == PbtApmSuspend)
                {
                    lock (_sync)
                    {
                        _inSuspend = true;
                    }
                    EmitPowerTransitionSafe(PowerTransitionKind.Suspend);
                }
                else if (pbt is PbtApmResumeSuspend or PbtApmResumeAutomatic)
                {
                    bool shouldEmit = false;
                    long nowTicks = Environment.TickCount64;
                    lock (_sync)
                    {
                        if (_inSuspend)
                        {
                            _inSuspend = false;
                            _lastResumeTickMs = nowTicks;
                            shouldEmit = true;
                        }
                        else if ((nowTicks - _lastResumeTickMs) > 2000)
                        {
                            _lastResumeTickMs = nowTicks;
                            shouldEmit = true;
                        }
                    }

                    if (shouldEmit)
                    {
                        EmitPowerTransitionSafe(PowerTransitionKind.Resume);
                    }
                }
                return new IntPtr(1);
            }

            case WmQueryEndSession:
                return new IntPtr(1);

            case WmEndSession:
            {
                if (wParam != IntPtr.Zero)
                {
                    EmitPowerTransitionSafe(PowerTransitionKind.CleanShutdown);
                }
                return IntPtr.Zero;
            }

            case WmClose:
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void EmitPowerTransitionSafe(PowerTransitionKind kind)
    {
        try
        {
            PowerModeChanged?.Invoke(kind);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "PowerModeChanged handler threw on transition {Kind}", kind);
        }
    }

    private void ScheduleDebouncedTopologyNotification()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer ??= new Timer(_ =>
            {
                try
                {
                    DeviceTopologyChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "DeviceTopologyChanged handler failed.");
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _debounceTimer.Change(DeviceChangeDebounceMs, Timeout.Infinite);
        }
    }

    private void CleanupWindowHandles()
    {
        List<IntPtr> notifyHandles;
        IntPtr hwnd;
        ushort classAtom;
        IntPtr hInstance;

        lock (_sync)
        {
            notifyHandles = [.. _deviceNotifyHandles];
            _deviceNotifyHandles.Clear();
            hwnd = _hwnd;
            _hwnd = IntPtr.Zero;
            classAtom = _classAtom;
            _classAtom = 0;
            hInstance = _hInstance;
        }

        foreach (var h in notifyHandles)
        {
            try
            {
                UnregisterDeviceNotification(h);
            }
            catch
            {
            }
        }

        if (hwnd != IntPtr.Zero)
        {
            try
            {
                DestroyWindow(hwnd);
            }
            catch
            {
            }
        }

        if (classAtom != 0)
        {
            try
            {
                UnregisterClassW(_windowClassName, hInstance);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        IntPtr hwnd;
        Thread? windowThread;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _debounceTimer?.Dispose();
            _debounceTimer = null;

            hwnd = _hwnd;
            windowThread = _windowThread;
        }

        if (hwnd != IntPtr.Zero)
        {
            try
            {
                PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
            }
        }

        if (windowThread is not null && windowThread.IsAlive && Thread.CurrentThread != windowThread)
        {
            windowThread.Join(TimeSpan.FromSeconds(2));
        }

        GC.KeepAlive(_wndProcDelegate);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public uint dbcc_devicetype;
        public uint dbcc_reserved;
        public Guid dbcc_classguid;
        public char dbcc_name;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterDeviceNotificationW(IntPtr hRecipient, IntPtr notificationFilter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);
}
