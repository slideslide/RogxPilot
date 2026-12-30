using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace RogxPowerDaemon;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool preview = args.Contains("--preview", StringComparer.OrdinalIgnoreCase);
        string previewWindow = args.FirstOrDefault(x => x is "quick" or "center" or "widget" or "networks") ?? "quick";
        if (preview) PilotState.InitializePreview();
        if (args.Length >= 2 && args[0] == "--selftest")
        {
            if (Process.GetCurrentProcess().SessionId != 0 && !PilotState.PreviewMode) return 2;
            Directory.CreateDirectory(args[1]);
            if (preview && args.Length >= 4 && int.TryParse(args[3], out var scale) && scale is 100 or 125 or 150 or 175 or 200)
            {
                using var basis = new Form();
                UiScale.PreviewFactor = scale * 96f / (100 * basis.DeviceDpi);
            }
            PilotState.RefreshSync();
            var layouts = new List<object>();
            bool validLayout = true;
            foreach (var mode in new[] { "widget", "center", "quick" })
            {
                using Form form = mode == "widget" ? new WidgetForm() : new CenterForm(mode == "quick");
                if (form is WidgetForm widget)
                {
                    _ = widget.Handle;
                    widget.ToggleClickThrough();
                    widget.ToggleClickThrough();
                    using (var current = widget.Render(true)) current.Save(Path.Combine(args[1], "current.png"));
                    var original = PilotState.Data;
                    if (!preview) PilotState.Demo(342, 78);
                    foreach (string layout in new[] { "标准", "极简", "详细", "光弦" })
                    {
                        DesktopStyle.SelectTheme(layout == "光弦" ? OrbitTheme.Silk : OrbitTheme.Eclipse);
                        widget.SetLayout(layout == "光弦" ? "标准" : layout);
                        using var display = widget.Render(true);
                        display.Save(Path.Combine(args[1], layout + ".png"));
                    }
                    widget.SetLayout("详细");
                    DesktopStyle.SelectTheme(OrbitTheme.Eclipse);
                    widget.AccessibilityObject.GetChild(3)!.DoDefaultAction();
                    using (var expanded = widget.Render(true)) expanded.Save(Path.Combine(args[1], "expanded.png"));
                    widget.AccessibilityObject.GetChild(3)!.DoDefaultAction();
                    PilotState.Demo(42, 12);
                    DesktopStyle.SelectTheme(OrbitTheme.Eclipse);
                    widget.SetLayout("极简");
                    using (var low = widget.Render(true)) low.Save(Path.Combine(args[1], "low.png"));
                    PilotState.Restore(original);
                    continue;
                }
                if (preview) ((CenterForm)form).SimulateScale(UiScale.PreviewFactor);
                using var bmp = Snapshot(form);
                bmp.Save(Path.Combine(args[1], mode + ".png"));
                var tabs = (CenterForm)form;
                var target = tabs.InitialClientSize;
                var maximum = SystemInformation.MaxWindowTrackSize - (form.Size - form.ClientSize);
                int width = Math.Min(UiScale.Units(form, target.Width), maximum.Width);
                int height = Math.Min(UiScale.Units(form, target.Height), maximum.Height);
                bool fits = Math.Abs(form.ClientSize.Width - width) <= 2 && Math.Abs(form.ClientSize.Height - height) <= 2;
                validLayout &= fits;
                layouts.Add(new { mode, form.DeviceDpi, UiScale.PreviewFactor, form.ClientSize.Width, form.ClientSize.Height,
                    ExpectedWidth = width, ExpectedHeight = height, Fits = fits });
                for (int i = 1; i < tabs.TabCount; i++)
                {
                    tabs.SelectPage(i);
                    using var panel = Snapshot(form);
                    panel.Save(Path.Combine(args[1], mode + i + ".png"));
                }
            }
            File.WriteAllBytes(Path.Combine(args[1], "layout.json"), JsonSerializer.SerializeToUtf8Bytes(layouts));
            return validLayout ? 0 : 3;
        }
        if (args.Length == 3 && args[0] == "--benchmark" && int.TryParse(args[2], out int seconds) && seconds is > 0 and <= 600)
        {
            using Form form = args[1] == "widget" ? new WidgetForm() : new CenterForm();
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                PilotState.RefreshSync();
                using var image = form is WidgetForm w ? w.Render(true) : Snapshot(form);
                Thread.Sleep(args[1] == "widget" ? 8000 : 1000);
            }
            return 0;
        }
        string mutexName = preview ? @"Local\RogxPilot.Preview.Tray" : @"Local\RogxPilot.Tray";
        using var mutex = new Mutex(true, mutexName, out var created);
        if (created)
        {
            var initial = preview ? previewWindow : args.Contains("--widget") ? "widget" : null;
            Application.Run(new TrayApp(args.SequenceEqual(new[] { "--compare" }), initial, args.Contains("--through")));
        }
        return 0;
    }

    private static Bitmap Snapshot(Form form)
    {
        // Render directly into a bitmap, including during non-interactive SSH checks.
        if (!form.Visible && (Process.GetCurrentProcess().SessionId == 0 || PilotState.PreviewMode))
        {
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-20000, -20000);
            form.Opacity = 0;
            form.Show();
        }
        Application.DoEvents();
        form.PerformLayout();
        var client = new Bitmap(form.ClientSize.Width, form.ClientSize.Height);
        using var full = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(full, new Rectangle(Point.Empty, full.Size));
        Point origin = form.PointToScreen(Point.Empty);
        using var g = Graphics.FromImage(client);
        g.DrawImageUnscaled(full, form.Left - origin.X, form.Top - origin.Y);
        return client;
    }
}

