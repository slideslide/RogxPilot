using System.Text.Json;

namespace RogxPowerDaemon;

public sealed class DaemonConfig
{
    public string HomeWifiSsid { get; set; } = "YOUR_HOME_SSID";
    public int PollIntervalSeconds { get; set; } = 2;
    public int AwayLidClosedSleepSeconds { get; set; } = 30;
    public int WakeGraceSeconds { get; set; } = 30;
    public int AcIdleCloseSeconds { get; set; } = 45;
    public int AcActiveMinRunningThreads { get; set; } = 5;
    public int? AwayAcBatteryLimit { get; set; } = 100; // null = keep existing (80%); 100 = raise to 100% away+AC, 80% at home
    public bool DryRunSleep { get; set; } = false;
    public bool EnableCo { get; set; } = false;
    public bool AdaptiveBattery { get; set; } = true;
    public int BatteryBrightnessCap { get; set; } = 45;
    public int[] OpenCoreOffsets { get; set; } = Array.Empty<int>();
    public bool ManageArmouryCrate { get; set; } = true;
    public bool KillSuspendedArmouryCrateUwp { get; set; } = true;
    public string[] ManagedAcServices { get; set; } = new[]
    {
        "GameSDK Service",
        "LightingService",
        "ROG Live Service",
        "ArmouryCrateService"
    };
    public string[] ManagedAcProcesses { get; set; } = new[]
    {
        "ArmouryCrate.UserSessionHelper",
        "ArmourySocketServer",
        "ArmouryHtmlDebugServer",
        "asus_framework",
        "ArmourySwAgent",
        "AacAmbientLighting"
    };
    public Dictionary<string, ScenarioProfile> Scenarios { get; set; } = BuildDefaultScenarios();

