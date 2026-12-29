using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace RogxPowerDaemon;

internal static class Program
{
    private const string Name = ServiceHost.ServiceName;
    private const string DisplayName = "ROGX Power & AC Handover Daemon";
    private const int ServiceMissing = 1060;
    private static readonly string Root = AppContext.BaseDirectory;
    private static readonly string ConfigPath = Path.Combine(Root, "config.json");

    static int Main(string[] args)
    {
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        try
        {
            if (args.Length > (cmd == "preflight" ? 2 : 1)) return Usage();
            switch (cmd)
            {
                case "status":
                    uint state = ScmNative.GetServiceState(Name);
                    Console.WriteLine($"Service '{Name}': {(state == 4 ? "Running" : state == 1 ? "Stopped" : $"State({state})")}");
                    string path = Path.Combine(Root, "state.json");
                    if (File.Exists(path))
                    {
                        using var reader = new StreamReader(SnapshotFile.OpenRead(path));
                        Console.WriteLine(reader.ReadToEnd());
                    }
                    else Console.WriteLine("No state.json yet.");
                    return state == 0 ? 1 : 0;
                case "preflight":
                    string directory = args.Length == 2 ? Path.GetFullPath(args[1]) : Root;
                    return Preflight.Inspect(directory) ? 0 : 1;
                case "init-config":
                    if (File.Exists(ConfigPath)) return Fail("配置已存在，已保留原文件。");
                    DaemonConfig.LoadOrCreate(ConfigPath);
                    Console.WriteLine("已生成 config.json 示例。设置家庭网络并审核场景后再安装。");
                    return 0;
                case "apply-once":
                    return Fail("单次执行缺少开合盖通知和持续保护。请由 Windows 服务应用场景。");
                case "install":
                    return Preflight.Inspect(Root) ? Install() : 1;
                case "probe": case "--service": case "reclaim-ac": case "restore-ac": case "uninstall":
                    break;
                default: return Usage();
            }
            if (!Preflight.Administrator()) return Fail("此操作需要管理员权限。");
            if (cmd is not ("uninstall" or "restore-ac") && !Preflight.IsTarget)
                return Fail("设备不匹配。请使用 Pilot.exe --preview 浏览界面。");
            if (cmd == "--service") return ServiceHost.RunAsService(Root) ? 0 : 1;
            var cfg = DaemonConfig.Load(ConfigPath);
            if (cmd == "probe") return Probe(cfg);
            Logger.Init(Root);
            Logger.EchoConsole = true;
            if (cmd == "uninstall") return Uninstall(cfg);
            if (!cfg.ManageArmouryCrate) return Fail("配置中未接管奥创服务。");
            if (ScmNative.GetServiceState(Name) != ScmNative.SERVICE_STOPPED)
                return Fail("请先确认电源守护服务已停止，防止同时接管。");
            var manager = new ArmouryCrateManager();
            if (cmd == "restore-ac") return manager.RestoreAllAutomatic(cfg) ? 0 : 1;
            if (manager.ProbeUiState(cfg.AcActiveMinRunningThreads).Running) return Fail("请先关闭奥创界面。");
            return manager.ReclaimFromUser(cfg) ? 0 : 1;
        }
        catch (Win32Exception e) { return Fail($"{cmd} 调用失败 · Windows {e.NativeErrorCode}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or ArgumentException or System.Security.SecurityException or NotSupportedException)
        { return Fail($"{cmd} 未完成 · {e.GetType().Name}。请检查配置、文件和权限。"); }
    }

    private static int Fail(string reason)
    {
        Console.Error.WriteLine(reason);
        return 1;
    }

    private static int Usage()
    {
        Console.WriteLine("RogxPowerDaemon [status|preflight [directory]|init-config|probe|reclaim-ac|restore-ac|install|uninstall]");
        return 2;
    }

    private static int Probe(DaemonConfig cfg)
    {
        var (online, pct) = PowerNative.GetBatteryInfo();
        int? chg = AtkAcpi.DstsVal(AtkAcpi.IdChargerMode);
        int? temp = AtkAcpi.DstsVal(AtkAcpi.IdCpuTemp);
        int? cf = AtkAcpi.DstsVal(AtkAcpi.IdCpuFanRpm);
        int? gf = AtkAcpi.DstsVal(AtkAcpi.IdGpuFanRpm);
        int? tab = AtkAcpi.DstsVal(AtkAcpi.IdTabletMode);
        bool atHome = WifiNative.GetConnectedSsid() == cfg.HomeWifiSsid;
        var ac = new ArmouryCrateManager();
        var ui = ac.ProbeUiState(cfg.AcActiveMinRunningThreads);
        Console.WriteLine($"Online={online} Battery={pct}% ChargerMode={chg} Home={atHome} CpuTemp={temp}C Fans={cf}/{gf}(x100) TabletMode={tab}");
        Console.WriteLine($"ArmouryCrate UI: active={ui.Running} threads={ui.ActiveThreads}/{ui.TotalThreads} pid={ui.Pid}");
        foreach (var kv in ac.GetServiceStates(cfg)) Console.WriteLine($"  SVC {kv.Key}: {kv.Value}");
        if (ScmNative.GetServiceState(Name) == ScmNative.SERVICE_RUNNING)
        {
            using var stream = SnapshotFile.OpenRead(Path.Combine(Root, "state.json"));
            using var state = JsonDocument.Parse(stream);
            if (!state.RootElement.TryGetProperty("Telemetry", out var data)) return Fail("守护服务尚无 SMU 快照。");
            Console.WriteLine($"SMU snapshot: {data}");
        }
        else
        {
            using var smu = new SmuController(Root);
            Console.WriteLine($"SMU: {smu.ReadTelemetrySummary()}");
        }
        return 0;
    }

    private static string ServiceCommand => $"\"{Path.Combine(Root, Name + ".exe")}\" --service";
    private static bool OwnService()
    {
        var image = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + Name, "ImagePath", null) as string;
        return string.Equals(image?.Trim(), ServiceCommand, StringComparison.OrdinalIgnoreCase);
    }

    private static int Install()
    {
        if (!File.Exists(Path.Combine(Root, Name + ".exe"))) return Fail("请使用完整的 x64 发布目录。");
        IntPtr scm = ScmNative.OpenSCManager(null, null, ScmNative.SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        IntPtr service = IntPtr.Zero;
        try
        {
            service = ScmNative.OpenService(scm, Name, ScmNative.SERVICE_ALL_ACCESS);
            if (service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != ServiceMissing) throw new Win32Exception(error);
                service = ScmNative.CreateService(scm, Name, DisplayName, ScmNative.SERVICE_ALL_ACCESS,
                    ScmNative.SERVICE_WIN32_OWN_PROCESS, ScmNative.SERVICE_AUTO_START, ScmNative.SERVICE_ERROR_NORMAL,
                    ServiceCommand, null, IntPtr.Zero, null, "LocalSystem", null);
                if (service == IntPtr.Zero) throw new Win32Exception();
            }
            else
            {
                if (!OwnService()) return Fail("同名服务使用其他目录，请先核对服务路径。");
                if (!ScmNative.QueryServiceStatus(service, out var current)) throw new Win32Exception();
                if (current.dwCurrentState != ScmNative.SERVICE_STOPPED)
                    return Fail("服务正在运行或切换中。更新前请备份并停止当前服务。");
                if (!ScmNative.ChangeServiceConfig(service, ScmNative.SERVICE_NO_CHANGE, ScmNative.SERVICE_AUTO_START,
                    ScmNative.SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, DisplayName)) throw new Win32Exception();
            }
        }
        finally
        {
            if (service != IntPtr.Zero) ScmNative.CloseServiceHandle(service);
            ScmNative.CloseServiceHandle(scm);
        }
        if (!ScmNative.StartServiceByName(Name, 20)) return Fail("服务启动失败。请检查日志并恢复上个可用版本。");
        Console.WriteLine("Windows 服务已启动。请核对 state.json 的时间、场景和硬件回执。");
        return 0;
    }

    private static int Uninstall(DaemonConfig cfg)
    {
        Console.WriteLine("卸载将保留配置、学习数据和日志。");
        if (!OwnService()) return Fail("服务不存在或属于其他目录。");
        if (!ScmNative.StopServiceByName(Name, 15)) return Fail("未确认服务已停止。");
        if (cfg.ManageArmouryCrate && !new ArmouryCrateManager().RestoreAllAutomatic(cfg))
            return Fail("奥创恢复不完整，请核对服务状态后重试。");
        IntPtr scm = ScmNative.OpenSCManager(null, null, ScmNative.SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr service = ScmNative.OpenService(scm, Name, ScmNative.SERVICE_ALL_ACCESS);
            if (service == IntPtr.Zero) throw new Win32Exception();
            try { if (!ScmNative.DeleteService(service)) throw new Win32Exception(); }
            finally { ScmNative.CloseServiceHandle(service); }
        }
        finally { ScmNative.CloseServiceHandle(scm); }
        Console.WriteLine("Windows 已接受删除电源守护服务的请求。");
        return 0;
    }
}
