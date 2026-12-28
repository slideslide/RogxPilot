using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

public static class ServiceHost
{
    public const string ServiceName = "RogxPowerDaemon";
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_START_PENDING = 2;
    private const uint SERVICE_STOP_PENDING = 3;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_RUNNING = 4;
    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_ACCEPT_POWEREVENT = 0x00000040;
    private const uint SERVICE_CONTROL_STOP = 1;
    private const uint SERVICE_CONTROL_SHUTDOWN = 5;
    private const uint SERVICE_CONTROL_POWEREVENT = 13;
    private const uint DEVICE_NOTIFY_SERVICE_HANDLE = 1;
    private const uint DEVICE_NOTIFY_CALLBACK = 2;

    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private static Guid GuidLidSwitch = new("ba3e0f4d-b817-4094-a2d1-d56379e6a0f3");
    private static Guid GuidAcDcSource = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");

    private static IntPtr _statusHandle;
    private static IntPtr _lidNotify;
    private static IntPtr _acdcNotify;
    private static IntPtr _suspendResumeNotify;
    private static SERVICE_STATUS _status;
    private static DaemonEngine _engine;
    private static readonly ManualResetEventSlim _stopEvent = new(false);

    private static ServiceMainDelegate _serviceMainDelegate;
    private static HandlerExDelegate _handlerDelegate;
    private static DeviceNotifyCallbackDelegate _suspendResumeDelegate;

    private delegate void ServiceMainDelegate(uint argc, IntPtr argv);
    private delegate uint HandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);
    private delegate uint DeviceNotifyCallbackDelegate(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string lpServiceName;
        public ServiceMainDelegate lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher(SERVICE_TABLE_ENTRY[] lpServiceStartTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string lpServiceName, HandlerExDelegate lpHandlerProc, IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    private static string _baseDir;
    public static bool RunAsService(string baseDir)
    {
        _baseDir = baseDir;
        _serviceMainDelegate = ServiceMain;
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY { lpServiceName = ServiceName, lpServiceProc = _serviceMainDelegate },
            new SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = null }
        };
        if (!StartServiceCtrlDispatcher(table))
        {
            int err = Marshal.GetLastWin32Error();
            Console.Error.WriteLine($"StartServiceCtrlDispatcher failed: {err}");
            return false;
        }
        return _status.dwCurrentState == SERVICE_STOPPED && _status.dwWin32ExitCode == 0;
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _handlerDelegate = ControlHandler;
        _statusHandle = RegisterServiceCtrlHandlerEx(ServiceName, _handlerDelegate, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            Logger.Error($"RegisterServiceCtrlHandlerEx failed: {Marshal.GetLastWin32Error()}");
            return;
        }

        _status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = SERVICE_START_PENDING,
            dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_POWEREVENT,
            dwWaitHint = 10000
        };
        SetServiceStatus(_statusHandle, ref _status);

        try
        {
            Logger.Init(_baseDir);
            _engine = new DaemonEngine(_baseDir);
            _lidNotify = RegisterPowerSettingNotification(_statusHandle, ref GuidLidSwitch, DEVICE_NOTIFY_SERVICE_HANDLE);
            _acdcNotify = RegisterPowerSettingNotification(_statusHandle, ref GuidAcDcSource, DEVICE_NOTIFY_SERVICE_HANDLE);
            _suspendResumeDelegate = SuspendResumeCallback;
            var sub = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_suspendResumeDelegate),
                Context = IntPtr.Zero
            };
            uint srRes = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref sub, out _suspendResumeNotify);
            Logger.Info($"Power notifications registered: lid=0x{_lidNotify:X} acdc=0x{_acdcNotify:X} s0sr={srRes}/0x{_suspendResumeNotify:X}");

            _engine.Start();

            _status.dwCurrentState = SERVICE_RUNNING;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);

            _stopEvent.Wait();
        }
        catch (Exception ex)
        {
            _status.dwWin32ExitCode = 1064;
            Logger.Error($"ServiceMain exception: {ex.GetType().Name}");
        }
        finally
        {
            _status.dwCurrentState = SERVICE_STOP_PENDING;
            _status.dwControlsAccepted = 0;
            _status.dwWaitHint = 30000;
            SetServiceStatus(_statusHandle, ref _status);

            if (_lidNotify != IntPtr.Zero) UnregisterPowerSettingNotification(_lidNotify);
            if (_acdcNotify != IntPtr.Zero) UnregisterPowerSettingNotification(_acdcNotify);
            if (_suspendResumeNotify != IntPtr.Zero) PowerUnregisterSuspendResumeNotification(_suspendResumeNotify);
            _engine?.Dispose();

            Logger.Info(_status.dwWin32ExitCode == 0 ? "Service stopped cleanly." : "Service stopped after an error.");
            _status.dwWaitHint = 0;
            _status.dwCurrentState = SERVICE_STOPPED;
            SetServiceStatus(_statusHandle, ref _status);
        }
    }

    private static uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                Logger.Info($"Service control received: {(control == SERVICE_CONTROL_STOP ? "STOP" : "SHUTDOWN")}");
                _stopEvent.Set();
                return 0;

            case SERVICE_CONTROL_POWEREVENT:
                if (eventType == PBT_POWERSETTINGCHANGE && eventData != IntPtr.Zero)
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(eventData);
                    if (setting.DataLength != sizeof(int)) return 0;
                    int val = Marshal.ReadInt32(eventData, Marshal.SizeOf<POWERBROADCAST_SETTING>());
                    if (setting.PowerSetting == GuidLidSwitch && val is 0 or 1)
                        _engine?.OnLidChanged(val == 1);
                    else if (setting.PowerSetting == GuidAcDcSource && val is >= 0 and <= 2)
                        _engine?.OnPowerSourceChanged(val);
                }
                else if (eventType == PBT_APMSUSPEND)
                {
                    _engine?.OnSuspend();
                }
                else if (eventType == PBT_APMRESUMEAUTOMATIC || eventType == PBT_APMRESUMESUSPEND)
                {
                    _engine?.OnResume(eventType == PBT_APMRESUMEAUTOMATIC ? "APMRESUMEAUTOMATIC" : "APMRESUMESUSPEND");
                }
                return 0;
        }
        return 120;
    }

    private static uint SuspendResumeCallback(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PBT_APMSUSPEND)
            _engine?.OnSuspend();
        else if (type == PBT_APMRESUMEAUTOMATIC || type == PBT_APMRESUMESUSPEND)
            _engine?.OnResume(type == PBT_APMRESUMEAUTOMATIC ? "S0_APMRESUMEAUTOMATIC" : "S0_APMRESUMESUSPEND");
        return 0;
    }
}