    public static Dictionary<string, ScenarioProfile> BuildDefaultScenarios() => new(StringComparer.OrdinalIgnoreCase)
    {
        // 1. Home + AC + Lid Closed: quiet with decent performance, no sleep
        ["Home_AC_Closed"] = new()
        {
            Label = "在家/原装供电/合盖待机(安静+保性能/不睡)",
            PerfMode = 2, SplW = 35, SpptW = 45, FpptW = 55, CoAll = -30,
            PowerSchemeGuid = "64a64f24-65b9-4b56-befd-5ec1eaced9b3", // Silent
            OverlayGuid = "00000000-0000-0000-0000-000000000000",     // Balanced
            BoostMode = 1, Epp = 50, LidAction = 0, StandbyIdleSec = 0
        },
        ["Home_PD_Closed"] = new()
        {
            Label = "在家/PD供电/合盖待机(安静+保性能/不睡)",
            PerfMode = 2, SplW = 30, SpptW = 38, FpptW = 45, CoAll = -30,
            PowerSchemeGuid = "ee2528d8-0c7d-4ae0-b9c5-45cce8177a45", // PD Silent
            OverlayGuid = "00000000-0000-0000-0000-000000000000",
            BoostMode = 1, Epp = 55, LidAction = 0, StandbyIdleSec = 0
        },
        // 2. Home + AC + Lid Open: maximum performance
        ["Home_AC_Open"] = new()
        {
            Label = "在家/原装供电/开盖使用(全血释放)",
            PerfMode = 1, SplW = 93, SpptW = 93, FpptW = 93, CoAll = -30,
            PowerSchemeGuid = "6fecc5ae-f350-48a5-b669-b472cb895ccf", // Turbo
            OverlayGuid = "ded574b5-45a0-4f42-8737-46345c09c238",     // Best Performance
            BoostMode = 2, Epp = 0, LidAction = 0, StandbyIdleSec = 0
        },
        ["Home_PD_Open"] = new()
        {
            Label = "在家/PD供电/开盖使用(PD高能释放)",
            PerfMode = 0, SplW = 55, SpptW = 65, FpptW = 75, CoAll = -30,
            PowerSchemeGuid = "62346f4c-22a8-45c0-adf0-24a1cb9f2739", // PD Turbo
            OverlayGuid = "ded574b5-45a0-4f42-8737-46345c09c238",
            BoostMode = 2, Epp = 15, LidAction = 0, StandbyIdleSec = 0
        },
        // 3. Home + Battery + Lid Closed: ultra power saving, NO SLEEP
        ["Home_BAT_Closed"] = new()
        {
            Label = "在家/离电/合盖待机(极致省电/不休眠)",
            PerfMode = 2, SplW = 12, SpptW = 15, FpptW = 18, CoAll = -25,
            PowerSchemeGuid = "47b0cf35-657d-4da7-853b-5e02f467ba42", // 后台静默模式
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",     // Best Power Efficiency
            BoostMode = 0, Epp = 100, LidAction = 0, StandbyIdleSec = 0
        },
        // 4. Home + Battery + Lid Open: power saving with decent performance
        ["Home_BAT_Open"] = new()
        {
            Label = "在家/离电/开盖使用(省电+不错性能)",
            PerfMode = 2, SplW = 28, SpptW = 35, FpptW = 45, CoAll = -30,
            PowerSchemeGuid = "64a64f24-65b9-4b56-befd-5ec1eaced9b3", // Silent
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",
            BoostMode = 3, Epp = 70, LidAction = 0, StandbyIdleSec = 600
        },
        // 5. Away + AC/PD + Lid Closed: max charge efficiency -> S0 sleep after grace
        ["Away_AC_Closed"] = new()
        {
            Label = "在外/原装供电/合盖(最高充电效率/S0睡眠)",
            PerfMode = 2, SplW = 15, SpptW = 18, FpptW = 22, CoAll = -25,
            PowerSchemeGuid = "47b0cf35-657d-4da7-853b-5e02f467ba42",
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",
            BoostMode = 0, Epp = 100, LidAction = 1, StandbyIdleSec = 0
        },
        ["Away_PD_Closed"] = new()
        {
            Label = "在外/PD供电/合盖(最高充电效率/S0睡眠)",
            PerfMode = 2, SplW = 15, SpptW = 18, FpptW = 22, CoAll = -25,
            PowerSchemeGuid = "47b0cf35-657d-4da7-853b-5e02f467ba42",
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",
            BoostMode = 0, Epp = 100, LidAction = 1, StandbyIdleSec = 0
        },
        // 6. Away + AC/PD + Lid Open: charging headroom + solid performance
        ["Away_AC_Open"] = new()
        {
            Label = "在外/原装供电/开盖使用(兼顾快充+高性能)",
            PerfMode = 0, SplW = 65, SpptW = 75, FpptW = 85, CoAll = -30,
            PowerSchemeGuid = "27fa6203-3987-4dcc-918d-748559d549ec", // Performance
            OverlayGuid = "00000000-0000-0000-0000-000000000000",
            BoostMode = 2, Epp = 25, LidAction = 1, StandbyIdleSec = 0
        },
        ["Away_PD_Open"] = new()
        {
            Label = "在外/PD供电/开盖使用(保充电速率+较多性能)",
            PerfMode = 2, SplW = 35, SpptW = 42, FpptW = 50, CoAll = -30,
            PowerSchemeGuid = "db6638c8-3605-4d77-aa4d-df84a49947ac", // PD Performance
            OverlayGuid = "00000000-0000-0000-0000-000000000000",
            BoostMode = 3, Epp = 60, LidAction = 1, StandbyIdleSec = 0
        },
        // 7. Away + Battery + Lid Closed: anti-bag-cook S0 sleep after 30s
        ["Away_BAT_Closed"] = new()
        {
            Label = "在外/离电/合盖(防焖包30s后S0睡眠)",
            PerfMode = 2, SplW = 12, SpptW = 15, FpptW = 18, CoAll = -25,
            PowerSchemeGuid = "47b0cf35-657d-4da7-853b-5e02f467ba42",
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",
            BoostMode = 0, Epp = 100, LidAction = 1, StandbyIdleSec = 120
        },
        // 8. Away + Battery + Lid Open: balanced power saving & performance
        ["Away_BAT_Open"] = new()
        {
            Label = "在外/离电/开盖使用(省电与性能均衡)",
            PerfMode = 2, SplW = 22, SpptW = 28, FpptW = 35, CoAll = -30,
            PowerSchemeGuid = "64a64f24-65b9-4b56-befd-5ec1eaced9b3",
            OverlayGuid = "961cc777-2547-4f9d-8174-7d86181b8a7a",
            BoostMode = 3, Epp = 80, LidAction = 1, StandbyIdleSec = 300
        }
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static DaemonConfig Load(string path)
    {
        var cfg = JsonSerializer.Deserialize<DaemonConfig>(File.ReadAllText(path), JsonOpts)
            ?? throw new InvalidDataException("配置为空");
        if (cfg.Scenarios == null || cfg.Scenarios.Count == 0) throw new InvalidDataException("缺少场景");
        // Older configurations use the AC profile when the corresponding PD entry is absent.
        foreach (string key in BuildDefaultScenarios().Keys)
        {
            if (!cfg.Scenarios.TryGetValue(key, out var profile) && key.Contains("_PD_")) continue;
            if (profile == null) throw new InvalidDataException($"缺少场景 · {key}");
            if (profile.PerfMode is < 0 or > 2 || profile.Epp is < 0 or > 100 ||
                profile.LidAction is < 0 or > 1 || profile.StandbyIdleSec < 0 || profile.BoostMode is < 0 or > 6 ||
                profile.SplW is < 10 or > 93 || profile.SpptW is < 10 or > 93 || profile.FpptW is < 10 or > 93 ||
                profile.CoAll is < -40 or > 0 || !Guid.TryParse(profile.PowerSchemeGuid, out _) ||
                !Guid.TryParse(profile.OverlayGuid, out _)) throw new InvalidDataException($"场景配置有误 · {key}");
        }
        if (cfg.OpenCoreOffsets is { Length: > 0 } offsets && (offsets.Length != 16 || offsets.Any(n => n is < -35 or > 0)))
            throw new InvalidDataException("逐核配置有误");
        if (cfg.ManagedAcServices == null || cfg.ManagedAcProcesses == null || cfg.ManagedAcServices.Any(string.IsNullOrWhiteSpace)
            || cfg.ManagedAcProcesses.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("接管配置有误");
        if (cfg.AwayLidClosedSleepSeconds < 0 || cfg.AcIdleCloseSeconds < 0 || cfg.WakeGraceSeconds < 0)
            throw new InvalidDataException("等待时间有误");
        return cfg;
    }

    public static DaemonConfig LoadOrCreate(string path)
    {
        if (File.Exists(path)) return Load(path);
        var defaults = new DaemonConfig();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // A concurrent creator keeps ownership. Never overwrite a damaged or newly created profile.
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, defaults, JsonOpts);
        return defaults;
    }
    public static void Save(string path, DaemonConfig cfg)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        if (File.Exists(path))
            File.Replace(tmp, path, path + ".bak");
        else
            File.Move(tmp, path);
    }
}

