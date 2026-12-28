using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
public static async Task Main()
{
const string statePath = @"C:\ProgramData\RogxPowerDaemon\state.json";
var previousKey = "";
var previousLaunchKey = "";
var previousInput = uint.MaxValue;
long criticalChecked = 0;
bool critical = false;
var previousCpu = new Dictionary<int, TimeSpan>();
long lastStateCheck = 0;
RefreshRequest? refresh = null;
DisplayMode? batteryMode = null;
DisplayMode? onlineMode = null;
using var qos = new BackgroundQoS();

while (true)
{
    using var pipe = CreatePipe();
    try { await pipe.WaitForConnectionAsync(); }
    catch (IOException) { continue; }

    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
    while (pipe.IsConnected)
    {
        var now = Environment.TickCount64;
        if (now - lastStateCheck >= 1000)
        {
            refresh = ReadRefreshRequest(statePath);
            lastStateCheck = now;
        }
        uint idle = GetIdleMilliseconds();
        IntPtr window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out uint pidValue);
        int pid = pidValue <= int.MaxValue ? (int)pidValue : 0;
        string executable = GetExecutable(pid);
        string appId = HashApp(executable);
        string category = GetCategory(executable);
        string key = $"{pid}:{appId}";
        bool launched = key != previousKey && previousKey.Length > 0 && key != previousLaunchKey && pid > 0 && IsRecentProcess(pid);
        if (launched) previousLaunchKey = key;
        bool inputChanged = previousInput != uint.MaxValue && idle < previousInput;
        bool foregroundChanged = key != previousKey;
        string kind = inputChanged || idle < 1200 ? "input" : foregroundChanged ? "foreground" : "idle";
        if (now - criticalChecked >= 10000)
        {
            critical = HasCriticalWork(previousCpu);
            criticalChecked = now;
        }
        previousInput = idle;
        previousKey = key;
        var message = new ProbeMessage(now, idle, kind, appId, category, pid, launched,
            IsFullscreen(window), critical);
        ApplyRefresh(refresh, out batteryMode, out onlineMode);
        qos.Update(refresh?.EcoBackground == true, refresh?.Fresh == true, refresh?.Online == true,
            refresh?.Open == true, refresh?.Owned == true, pid);
        try { await writer.WriteLineAsync(JsonSerializer.Serialize(message)); }
        catch (IOException) { break; }
        await Task.Delay(idle < 1200 ? 200 : 1000);
    }
}
}

static uint GetIdleMilliseconds()
{
    var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
    if (!GetLastInputInfo(ref info)) return 0;
    return unchecked((uint)Environment.TickCount - info.Time);
}

static string GetExecutable(int pid)
{
    if (pid <= 0) return "";
    try { using var process = Process.GetProcessById(pid); return process.MainModule?.FileName ?? process.ProcessName; }
    catch { return ""; }
}

static string HashApp(string executable)
{
    if (string.IsNullOrWhiteSpace(executable)) return "";
    byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant()));
    return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
}

static string GetCategory(string executable)
{
    string name = Path.GetFileNameWithoutExtension(executable).ToLowerInvariant();
    if (Has(name, "game", "valorant", "cs2", "eldenring", "minecraft", "witcher3", "steam", "epicgameslauncher")) return "game";
    if (Has(name, "vlc", "mpv", "wmplayer", "movies", "potplayer", "netflix")) return "video";
    if (Has(name, "chrome", "msedge", "firefox", "brave", "opera", "vivaldi")) return "browser";
    if (Has(name, "code", "devenv", "rider64", "idea64", "pycharm64", "windowsterminal", "pwsh", "powershell", "wsl")) return "development";
    if (Has(name, "mstsc", "anydesk", "parsec", "rustdesk", "teamviewer", "moonlight", "sunshine")) return "remote";
    if (Has(name, "winword", "excel", "powerpnt", "outlook", "onenote", "libreoffice")) return "office";
    return string.IsNullOrEmpty(name) ? "unknown" : "other";
}

static bool Has(string value, params string[] choices) => choices.Any(value.Contains);

static bool IsRecentProcess(int pid)
{
    try { using var process = Process.GetProcessById(pid); return (DateTime.Now - process.StartTime).TotalSeconds < 8; }
    catch { return false; }
}