internal static class PilotState
{
    internal const string PathName = "C:/ProgramData/RogxPowerDaemon/state.json";
    private static bool _preview;
    public static DateTimeOffset? LastGoodSampleUtc { get; private set; }
    internal static readonly UndoHistory Undo = new();
    internal static readonly DecisionTrail Trail = new();
    private static bool _sending;
    public static bool Sending => _sending;
    public static string Notice { get; private set; } = "";
    public static bool Error { get; private set; }
    private static int _noticeId;
    public static void Notify(string message, bool error = false)
    {
        ++_noticeId;
        Error = error;
        Notice = message;
        Changed?.Invoke();
        if (message.Length > 0 && !_sending) _ = ClearNotice(_noticeId);
    }

    private static async Task ClearNotice(int id)
    {
        await Task.Delay(4000);
        if (id == _noticeId) Notify("");
    }
    private static string _snapshotStatus = "等待守护进程快照";
    public static bool PreviewMode => _preview;
    public static string SnapshotStatus => _snapshotStatus;
    public static JsonObject Data { get; private set; } = new();
    internal static void Demo(int minutes, int battery) => Data = new JsonObject
    {
        ["MinutesLeft"] = minutes, ["PowerSource"] = "BAT", ["BatteryPercent"] = battery,
        ["Energy"] = new JsonObject { ["Watts"] = 9.6, ["SampledUtc"] = DateTime.UtcNow.ToString("O") }, ["Options"] = new JsonObject { ["Bias"] = 0 }
    };
    internal static void Restore(JsonObject data) => Data = data;
    private static readonly string[] PreviewBase = { "Orbit Studio" };
    internal static NetworkDirectory PreviewNetworks()
    {
        var options = Data["Options"]?.Deserialize<PilotOptions>() ?? new();
        string ssid = Get("WifiSsid", "");
        return new(true, Guid.Parse(Get("InstanceId")), GetInt("ConfigRevision"), GetInt("NetworkRevision"),
            options.HomeNetworks(PreviewBase), PilotOptions.ValidSsid(ssid) ? new[] { ssid } : Array.Empty<string>(),
            PreviewBase.Intersect(options.ExcludedHomeSsids).ToArray(), PilotOptions.MaxExtraNetworks - options.ExtraHomeSsids.Count);
    }

