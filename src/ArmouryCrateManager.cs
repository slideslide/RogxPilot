using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

public static class ScmNative
{
    public const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    public const uint SERVICE_ALL_ACCESS = 0xF01FF;
    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_STOP = 0x0020;
    public const uint SERVICE_CHANGE_CONFIG = 0x0002;
    public const uint SERVICE_CONTROL_STOP = 0x00000001;
    public const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    public const uint SERVICE_AUTO_START = 0x00000002;
    public const uint SERVICE_DEMAND_START = 0x00000003;
    public const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    public const uint SERVICE_ERROR_NORMAL = 0x00000001;
    public const uint SERVICE_STOPPED = 1;
    public const uint SERVICE_RUNNING = 4;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenSCManager(string machineName, string databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenService(IntPtr hSCManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateService(
        IntPtr hSCManager, string serviceName, string displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl,
        string binaryPathName, string loadOrderGroup, IntPtr tagId,
        string dependencies, string serviceStartName, string password);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool StartService(IntPtr hService, int numServiceArgs, string[] serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig(
        IntPtr hService, uint serviceType, uint startType, uint errorControl,
        string binaryPathName, string loadOrderGroup, IntPtr tagId,
        string dependencies, string serviceStartName, string password, string displayName);

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    public static uint GetServiceState(string name)
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            IntPtr svc = OpenService(scm, name, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return 0;
            try
            {
                return QueryServiceStatus(svc, out var st) ? st.dwCurrentState : 0;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool SetStartType(string name, uint startType)
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenService(scm, name, SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero) return false;
            try
            {
                return ChangeServiceConfig(svc, SERVICE_NO_CHANGE, startType, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool StartServiceByName(string name, int timeoutSec = 20, CancellationToken stop = default)
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenService(scm, name, SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING)
                    return true;
                if (!StartService(svc, 0, null) && Marshal.GetLastWin32Error() != 1056) return false;
                long deadline = Environment.TickCount64 + 1000L * timeoutSec;
                while (Environment.TickCount64 < deadline)
                {
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_RUNNING)
                        return true;
                    if (stop.WaitHandle.WaitOne(250)) return false;
                }
                return false;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool StopServiceByName(string name, int timeoutSec = 15, CancellationToken stop = default)
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenService(scm, name, SERVICE_QUERY_STATUS | SERVICE_STOP);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_STOPPED)
                    return true;
                if (st.dwCurrentState != 3 && !ControlService(svc, SERVICE_CONTROL_STOP, out _) &&
                    Marshal.GetLastWin32Error() != 1062) return false;
                long deadline = Environment.TickCount64 + 1000L * timeoutSec;
                while (Environment.TickCount64 < deadline)
                {
                    if (QueryServiceStatus(svc, out st) && st.dwCurrentState == SERVICE_STOPPED)
                        return true;
                    if (stop.WaitHandle.WaitOne(250)) return false;
                }
                return false;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}

public sealed class ArmouryCrateManager
{
    public (bool Running, int ActiveThreads, int TotalThreads, int Pid) ProbeUiState(int minActiveThreads)
    {
        int bestActive = 0, bestTotal = 0, bestPid = 0;
        bool any = false;
        try
        {
            foreach (var proc in Process.GetProcessesByName("ArmouryCrate"))
            {
                using (proc)
                {
                    any = true;
                    int active = 0, total = 0;
                    try
                    {
                        foreach (ProcessThread th in proc.Threads)
                        {
                            total++;
                            bool isSuspended = th.ThreadState == System.Diagnostics.ThreadState.Wait
                                && th.WaitReason == ThreadWaitReason.Suspended;
                            if (!isSuspended) active++;
                        }
                    }
                    catch { }
                    if (active >= bestActive)
                    {
                        bestActive = active;
                        bestTotal = total;
                        bestPid = proc.Id;
                    }
                }
            }
        }
        catch { }
        return (any && bestActive >= minActiveThreads, bestActive, bestTotal, bestPid);
    }

    public void StartForUser(DaemonConfig cfg, CancellationToken stop)
    {
        Logger.Info("Armoury Crate UI active -> yielding control & starting AC services");
        foreach (var svc in cfg.ManagedAcServices.Reverse())
        {
            if (stop.IsCancellationRequested) return;
            bool ok = ScmNative.StartServiceByName(svc, 20, stop);
            Logger.Info($"  Start service '{svc}': {(ok ? "OK" : "TIMEOUT/ERR")}");
        }
    }

    public bool ReclaimFromUser(DaemonConfig cfg, bool setManual = true, CancellationToken stop = default)
    {
        Logger.Info("Reclaiming control from Armoury Crate...");
        bool ready = true;
        foreach (var svc in cfg.ManagedAcServices)
        {
            if (stop.IsCancellationRequested) return false;
            bool manual = !setManual || ScmNative.SetStartType(svc, ScmNative.SERVICE_DEMAND_START);
            bool stopped = ScmNative.StopServiceByName(svc, 15, stop);
            ready &= manual && stopped;
            Logger.Info($"  Stop service '{svc}': manual={manual} stopped={stopped}");
        }
        if (!ready)
        {
            Logger.Warn("Armoury Crate ownership uncertain. Deferring hardware control.");
            return false;
        }
        if (stop.IsCancellationRequested || ProbeUiState(cfg.AcActiveMinRunningThreads).Running) return false;
        if (cfg.KillSuspendedArmouryCrateUwp)
            KillProcesses(new[] { "ArmouryCrate" });
        KillProcesses(cfg.ManagedAcProcesses);
        return true;
    }

    public bool RestoreAllAutomatic(DaemonConfig cfg)
    {
        Logger.Info("Restoring Armoury Crate services to Automatic & starting...");
        bool ready = true;
        foreach (var svc in cfg.ManagedAcServices.Reverse())
        {
            bool automatic = ScmNative.SetStartType(svc, ScmNative.SERVICE_AUTO_START);
            bool running = ScmNative.StartServiceByName(svc, 20);
            ready &= automatic && running;
            Logger.Info($"  Restore '{svc}': automatic={automatic} running={running}");
        }
        return ready;
    }

    private static void KillProcesses(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(3000);
                            Logger.Info($"  Killed process '{name}' (PID {p.Id})");
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"  Kill '{name}' (PID {p.Id}) failed: {ex.Message}");
                        }
                    }
                }
            }
            catch { }
        }
    }

    public Dictionary<string, string> GetServiceStates(DaemonConfig cfg)
    {
        var dict = new Dictionary<string, string>();
        foreach (var svc in cfg.ManagedAcServices)
        {
            uint st = ScmNative.GetServiceState(svc);
            dict[svc] = st switch
            {
                1 => "Stopped",
                2 => "StartPending",
                3 => "StopPending",
                4 => "Running",
                _ => $"Unknown({st})"
            };
        }
        return dict;
    }
}
