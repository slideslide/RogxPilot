using System.Text.Json;

namespace RogxPowerDaemon;

internal static class LocalReport
{
    private static readonly System.Reflection.Assembly Client = typeof(LocalReport).Assembly;
    internal static string VersionText => Client.GetName().Version?.ToString(3) ?? "未知";
    internal static string Service => Version.TryParse(PilotState.Get("Version"), out var v) ? v.ToString() : "版本待确认";
    internal static string Probe => Version.TryParse(PilotState.Get("Diagnostics.ProbeVersion"), out var v) ? v.ToString() : "版本待确认";
    private static Guid? Build(string name) => Guid.TryParse(PilotState.Get("Diagnostics." + name), out var id) ? id : null;
    private static string? VersionField(string name) => Version.TryParse(PilotState.Get("Diagnostics." + name), out var version) ? version.ToString() : null;
    private static string Display(string version, Guid? build, string? runtime) =>
        version + (runtime == null ? "" : " · .NET " + runtime) + (build is Guid id ? " · " + id.ToString("N")[..8] : "");
    internal static string ClientDetails => Display(VersionText, Client.ManifestModule.ModuleVersionId, Environment.Version.ToString());
    internal static string ServiceDetails => Display(Service, Build("ServiceBuild"), VersionField("Runtime"));
    internal static string ProbeDetails => Display(Probe, Build("ProbeBuild"), VersionField("ProbeRuntime"));
    internal static string HardwareDetails => VersionField("HardwareVersion") is string v ? $"ZenStates {v} · ATKACPI" : "等待硬件版本";
    internal static string Protocol => !Readings.Connected ? "待确认" : PilotClient.Legacy ? "兼容模式" :
        PilotState.GetInt("Protocol", -1) == 2 ? "第 2 版" : "不兼容 · 只读";

    // Whitelist numeric values and known enums. Neither the full snapshot nor free-form logs belong in an export.
    internal static byte[] Create()
    {
        var (slow, fast) = Readings.FirmwareLimits;
        var report = new
        {
            Schema = 1, Preview = PilotState.PreviewMode, Channel = PilotState.PreviewMode ? "simulation" : "validation",
            GeneratedUtc = DateTimeOffset.UtcNow,
            Client = VersionText, ClientBuild = Client.ManifestModule.ModuleVersionId, ClientRuntime = Environment.Version.ToString(),
            Service, ServiceBuild = Build("ServiceBuild"), ServiceRuntime = VersionField("Runtime"), Protocol,
            Probe, ProbeBuild = Build("ProbeBuild"), ProbeRuntime = VersionField("ProbeRuntime"),
            HardwareVersion = VersionField("HardwareVersion"),
            Connected = Readings.Connected, LastSampleUtc = PilotState.LastGoodSampleUtc, Revision = Readings.Value("Revision"),
            Supply = Readings.Supply, ChargePercent = Readings.Battery, DischargeW = Readings.Watts,
            CoreW = Readings.Value("Sensors.CoreWatts"), FastPptW = Readings.Value("Sensors.PackageWatts"),
            SlowLimitW = slow, FastLimitW = fast,
            Cc6Percent = Readings.Value("Sensors.Cc6"), GfxTempC = Readings.Value("Sensors.GfxTempC"),
            TctlC = Readings.Value("Sensors.Temp"), TableRevision = Readings.Value("Sensors.TableRevision"),
            ComputePercent = Readings.Value("ComputeBusyPercent"), VideoPercent = Readings.Value("VideoBusyPercent"),
            ThermalHold = PilotState.GetBool("Diagnostics.ThermalHold"), Tier = Readings.Tier(PilotState.Get("LoadTier")),
            Co = Readings.CoStatus, Ppt = Readings.PptStatus,
            LocationSource = PilotState.Get("LocationSource", "") switch
            {
                "manual_home" or "manual_away" or "config_home" or "config_away" or "ethernet" or "wifi" or "away" => PilotState.Get("LocationSource"),
                _ => ""
            },
            HomeSsidCount = Readings.Value("HomeSsidCount"),
            Trend = Readings.History(Readings.Node("History")).TakeLast(60).ToArray()
        };
        return JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions { WriteIndented = true });
    }

    internal static string WriteReport(string folder, byte[] bytes)
    {
        if (bytes.Length > 65536) throw new InvalidDataException();
        Directory.CreateDirectory(folder);
        var target = Enumerable.Range(1, 5).Select(i => Path.Combine(folder, $"pilot-diagnostics-{i}.json"))
            .MinBy(File.GetLastWriteTimeUtc)!;
        string temporary = Path.Combine(folder, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, true);
            return Path.GetFileName(target);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static void Save()
    {
        if (PilotState.PreviewMode) { PilotState.Notify("预览模式 · 仅演示导出内容"); return; }
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon", "Reports");
            string file = WriteReport(folder, Create());
            PilotState.Notify("已保存在本机 · " + file);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        { PilotState.Notify("无法保存诊断，请检查文件占用、存储空间和目录权限", true); }
    }
}