    public static void InitializePreview()
    {
        _preview = true;
        _read = DateTime.MinValue;
        Data = JsonNode.Parse("""
        {
          "UpdatedAt": "2026-12-28T15:00:00Z",
          "PowerSource": "BAT",
          "BatteryPercent": 78,
          "MinutesLeft": 342,
          "LidOpen": true,
          "ActiveScenario": "Home_BAT_Open",
          "ActiveScenarioLabel": "家中 · 离电 · 开盖",
          "NetworkRevision": 1,
          "WifiSsid": "Orbit 5G",
          "IsHomeWifi": true,
          "LocationSource": "wifi",
          "HomeSsidCount": 2,
          "HasEthernet": false,
          "ConnectedWifiTrusted": true,
          "Decision": "交互响应 · 离电稳定",
          "Category": "office",
          "OwnerMode": "DaemonOwned",
          "ProfileAccepted": true,
          "LoadTier": "Light",
          "AppliedPpt": "15/22/32W",
          "TargetEpp": 82,
          "AppliedCo": "逐核",
          "AppliedCoStatus": "MP1_ACCEPTED_16_NO_READBACK",
          "InputKind": "input",
          "IdleMs": 1200,
          "AppId": "0123456789abcdef0123456789abcdef",
          "GpuBusyPercent": 3.2,
          "ComputeBusyPercent": 0,
          "VideoBusyPercent": 0,
          "CpuTempC": 42,
          "CpuFanRpm100": 18,
          "GpuFanRpm100": 19,
          "WakeSource": "activity",
          "LastAction": "Applied Home_BAT_Open Light",
          "TabletMode": 0,
          "Telemetry": "SMU 0x64020C · 样本有效",
          "PollMs": 5000,
          "Options": {
            "Bias": 0, "Mode": "auto", "Enabled": true,
            "ManualTier": "Work", "TargetMinutes": 360,
            "ChargeLimit": 80, "RefreshHz": 60, "TargetFps": 60,
            "AdaptiveFrames": false, "EcoBackground": false,
            "Learn": false, "LearnMode": "adaptive", "TaskSeries": 1, "PausedApps": [], "ObserveFrames": false,
            "SoftPlacement": false, "LocationMode": "auto", "ExtraHomeSsids": ["Orbit 5G"], "SceneBiases": {}
          },
          "Energy": { "Watts": 8.4, "RemainingWh": 50.3, "FullWh": 64.2, "ChargeWatts": 0 },
          "Sensors": {
            "Source": "ZenStates.PowerTable", "Quality": "valid", "Units": { "SlowLimitW": "W", "FastLimitW": "W" },
            "SlowLimitW": 15, "FastLimitW": 22, "CoreWatts": 0.6, "PackageWatts": 5.0, "Temp": 41.3, "GfxMHz": 600
          },
          "Diagnostics": {
            "Frames": { "Available": false, "Reason": "按需采集关闭" },
            "Learning": { "Completions": 4, "Windows": 0, "CurrentSamples": 2, "LowerSamples": 2,
              "Eligible": false, "Measuring": false, "StorageAvailable": true },
            "TaskStatus": "上次任务 Light · 0.121 Wh · 51.4 秒",
            "Efficiency": null,
            "BackgroundCritical": false,
            "Fullscreen": false,
            "ThermalHold": false,
            "ChargeLimit": 80, "ChargeTarget": 80, "ChargeStatus": "accepted",
            "Blocked": false,
            "Endurance": { "MinutesLeft": 342, "Save": false, "ThermalGuard": false }
          }
        }
        """) as JsonObject ?? new();
        var now = DateTimeOffset.UtcNow;
        Data["Version"] = "3.1.3";
        Data["Protocol"] = 2;
        Data["InstanceId"] = Guid.NewGuid().ToString("D");
        Data["ConfigRevision"] = 0L;
        Undo.Clear();
        var history = new JsonArray();
        double[] powers = { 7.6, 7.8, 8.4, 8.1, 7.5, 7.2, 7.4, 8.8, 12.1, 14.9, 14.2, 11.7, 9.2,
            8.7, 8.3, 8.2, 9.3, 10.1, 10.3, 9.8, 9.4, 8.8, 8.2, 7.8, 7.6, 7.9, 8.2, 8.4 };
        for (int i = 0; i < powers.Length; i++)
        {
            int ago = powers.Length - i - 1;
            history.Add(new JsonObject { ["SampledUtc"] = now.AddSeconds(-10 * ago).ToString("O"), ["Watts"] = powers[i],
                ["RemainingWh"] = 50.3 + ago * .025, ["FullWh"] = 64.2 });
        }
        Data["History"] = history;
        var profiles = new JsonObject();
        foreach (string place in new[] { "Home", "Away" })
        {
            profiles[place + "_BAT_Open"] = new JsonObject { ["Dynamic"] = true };
            foreach (var (mode, sustained, slow, fast, epp) in new[]
            {
                ("AC_Open", 93, 93, 93, 0), ("AC_Closed", 35, 45, 55, 50), ("PD_Open", 55, 65, 75, 30),
                ("PD_Closed", 30, 38, 45, 55), ("BAT_Closed", 12, 15, 18, 90)
            })
                profiles[place + "_" + mode] = JsonSerializer.SerializeToNode(new { Dynamic = false, SplW = sustained,
                    SpptW = slow, FpptW = fast, Epp = epp });
        }
        Data["Diagnostics"]!["SceneProfiles"] = profiles;
        var cores = Enumerable.Range(0, 16);
        Data["AppliedCoreOffsets"] = JsonSerializer.SerializeToNode(cores.Select(i => i is 0 or 5 ? -30 : i < 8 ? -32 : -33));
        var sensors = Data["Sensors"]!.AsObject();
        sensors["GpuQuality"] = "unverified";
        sensors["SocQuality"] = "unverified";
        sensors["GpuReason"] = "ambiguous_mapping";
        sensors["SocReason"] = "no_verified_domain";
        sensors["Cc6"] = 91.5;
        sensors["CoreCc6"] = JsonSerializer.SerializeToNode(cores.Select(i => 89.5 + i % 5));
        sensors["CorePower"] = JsonSerializer.SerializeToNode(cores.Select(i => .03 + i * .001));
        sensors["SampledUtc"] = now.ToString("O");
        Data["Energy"]!["SampledUtc"] = now.ToString("O");
        Data["UpdatedAt"] = now.ToString("O");
        LastGoodSampleUtc = now;
        _snapshotStatus = "本机预览 · 合成数据";
        Trail.Clear();
        Trail.Observe();
        Changed?.Invoke();
    }
    public static event Action? Changed;
    internal static void RefreshAppearance() => Changed?.Invoke();
    private static DateTime _read;
    public static void RefreshSync()
    {
        if (_preview) return;
        RefreshFile(PathName, DateTimeOffset.UtcNow);
    }

