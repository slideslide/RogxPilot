using Microsoft.Win32;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace RogxPowerDaemon;

internal static class Preflight
{
    internal static bool IsTarget => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        SmuController.SupportedProcessor && string.Equals(Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS",
            "BaseBoardProduct", null) as string, "GZ302EA", StringComparison.OrdinalIgnoreCase);

    internal static bool Administrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Inspect package metadata only. Do not initialize ZenStates, change settings or create files.
    public static bool Inspect(string directory)
    {
        bool target = IsTarget;
        bool admin = Administrator();
        bool atk = target && AtkAcpi.DstsVal(AtkAcpi.IdChargerMode).HasValue;
        bool pawn = ScmNative.GetServiceState("PawnIO") == ScmNative.SERVICE_RUNNING;
        bool configured = false, validOptions = false, assigned = false, frames = false;
        int homeSsidCount = 0;
        string locationMode = "wifi";
        bool homeOnEthernet = false;
        string zen = null;
        var issues = new List<string>();
        void InspectFile(string name, Action read)
        {
            try { read(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
                or InvalidDataException or BadImageFormatException or System.Security.SecurityException)
            { issues.Add(name + " / " + e.GetType().Name); }
        }
        string data = Path.Combine(directory, "PilotData");
        InspectFile("config", () =>
        {
            var cfg = DaemonConfig.Load(Path.Combine(directory, "config.json"));
            configured = cfg.HasLocationConfig;
            homeSsidCount = cfg.GetConfiguredHomeSsids().Length;
            locationMode = cfg.HomeLocationMode;
            homeOnEthernet = cfg.HomeOnEthernet;
        });
        InspectFile("options", () =>
        {
            string file = Path.Combine(data, "options.json");
            if (File.Exists(file))
                (JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(file)) ?? throw new InvalidDataException()).Validate();
            validOptions = true;
        });
        InspectFile("operator", () => assigned = new SecurityIdentifier(File.ReadAllText(Path.Combine(data, "operator.sid")).Trim()).IsAccountSid());
        InspectFile("ZenStates", () => zen = AssemblyName.GetAssemblyName(Path.Combine(directory, "ZenStates-Core.dll")).Version?.ToString());
        InspectFile("PresentMon", () => frames = LiveFrames.Installed(directory));
        bool ready = target && admin && atk && pawn && zen != null && configured && assigned && validOptions;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            TargetGz302Ea = target, Windows = Environment.OSVersion.Version.ToString(),
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(), Runtime = Environment.Version.ToString(),
            Administrator = admin, AtkAcpi = atk, PawnIoRunning = pawn, ZenStates = zen, PresentMonOptional = frames,
            ConfigReady = configured, OperatorAssigned = assigned, OptionsValid = validOptions, ReadyToInstall = ready,
            HomeLocationMode = locationMode, HomeSsidCount = homeSsidCount, HomeOnEthernet = homeOnEthernet, Issues = issues
        }));
        return ready;
    }
}