public sealed class ScenarioProfile
{
    public ScenarioProfile Copy() => (ScenarioProfile)MemberwiseClone();
    public string Label { get; set; } = "";
    public int PerfMode { get; set; } = 2; // 0=Balanced, 1=Turbo, 2=Silent
    public int SplW { get; set; } = 35;    // 0x001200A3
    public int SpptW { get; set; } = 45;   // 0x001200A0
    public int FpptW { get; set; } = 55;   // 0x001200C1
    public int CoAll { get; set; } = -30;  // MP1 0x4C, clamped [-40, 0]
    public string PowerSchemeGuid { get; set; } = "64a64f24-65b9-4b56-befd-5ec1eaced9b3";
    public string OverlayGuid { get; set; } = "00000000-0000-0000-0000-000000000000";
    public int BoostMode { get; set; } = 2; // 0=Disabled, 1=Enabled, 2=Aggressive, 3=EfficientEnabled
    public int Epp { get; set; } = 50;      // 0..100
    public int LidAction { get; set; } = 0; // 0=DoNothing, 1=Sleep
    public int StandbyIdleSec { get; set; } = 0;
}

public static class Logger
{
    private static readonly object LockObj = new();
    private static string _logPath = Path.Combine(AppContext.BaseDirectory, "logs", "daemon.log");
    public static bool EchoConsole { get; set; } = false;

    public static void Init(string baseDir)
    {
        _logPath = Path.Combine(baseDir, "logs", "daemon.log");
        Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);

    private static void Write(string level, string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}";
        if (EchoConsole) Console.WriteLine(line);
        lock (LockObj)
        {
            try
            {
                var fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                {
                    string bak = _logPath + ".old";
                    if (File.Exists(bak)) File.Delete(bak);
                    File.Move(_logPath, bak);
                }
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch { }
        }
    }
}