    // Return false only for transient sharing violations so the subscriber can retry once.
    internal static bool RefreshFile(string path, DateTimeOffset nowUtc, bool notified = false)
    {
        try
        {
            var modified = File.GetLastWriteTimeUtc(path);
            if (!notified && modified == _read && Data.Count != 0)
            {
                CheckCached(nowUtc);
                return true;
            }
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonNode.Parse(stream) is not JsonObject data)
            {
                SetUnavailable(SnapshotAgeState.Invalid);
                return true;
            }
            var check = SnapshotFreshness.Check(data["UpdatedAt"]?.ToString(), nowUtc);
            if (check.State != SnapshotAgeState.Fresh)
            {
                SetUnavailable(check.State);
                return true;
            }
            if (Guid.TryParse(data["InstanceId"]?.ToString(), out var incoming) &&
                Guid.TryParse(Get("InstanceId"), out var current) && incoming == current &&
                long.TryParse(data["Revision"]?.ToString(), out var revision) &&
                long.TryParse(Get("Revision"), out var previous) && revision <= previous)
            {
                CheckCached(nowUtc);
                return true;
            }
            ExpireSources(data, nowUtc);
            Data = data;
            _read = modified;
            LastGoodSampleUtc = check.UpdatedAtUtc;
            SetStatus("守护进程在线");
            Trail.Observe();
            Changed?.Invoke();
        }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
        {
            // A sharing or lock violation during replacement does not extend the previous sample's lifetime.
            _read = DateTime.MinValue;
            if (Data.Count != 0) CheckCached(nowUtc);
            else SetUnavailable(SnapshotAgeState.Invalid, "快照暂时无法读取");
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            SetUnavailable(SnapshotAgeState.Missing);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            SetUnavailable(SnapshotAgeState.Invalid, e switch
            {
                UnauthorizedAccessException => "快照访问受限",
                IOException => "快照暂时无法读取",
                _ => "快照格式无效"
            });
        }
        return true;
    }

    private static void CheckCached(DateTimeOffset now)
    {
        var age = SnapshotFreshness.Check(Get("UpdatedAt", ""), now);
        if (age.State != SnapshotAgeState.Fresh) SetUnavailable(age.State);
        else if (ExpireSources(Data, now)) Changed?.Invoke();
    }

    private static bool ExpireSources(JsonObject data, DateTimeOffset now)
    {
        bool changed = false;
        foreach (string key in new[] { "Energy", "Sensors" })
        {
            if (data[key] is not JsonNode node) continue;
            var age = SnapshotFreshness.CheckSource(node as JsonObject, now, Environment.TickCount64);
            if (age == SnapshotAgeState.Fresh) continue;
            data[key + "State"] = age.ToString();
            data.Remove(key);
            changed = true;
        }
        if (data["Energy"] == null || data["PowerSource"]?.ToString() != "BAT")
        {
            data.Remove("MinutesLeft");
            if (data["Diagnostics"] is JsonObject diagnostics) diagnostics.Remove("Endurance");
        }
        return changed;
    }

    private static void SetUnavailable(SnapshotAgeState state, string? message = null)
    {
        bool changed = Data.Count > 0;
        Undo.Clear();
        Data = new();
        _read = DateTime.MinValue;
        changed |= SetStatus(message ?? state switch
        {
            SnapshotAgeState.Missing => "等待守护进程快照",
            SnapshotAgeState.Future => "快照时间超前",
            SnapshotAgeState.Stale => "快照已过期",
            _ => "快照时间无效"
        });
        if (changed)
        {
            Trail.Disconnect(DateTimeOffset.Now);
            Changed?.Invoke();
        }
    }
    private static bool SetStatus(string status)
    {
        if (string.Equals(_snapshotStatus, status, StringComparison.Ordinal)) return false;
        _snapshotStatus = status;
        return true;
    }

    public static string Get(string path, string fallback = "—")
    {
        JsonNode? n = Data;
        foreach (var p in path.Split('.')) n = n is JsonObject o ? o[p] : null;
        return n?.ToString() is { Length: > 0 } s ? s : fallback;
    }

    public static int GetInt(string path, int fallback = 0) => int.TryParse(Get(path), out var n) ? n : fallback;
    public static bool GetBool(string path, bool fallback = false) => bool.TryParse(Get(path), out var b) ? b : fallback;

    public static Task<string?> Send(object patch) => Save(patch, null);

    internal static async Task<string?> RestoreSetting(SettingUndo saved)
    {
        RefreshSync();
        if (!ReferenceEquals(Undo.Get(saved.Scene), saved))
        {
            Notify("设置已变化，请重新核对", true);
            return Notice;
        }
        return await Save(saved.Before, saved);
    }

    private static async Task<string?> Save(object patch, SettingUndo? restoring)
    {
        if (_sending) return "正在等待上一项设置";
        if (!Readings.Connected)
        {
            Notify("请等待守护服务重新连接", true);
            return Notice;
        }
        var request = Guid.NewGuid();
        Guid.TryParse(Get("InstanceId"), out var instance);
        long.TryParse(Get("ConfigRevision"), out var previous);
        var fields = JsonSerializer.SerializeToElement(patch);
        var candidate = restoring == null && GetInt("Protocol") == 2
            ? SettingUndo.Capture(fields, Data["Options"] as JsonObject) : null;
        _sending = true;
        Notify("正在保存…");
        SettingResult result;
        try
        {
            result = _preview ? new(ApplyPreviewPatch(fields), "已应用到预览") : await PilotClient.Send(fields, request);
            if (result.Error == null)
            {
                if (_preview && GetInt("Protocol") == 2)
                {
                    Data["UpdatedAt"] = DateTimeOffset.UtcNow.ToString("O");
                    Data["ConfigRevision"] = previous + 1;
                    Data["LastCommand"] = JsonSerializer.SerializeToNode(new
                    {
                        InstanceId = instance, RequestId = request, ConfigRevision = previous + 1,
                        Ok = true, Status = "accepted", Fields = fields.EnumerateObject().Select(p => p.Name)
                    });
                }
                RefreshSync();
                Undo.Confirm(instance, request, previous, candidate, restoring);
                if (_preview) Trail.Observe();
            }
        }
        finally { _sending = false; }
        Notify(result.Error ?? result.Notice ?? "已受理", result.Error != null);
        return result.Error;
    }
    private static string? ApplyPreviewPatch(JsonElement change)
    {
        try
        {
            if (change.TryGetProperty("ResetPerCore", out _)) return "本机预览不执行硬件回退";
            if (change.TryGetProperty("ClearChart", out _))
            {
                Data["History"] = new JsonArray();
                return null;
            }
            if (Data["Diagnostics"] is not JsonObject diagnostics || diagnostics["Learning"] is not JsonObject learning)
                return "当前预览缺少必要数据";
            if (change.TryGetProperty("ForgetApp", out var app))
            {
                if (app.GetString() != Get("AppId")) return "当前应用已切换";
                foreach (string key in new[] { "Completions", "Windows", "CurrentSamples", "LowerSamples" }) learning[key] = 0;
                learning["Measuring"] = false;
                diagnostics["TaskStatus"] = "学习记录已清除";
                return null;
            }
            if (change.TryGetProperty("Task", out var task))
            {
                bool active = GetBool("Diagnostics.Learning.Measuring");
                string? command = task.GetString();
                if (command == "start" ? active || !GetBool("Diagnostics.Learning.Eligible") : !active) return Readings.TaskHint;
                learning["Measuring"] = command == "start";
                if (command == "complete") learning["Completions"] = GetInt("Diagnostics.Learning.Completions") + 1;
                diagnostics["TaskStatus"] = command switch { "start" => "计量中", "complete" => "已模拟完成一次任务", _ => "已取消" };
                return null;
            }
            var options = (Data["Options"]?.Deserialize<PilotOptions>() ?? new()).Merge(change, PreviewBase);
            Data["Options"] = JsonSerializer.SerializeToNode(options);
            if (change.TryGetProperty("ChargeLimit", out _))
            {
                int limit = options.ChargeLimit == 0 ? 80 : options.ChargeLimit;
                diagnostics["ChargeTarget"] = limit;
                diagnostics["ChargeLimit"] = Readings.External ? limit : null;
                diagnostics["ChargeStatus"] = Readings.External ? "accepted" : "pending";
            }
            if (change.TryGetProperty("LocationMode", out _) || change.TryGetProperty("HomeWifiSsid", out _))
            {
                string ssid = Get("WifiSsid", "");
                string[] bound = options.HomeNetworks(PreviewBase);
                bool trusted = bound.Contains(ssid, StringComparer.Ordinal);
                Data["ConnectedWifiTrusted"] = trusted;
                Data["HomeSsidCount"] = bound.Length;
                var (home, source) = options.LocationMode switch
                {
                    "home" => (true, "manual_home"),
                    "away" => (false, "manual_away"),
                    _ => trusted ? (true, "wifi") : (false, "away")
                };
                Data["IsHomeWifi"] = home;
                Data["LocationSource"] = source;
                Data["ActiveScenario"] = (home ? "Home" : "Away") + "_" + Get("PowerSource") + (GetBool("LidOpen") ? "_Open" : "_Closed");
            }
            Data["Category"] = options.Corrections.GetValueOrDefault(Get("AppId"), "office");
            bool allowed = options.Learn && options.Mode == "manual" && options.Enabled && options.LearnMode != "frozen" &&
                !Readings.AppPaused && Readings.BatteryMode && GetBool("LidOpen") && Readings.Battery > 20 &&
                !GetBool("Diagnostics.ThermalHold") && !GetBool("Diagnostics.BackgroundCritical") && Readings.BoostEnd == null;
            learning["Eligible"] = allowed;
            if (!allowed && GetBool("Diagnostics.Learning.Measuring"))
            {
                learning["Measuring"] = false;
                diagnostics["TaskStatus"] = "条件已改变，样本作废";
            }
            Data["UpdatedAt"] = DateTimeOffset.UtcNow.ToString("O");
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException)
        { return "设置超出允许范围"; }
    }
}