static bool HasCriticalWork(Dictionary<int, TimeSpan> previousCpu)
{
    string[] critical = { "ssh", "sshd", "tailscale", "wireguard", "openvpn", "zerotier", "code",
        "devenv", "pwsh", "powershell", "wsl", "mstsc", "anydesk", "parsec", "rustdesk", "sunshine" };
    var seen = new HashSet<int>();
    foreach (var process in Process.GetProcesses())
    {
        try
        {
            seen.Add(process.Id);
            if (critical.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
            {
                TimeSpan current = process.TotalProcessorTime;
                TimeSpan previous = previousCpu.GetValueOrDefault(process.Id);
                previousCpu[process.Id] = current;
                if ((current - previous).TotalMilliseconds >= 30) return true;
            }
        }
        catch { }
        finally { process.Dispose(); }
    }
    foreach (int pid in previousCpu.Keys.Where(pid => !seen.Contains(pid)).ToArray()) previousCpu.Remove(pid);
    return false;
}

static bool IsFullscreen(IntPtr window)
{
    if (window == IntPtr.Zero || !GetWindowRect(window, out var rect)) return false;
    IntPtr monitor = MonitorFromWindow(window, 2);
    var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
    return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) && rect.Left <= info.Monitor.Left &&
        rect.Top <= info.Monitor.Top && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
}

