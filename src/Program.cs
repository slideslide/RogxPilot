using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

internal static class Program
{
    static int Main(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        Logger.Init(baseDir);
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "status";

        if (cmd == "--service")
        {
            ServiceHost.RunAsService(baseDir);
            return 0;
        }

        Logger.EchoConsole = true;
        var cfg = DaemonConfig.LoadOrCreate(Path.Combine(baseDir, "config.json"));

        switch (cmd)
        {
            case "status":
            {
                string statePath = Path.Combine(baseDir, "state.json");
                uint svcState = ScmNative.GetServiceState(ServiceHost.ServiceName);
                Console.WriteLine($"Service '{ServiceHost.ServiceName}': {(svcState == 4 ? "Running" : svcState == 1 ? "Stopped" : $"State({svcState})")}");
                if (File.Exists(statePath))
                    Console.WriteLine(File.ReadAllText(statePath));
                else
                    Console.WriteLine("No state.json yet.");
                return 0;
            }
            case "probe":
            {
                var (online, pct) = PowerNative.GetBatteryInfo();
                int? chg = AtkAcpi.DstsVal(AtkAcpi.IdChargerMode);
                int? temp = AtkAcpi.DstsVal(AtkAcpi.IdCpuTemp);
                int? cf = AtkAcpi.DstsVal(AtkAcpi.IdCpuFanRpm);
                int? gf = AtkAcpi.DstsVal(AtkAcpi.IdGpuFanRpm);
                int? tab = AtkAcpi.DstsVal(AtkAcpi.IdTabletMode);
                string ssid = WifiNative.GetConnectedSsid();
                var ac = new ArmouryCrateManager();
                var ui = ac.ProbeUiState(cfg.AcActiveMinRunningThreads);
                Console.WriteLine($"Online={online} Battery={pct}% ChargerMode={chg} WiFi='{ssid}' CpuTemp={temp}C Fans={cf}/{gf}(x100) TabletMode={tab}");
                Console.WriteLine($"ArmouryCrate UI: active={ui.Running} threads={ui.ActiveThreads}/{ui.TotalThreads} pid={ui.Pid}");
                foreach (var kv in ac.GetServiceStates(cfg))
                    Console.WriteLine($"  SVC {kv.Key}: {kv.Value}");
                using var smu = new SmuController(baseDir);
                Console.WriteLine($"SMU: {smu.ReadTelemetrySummary()}");
                return 0;
            }
            case "apply-once":
            {
                using var eng = new DaemonEngine(baseDir);
                eng.Tick();
                return 0;
            }
            case "reclaim-ac":
            {
                new ArmouryCrateManager().ReclaimFromUser(cfg, setManual: true);
                return 0;
            }
            case "restore-ac":
            {
                new ArmouryCrateManager().RestoreAllAutomatic(cfg);
                return 0;
            }
            case "install":
            {
                string exePath = Environment.ProcessPath!;
                string binPath = $"\"{exePath}\" --service";
                IntPtr scm = ScmNative.OpenSCManager(null, null, ScmNative.SC_MANAGER_ALL_ACCESS);
                if (scm == IntPtr.Zero) { Console.WriteLine($"OpenSCManager failed: {Marshal.GetLastWin32Error()}"); return 1; }
                try
                {
                    IntPtr existing = ScmNative.OpenService(scm, ServiceHost.ServiceName, ScmNative.SERVICE_ALL_ACCESS);
                    if (existing != IntPtr.Zero)
                    {
                        ScmNative.ChangeServiceConfig(existing, ScmNative.SERVICE_WIN32_OWN_PROCESS, ScmNative.SERVICE_AUTO_START, ScmNative.SERVICE_ERROR_NORMAL, binPath, null, IntPtr.Zero, null, "LocalSystem", "", "ROGX Power & AC Handover Daemon");
                        ScmNative.CloseServiceHandle(existing);
                        Console.WriteLine("Updated existing service.");
                    }
                    else
                    {
                        IntPtr created = ScmNative.CreateService(scm, ServiceHost.ServiceName, "ROGX Power & AC Handover Daemon",
                            ScmNative.SERVICE_ALL_ACCESS, ScmNative.SERVICE_WIN32_OWN_PROCESS, ScmNative.SERVICE_AUTO_START, ScmNative.SERVICE_ERROR_NORMAL,
                            binPath, null, IntPtr.Zero, null, "LocalSystem", "");
                        if (created == IntPtr.Zero) { Console.WriteLine($"CreateService failed: {Marshal.GetLastWin32Error()}"); return 1; }
                        ScmNative.CloseServiceHandle(created);
                        Console.WriteLine("Created service RogxPowerDaemon.");
                    }
                }
                finally { ScmNative.CloseServiceHandle(scm); }
                bool started = ScmNative.StartServiceByName(ServiceHost.ServiceName, 20);
                Console.WriteLine($"Start RogxPowerDaemon: {(started ? "OK" : "FAILED")}");
                return started ? 0 : 1;
            }
            case "uninstall":
            {
                ScmNative.StopServiceByName(ServiceHost.ServiceName, 15);
                IntPtr scm = ScmNative.OpenSCManager(null, null, ScmNative.SC_MANAGER_ALL_ACCESS);
                if (scm != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr svc = ScmNative.OpenService(scm, ServiceHost.ServiceName, ScmNative.SERVICE_ALL_ACCESS);
                        if (svc != IntPtr.Zero)
                        {
                            ScmNative.DeleteService(svc);
                            ScmNative.CloseServiceHandle(svc);
                            Console.WriteLine("Deleted service RogxPowerDaemon.");
                        }
                    }
                    finally { ScmNative.CloseServiceHandle(scm); }
                }
                new ArmouryCrateManager().RestoreAllAutomatic(cfg);
                return 0;
            }
            default:
                Console.WriteLine("Usage: RogxPowerDaemon [status|probe|apply-once|reclaim-ac|restore-ac|install|uninstall]");
                return 2;
        }
    }
}