internal static class Style
{
    public static readonly Color Bg = Color.Black, Card = Color.FromArgb(9, 10, 12),
        Fg = Color.FromArgb(232, 233, 236), Dim = Color.FromArgb(161, 166, 176), Amber = Color.FromArgb(238, 187, 133);
    public static Label Label(string s, int size = 10, bool bold = false, Color? color = null) => new()
    {
        Text = s, AutoSize = true, ForeColor = color ?? Fg,
        Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(5, 7, 5, 7)
    };
    public static Button Button(string s, Action click)
    {
        var b = new ActionButton
        {
            Text = s, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(9, 8, 9, 8), Margin = new Padding(3), MinimumSize = new Size(54, 44)
        };
        b.Click += (_, _) => click();
        return b;
    }
    public static FlowLayoutPanel Row() => new() { AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, 3, 0, 6) };
    public static async void Send(object patch)
    {
        await PilotState.Send(patch);
    }
}

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer = new();
    private CenterForm? _quick, _center;
    private WidgetForm? _widget;
    private bool _locked;
    private readonly DisplayEvents _display = new();
    private SnapshotSubscription? _changes;
    private readonly WindowsFormsSynchronizationContext _ui = new();
    private bool _closing;

    public TrayApp(bool compare, string? previewWindow = null, bool through = false)
    {
        DesktopStyle.Load(PilotState.PreviewMode || !Environment.UserInteractive ? null :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon", "widget.json"));
        var menu = Eclipse.Menu();
        var glyphImages = new List<Bitmap>();
        menu.Disposed += (_, _) => { foreach (var image in glyphImages) image.Dispose(); };
        ToolStripMenuItem Entry(OrbitGlyph glyph, string caption, EventHandler action)
        {
            var image = new Bitmap(48, 48);
            using (var graphics = Graphics.FromImage(image))
                OrbitArt.Draw(graphics, glyph, new RectangleF(3, 3, 42, 42), Style.Dim);
            glyphImages.Add(image);
            return new ToolStripMenuItem(caption, image, action);
        }
        _icon = new NotifyIcon
        {
            Text = PilotState.PreviewMode ? "ROGX Pilot · 本机预览" : "ROGX Pilot",
            Icon = TrayIcon(), Visible = !PilotState.PreviewMode || previewWindow != null, ContextMenuStrip = menu
        };
        menu.Items.Add(Entry(OrbitGlyph.Sliders, "快捷控制", (_, _) => Open(true)));
        menu.Items.Add(Entry(OrbitGlyph.Home, "控制中心", (_, _) => Open(false)));
        menu.Items.Add(Entry(OrbitGlyph.Wifi, "家庭网络", (_, _) =>
        {
            Open(false);
            GetPanel(false).ShowHomeNetworks();
        }));
        menu.Items.Add(new ToolStripSeparator());
        var widgetEntry = Entry(OrbitGlyph.Moon, "显示桌面组件", (_, _) => ToggleWidget());
        var passEntry = Entry(OrbitGlyph.Eye, "启用鼠标穿透", (_, _) => _widget?.ToggleClickThrough());
        var layouts = Entry(OrbitGlyph.Grid, "组件布局", (_, _) => { });
        foreach (string name in WidgetForm.Layouts)
            layouts.DropDownItems.Add(name, null, (_, _) => ShowWidget().SetLayout(name));
        var themes = DesktopStyle.ThemeMenu(Entry(OrbitGlyph.Sun, "主题", (_, _) => { }));
        menu.Items.AddRange(new ToolStripItem[] { themes, widgetEntry, passEntry, layouts, new ToolStripSeparator() });
        menu.Opening += (_, _) =>
        {
            bool shown = Visible(_widget);
            widgetEntry.Text = shown ? "隐藏桌面组件" : "显示桌面组件";
            passEntry.Enabled = shown;
            passEntry.Text = _widget?.Through == true ? "恢复鼠标操作" : "启用鼠标穿透";
            foreach (ToolStripMenuItem entry in layouts.DropDownItems) entry.Checked = entry.Text == _widget?.LayoutName;
        };
        var tasks = Entry(OrbitGlyph.Chart, "计量同一应用的重复任务", (_, _) => { });
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Play, "开始 · 离电，开启学习，固定手动档", (_, _) => Style.Send(new { Task = "start" })));
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Check, "完成一次 · 至少 30 秒", (_, _) => Style.Send(new { Task = "complete" })));
        tasks.DropDownItems.Add(Entry(OrbitGlyph.Cancel, "放弃样本", (_, _) => Style.Send(new { Task = "cancel" })));
        var status = tasks.DropDownItems.Add("状态");
        status.Enabled = false;
        tasks.DropDown.Opening += (_, _) =>
        {
            PilotState.RefreshSync();
            bool ready = PilotClient.Writable && !PilotState.Sending;
            bool measuring = PilotState.GetBool("Diagnostics.Learning.Measuring");
            bool eligible = PilotState.GetBool("Diagnostics.Learning.Eligible");
            tasks.DropDownItems[0].Enabled = ready && (PilotClient.Legacy || eligible && !measuring);
            tasks.DropDownItems[1].Enabled = tasks.DropDownItems[2].Enabled = ready && (PilotClient.Legacy || measuring);
            status.Text = PilotState.Notice.Length > 0 ? PilotState.Notice :
                PilotClient.Legacy || eligible || measuring ? Readings.TaskStatus : Readings.TaskHint;
        };
        menu.Items.Add(tasks);
        menu.Items.Add(Entry(OrbitGlyph.Power, "退出界面 · 服务继续运行", (_, _) => ExitThread()));
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Open(true); };
        _timer.Tick += (_, _) =>
        {
            bool panel = CanDraw(_quick) || CanDraw(_center);
            bool widget = CanDraw(_widget);
            WatchPanel(panel);
            if (!panel && !widget)
            {
                if (Visible(_quick) || Visible(_center) || Visible(_widget)) _timer.Interval = 8000;
                else _timer.Stop();
                return;
            }
            int interval = panel ? 1000 : 8000;
            if (_timer.Interval != interval) _timer.Interval = interval;
            PilotState.RefreshSync();
            if (widget) _widget!.RefreshData();
        };
        _display.Changed += UpdateTimer;
        SystemEvents.SessionSwitch += SessionChanged;
        if (compare) Application.Idle += BeginComparison;
        if (previewWindow != null)
        {
            if (previewWindow == "widget")
            {
                ToggleWidget();
                if (through) _widget?.ToggleClickThrough();
            }
            else
            {
                Open(previewWindow == "quick");
                if (previewWindow == "networks") GetPanel(false).ShowHomeNetworks();
            }
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    internal static Icon TrayIcon()
    {
        using var bitmap = new Bitmap(32,32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.FillEllipse(Brushes.Black,0,0,32,32);
        DrawMark(graphics, bitmap.Width);
        var handle = bitmap.GetHicon();
        try { using var icon = Icon.FromHandle(handle); return (Icon)icon.Clone(); }
        finally { DestroyIcon(handle); }
    }

    internal static void DrawMark(Graphics graphics, int size)
    {
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.ScaleTransform(size / 32f, size / 32f);
        foreach (int x in new[] { 3, 11 })
            graphics.FillPolygon(Brushes.White, new Point[] { new(x, 23), new(x + 10, 8), new(x + 15, 8), new(x + 5, 23) });
        graphics.FillPolygon(Brushes.White, new Point[] { new(20, 23), new(24, 17), new(28, 23) });
    }

    private async void BeginComparison(object? sender, EventArgs args)
    {
        Application.Idle -= BeginComparison;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(folder);
        using var proc = Process.GetCurrentProcess();
        var rows = new List<object>();
        try
        {
            foreach (string mode in new[] { "tray", "compact", "expanded", "compact", "tray", "expanded", "tray" })
            {
                PilotState.RefreshSync();
                if (PilotState.Get("PowerSource") != "BAT" || _locked || !_display.Lit || Visible(_center) || Visible(_quick)) break;
                if (mode == "tray") _widget?.Hide();
                else
                {
                    if (_widget == null)
                    {
                        _widget = new WidgetForm(() => Open(false));
                        _widget.ToggleClickThrough();
                    }
                    _widget.SetLayout(mode == "compact" ? "极简" : "标准");
                    _widget.Show();
                    using var shot = _widget.Render(true);
                    shot.Save(Path.Combine(folder, mode + ".png"));
                }
                UpdateTimer();
                await Task.Delay(8000);
                proc.Refresh();
                double cpu = proc.TotalProcessorTime.TotalMilliseconds;
                var start = DateTime.Now;
                int paints = _widget?.Paints ?? 0;
                await Task.Delay(32000);
                proc.Refresh();
                rows.Add(new { mode, start, end = DateTime.Now, cpuMs = proc.TotalProcessorTime.TotalMilliseconds-cpu,
                    renders = (_widget?.Paints ?? 0)-paints, visible = CanDraw(_widget), mb = proc.WorkingSet64/1048576.0 });
                File.WriteAllText(Path.Combine(folder,"comparison.json"),JsonSerializer.Serialize(rows));
            }
        }
        finally { ExitThread(); }
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)) return;
        _ui.Post(_ =>
        {
            if (_closing) return;
            _locked = e.Reason == SessionSwitchReason.SessionLock;
            UpdateTimer();
        }, null);
    }
    private void WindowClosed(object? sender, FormClosedEventArgs args)
    {
        // WinForms can still report Visible during FormClosed. Drop the reference before deciding to poll.
        if (ReferenceEquals(sender, _quick)) _quick = null;
        if (ReferenceEquals(sender, _center)) _center = null;
        if (ReferenceEquals(sender, _widget)) _widget = null;
        UpdateTimer();
    }

    private CenterForm GetPanel(bool quick)
    {
        ref var panel = ref (quick ? ref _quick : ref _center);
        if (panel == null || panel.IsDisposed)
        {
            panel = new CenterForm(quick);
            panel.FormClosed += WindowClosed;
            panel.Resize += (_, _) => UpdateTimer();
            panel.VisibleChanged += (_, _) => UpdateTimer();
            panel.Activated += (_, _) => PilotState.RefreshSync();
        }
        return panel;
    }

    private void Open(bool quick)
    {
        PilotState.RefreshSync();
        var panel = GetPanel(quick);
        if (panel.WindowState == FormWindowState.Minimized) panel.WindowState = FormWindowState.Normal;
        panel.Show();
        if (!PilotState.PreviewMode) panel.Activate();
        UpdateTimer();
    }

    private WidgetForm ShowWidget()
    {
        if (_widget == null || _widget.IsDisposed)
        {
            _widget = new WidgetForm(() => Open(false), remember: true)
            {
                CanRefresh = () => !_locked && _display.Lit && CanDraw(_widget)
            };
            _widget.FormClosed += WindowClosed;
        }
        if (!_widget.Visible)
        {
            PilotState.RefreshSync();
            _widget.Show();
            UpdateTimer();
        }
        return _widget;
    }

    private void ToggleWidget()
    {
        if (!Visible(_widget)) ShowWidget();
        else
        {
            _widget!.Hide();
            UpdateTimer();
        }
    }
    // Listen only while a panel can draw. Timed checks cover missing files, expiry and dropped events.
    private void WatchPanel(bool enable)
    {
        if (PilotState.PreviewMode) return;
        if (!enable || _closing)
        {
            _changes?.Dispose();
            _changes = null;
            return;
        }
        if (_changes != null) return;
        try
        {
            _changes = new SnapshotSubscription(PilotState.PathName, _ui, () =>
            {
                if (!_closing && !_locked && _display.Lit && (CanDraw(_quick) || CanDraw(_center)))
                    return PilotState.RefreshFile(PilotState.PathName, DateTimeOffset.UtcNow, notified: true);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        { WatchPanel(false); }
    }

    private void UpdateTimer()
    {
        _timer.Stop();
        WatchPanel(!_locked && _display.Lit && (CanDraw(_quick) || CanDraw(_center)));
        if (_closing || _locked || !_display.Lit) return;
        if (Visible(_quick) || Visible(_center)) _timer.Interval = 1000;
        else if (Visible(_widget)) _timer.Interval = 8000;
        else return;
        _timer.Start();
    }

    private static bool Visible(Form? form) => form is { Visible:true, IsDisposed:false } && form.WindowState != FormWindowState.Minimized;
    private static bool CanDraw(Form? f)
    {
        if (!Visible(f)) return false;
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == f!.Handle || !GetWindowRect(h, out var r)) return true;
        var name = new StringBuilder(64);
        GetClassName(h, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW") return true;
        return !Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).Contains(f.Bounds);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,StringBuilder name,int max);
    protected override void ExitThreadCore()
    {
        _closing = true;
        WatchPanel(false);
        SystemEvents.SessionSwitch -= SessionChanged;
        _quick?.Close();
        _center?.Close();
        _widget?.Close();
        _timer.Dispose();
        _ui.Dispose();
        _display.Dispose();
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Icon?.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }
}

internal sealed class DisplayEvents : NativeWindow, IDisposable
{
    private readonly IntPtr _token;
    public bool Lit { get; private set; } = true;
    public event Action? Changed;
    public DisplayEvents()
    {
        CreateHandle(new CreateParams { Caption = "ROGX Pilot Power Events" });
        var display = new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
        _token = RegisterPowerSettingNotification(Handle, ref display, 0);
    }
    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x218 && message.WParam == (IntPtr)0x8013 && message.LParam != IntPtr.Zero)
        {
            Lit = Marshal.ReadInt32(message.LParam, 20) != 0;
            Changed?.Invoke();
        }
        base.WndProc(ref message);
    }
    public void Dispose()
    {
        if (_token != IntPtr.Zero) UnregisterPowerSettingNotification(_token);
        DestroyHandle();
    }
    [DllImport("user32.dll")] private static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid setting, uint flags);
    [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(IntPtr token);
}