[StructLayout(LayoutKind.Sequential)] struct LastInputInfo { public uint Size; public uint Time; }
[StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
[StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
record ProbeMessage(long SentAtMs, long IdleMs, string Kind, string AppId, string Category, int ProcessId, bool Launched, bool Fullscreen, bool BackgroundCritical);

[DllImport("user32.dll", SetLastError = true)] static extern bool GetLastInputInfo(ref LastInputInfo info);
[DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
[DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowRect(IntPtr window, out Rect rect);
[DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Auto)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

static NamedPipeServerStream CreatePipe()
{
    var security = new PipeSecurity();
    security.SetAccessRuleProtection(true, false);
    var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Interactive user SID unavailable");
    security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
    security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
    return NamedPipeServerStreamAcl.Create("RogxPower.Activity.v1", PipeDirection.Out, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
}

static DisplayMode? _manualBaseline;
static int _lastAppliedRefresh;

static void ApplyRefresh(RefreshRequest? request, out DisplayMode? batteryMode, out DisplayMode? onlineMode)
{
    batteryMode = null;
    onlineMode = null;
    if (request is null || !request.Fresh || !request.Open || !request.Owned || request.RefreshHz < 0) return;
    if (!TryGetUniqueInternalDisplay(out string device, out DevMode current)) return;
    int desired = request.RefreshHz == 0 ? (request.Online ? 180 : 60) : request.RefreshHz;
    if (request.RefreshHz == 0 && _lastAppliedRefresh == 0) return;
    if (request.RefreshHz != 0 && _manualBaseline is null)
        _manualBaseline = new DisplayMode(device, current.PelsWidth, current.PelsHeight, current.DisplayFrequency);
    int targetHz = request.RefreshHz == 0 ? desired : request.RefreshHz;
    if (!TryFindMode(device, current.PelsWidth, current.PelsHeight, targetHz, out DevMode target)) return;
    if (target.DisplayFrequency != current.DisplayFrequency || target.PelsWidth != current.PelsWidth || target.PelsHeight != current.PelsHeight)
    {
        int result = ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, 0, IntPtr.Zero);
        if (result == 0) _lastAppliedRefresh = request.RefreshHz;
        else LogStatus($"Refresh change to {targetHz} Hz failed with code {result}");
    }
    else if (request.RefreshHz == 0) _lastAppliedRefresh = 0;
}

static bool TryGetUniqueInternalDisplay(out string device, out DevMode current)
{
    device = "";
    current = NewDevMode();
    if (GetDisplayConfigBufferSizes(2, out uint pathCount, out uint modeCount) != 0 || pathCount != 1 || modeCount == 0) return false;
    var paths = new DisplayConfigPathInfo[pathCount];
    var modes = new DisplayConfigModeInfo[modeCount];
    if (QueryDisplayConfig(2, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0 || pathCount != 1) return false;
    var targetName = new DisplayConfigTargetDeviceName { Header = new DisplayConfigDeviceInfoHeader
        { Type = 2, Size = Marshal.SizeOf<DisplayConfigTargetDeviceName>(), AdapterId = paths[0].Target.AdapterId, Id = paths[0].Target.Id } };
    if (DisplayConfigGetDeviceInfo(ref targetName) != 0 || targetName.OutputTechnology != unchecked((int)0x80000000)) return false;
    device = targetName.MonitorDevicePath;
    var display = NewDisplayDevice();
    for (uint index = 0; EnumDisplayDevices(null, index, ref display, 0); index++)
    {
        if (!string.Equals(display.DeviceName, paths[0].Source.Id.ToString(), StringComparison.OrdinalIgnoreCase) &&
            !display.DeviceName.Equals(device, StringComparison.OrdinalIgnoreCase))
        {
            display = NewDisplayDevice();
            continue;
        }
        device = display.DeviceName;
        current = NewDevMode();
        return EnumDisplaySettingsEx(device, uint.MaxValue, ref current, 0);
    }
    // The source GDI name is obtained from the target's associated active display adapter.
    var adapter = NewDisplayDevice();
    for (uint index = 0; EnumDisplayDevices(null, index, ref adapter, 0); index++)
    {
        if ((adapter.StateFlags & 1) == 0) { adapter = NewDisplayDevice(); continue; }
        string candidate = adapter.DeviceName;
        var mode = NewDevMode();
        if (EnumDisplaySettingsEx(candidate, uint.MaxValue, ref mode, 0))
        {
            device = candidate;
            current = mode;
            return true;
        }
        adapter = NewDisplayDevice();
    }
    return false;
}

static bool TryFindMode(string device, int width, int height, int hz, out DevMode mode)
{
    for (uint index = 0; index < 512; index++)
    {
        var candidate = NewDevMode();
        if (!EnumDisplaySettingsEx(device, index, ref candidate, 0)) break;
        if (candidate.PelsWidth == width && candidate.PelsHeight == height && candidate.DisplayFrequency == hz)
        { mode = candidate; return true; }
    }
    mode = NewDevMode();
    return false;
}

static DevMode NewDevMode() => new() { Size = (short)Marshal.SizeOf<DevMode>() };
static DisplayDevice NewDisplayDevice() => new() { Size = Marshal.SizeOf<DisplayDevice>() };
static void LogStatus(string message)
{
    try
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon");
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "userprobe.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }
    catch { }
}

static RefreshRequest? ReadRefreshRequest(string path)
{
    try
    {
        var state = JsonSerializer.Deserialize<DaemonState>(File.ReadAllText(path));
        if (state is null) return null;
        DateTime now = DateTime.Now;
        bool fresh = state.UpdatedAt <= now.AddSeconds(2) && state.UpdatedAt >= now.AddSeconds(-5);
        bool online = state.PowerSource is "AC" or "PD";
        bool eligible = fresh && state.Options?.Enabled == true && state.OwnerMode == "DaemonOwned" &&
            state.ActiveScenario.EndsWith("_Open", StringComparison.Ordinal) && state.Options.RefreshHz is 0 or 60 or 180;
        return new RefreshRequest(eligible ? state.Options!.RefreshHz : -1, state.Options?.EcoBackground == true,
            fresh, online, eligible && state.LidOpen, eligible && state.OwnerMode == "DaemonOwned");
    }
    catch { return null; }
}

record RefreshRequest(int RefreshHz, bool EcoBackground, bool Fresh, bool Online, bool Open, bool Owned);
record DisplayMode(string DeviceName, int Width, int Height, int Frequency);
sealed class DaemonState
{
    public DateTime UpdatedAt { get; set; }
    public string OwnerMode { get; set; } = "";
    public string ActiveScenario { get; set; } = "";
    public string PowerSource { get; set; } = "";
    public bool LidOpen { get; set; }
    public DaemonOptions? Options { get; set; }
}
sealed class DaemonOptions { public bool Enabled { get; set; } public int RefreshHz { get; set; } public bool EcoBackground { get; set; } }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct DisplayDevice { public int Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString; public int StateFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct DevMode { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; public short SpecVersion, DriverVersion, Size, DriverExtra; public int Fields; public int PositionX, PositionY, DisplayOrientation, DisplayFixedOutput; public short Color, Duplex, YResolution, TTOption, Collate; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName; public short LogPixels; public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency, ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight; }
[StructLayout(LayoutKind.Sequential)] struct Luid { public uint LowPart; public int HighPart; }
[StructLayout(LayoutKind.Sequential)] struct Rational { public uint Numerator, Denominator; }
[StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathSource { public Luid AdapterId; public uint Id, ModeInfoIdx, StatusFlags; }
[StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathTarget { public Luid AdapterId; public uint Id, ModeInfoIdx; public int OutputTechnology; public uint Rotation, Scaling; public Rational RefreshRate; public uint ScanLineOrdering; public int TargetAvailable; public uint StatusFlags; }
[StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathInfo { public DisplayConfigPathSource Source; public DisplayConfigPathTarget Target; public uint Flags; }
[StructLayout(LayoutKind.Sequential)] struct DisplayConfigModeInfo { public uint InfoType, Id; public Luid AdapterId; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Data; }
[StructLayout(LayoutKind.Sequential)] struct DisplayConfigDeviceInfoHeader { public int Type, Size; public Luid AdapterId; public uint Id; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct DisplayConfigTargetDeviceName { public DisplayConfigDeviceInfoHeader Header; public uint Flags; public int OutputTechnology; public ushort EdidManufactureId, EdidProductCodeId; public uint ConnectorInstance; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath; }
[DllImport("user32.dll", SetLastError = true)] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
[DllImport("user32.dll", SetLastError = true)] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayConfigPathInfo[] pathArray, ref uint modes, [Out] DisplayConfigModeInfo[] modeArray, IntPtr topology);
[DllImport("user32.dll", SetLastError = true)] static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName request);
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice display, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool EnumDisplaySettingsEx(string device, uint mode, ref DevMode devMode, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern int ChangeDisplaySettingsEx(string device, ref DevMode devMode, IntPtr window, uint flags, IntPtr param);
}
