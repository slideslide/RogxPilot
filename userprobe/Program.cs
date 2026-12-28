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
var lastNonPilotAppId = "";
var lastNonPilotCategory = "unknown";
var previousInput = uint.MaxValue;
int cachedForegroundPid = -1;
string cachedExecutable = "";
long criticalChecked = 0;
bool critical = false;
var previousCpu = new Dictionary<int, TimeSpan>();
long lastStateCheck = 0;
long lastQosCheck = 0;
long lastSoftCheck = 0;
RefreshRequest? refresh = null;
using var qos = new BackgroundQoS();
using var softPreference = new SoftPreference(LogStatus);
AppDomain.CurrentDomain.ProcessExit += (_, _) => qos.Dispose();
AppDomain.CurrentDomain.ProcessExit += (_, _) => softPreference.Dispose();
AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreRefreshBaseline();
AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) => LogStatus($"Fatal probe error: {eventArgs.ExceptionObject}");

using var instanceMutex = new Mutex(true, @"Local\RogxPower.UserProbe", out bool createdNew);
if (!createdNew) return;
int retryDelayMs = 250;
bool pipeFailureLogged = false;
long lastPipeFailureLog = 0;

while (true)
{
    NamedPipeServerStream? pipe = null;
    try
    {
        pipe = CreatePipe();
        await pipe.WaitForConnectionAsync();
        pipeFailureLogged = false;
        retryDelayMs = 250;
    }
    catch (UnauthorizedAccessException)
    {
        try { pipe?.Dispose(); } catch { }
        RestoreRefreshBaseline();
        if (!pipeFailureLogged || Environment.TickCount64 - lastPipeFailureLog >= 60000)
        {
            LogStatus("Activity pipe temporarily unavailable (access denied)");
            pipeFailureLogged = true;
            lastPipeFailureLog = Environment.TickCount64;
        }
        await Task.Delay(retryDelayMs);
        retryDelayMs = Math.Min(retryDelayMs * 2, 5000);
        continue;
    }
    catch (IOException)
    {
        try { pipe?.Dispose(); } catch { }
        RestoreRefreshBaseline();
        if (!pipeFailureLogged || Environment.TickCount64 - lastPipeFailureLog >= 60000)
        {
            LogStatus("Activity pipe temporarily unavailable (I/O failure)");
            pipeFailureLogged = true;
            lastPipeFailureLog = Environment.TickCount64;
        }
        await Task.Delay(retryDelayMs);
        retryDelayMs = Math.Min(retryDelayMs * 2, 5000);
        continue;
    }

    using (pipe!)
    {
    while (pipe.IsConnected)
    {
        var now = Environment.TickCount64;
        if (now - lastStateCheck >= 1000)
        {
            refresh = ReadRefreshRequest(statePath);
            lastStateCheck = now;
            ApplyRefresh(refresh);
        }
        uint idle = GetIdleMilliseconds();
        IntPtr window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out uint pidValue);
        int pid = pidValue <= int.MaxValue ? (int)pidValue : 0;
        string executable = GetExecutable(pid, ref cachedForegroundPid, ref cachedExecutable);
        bool pilot = IsControlSurface(window, executable);
        string resolvedAppId = HashApp(executable);
        string resolvedCategory = GetCategory(executable);
        if (!pilot)
        {
            lastNonPilotAppId = resolvedAppId;
            lastNonPilotCategory = resolvedCategory;
        }
        string appId = pilot ? lastNonPilotAppId : resolvedAppId;
        string category = pilot ? lastNonPilotCategory : resolvedCategory;
        int reportedPid = pilot ? 0 : pid;
        string key = $"{reportedPid}:{appId}";
        bool launched = !pilot && key != previousKey && previousKey.Length > 0 && key != previousLaunchKey && pid > 0 && IsRecentProcess(pid);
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
        var message = new ProbeMessage(now, idle, kind, appId, category, reportedPid, launched,
            IsFullscreen(window), critical);
        if (now - lastQosCheck >= 2000)
        {
            qos.Update(refresh?.EcoBackground == true, refresh?.Fresh == true, refresh?.Online == true,
                refresh?.Open == true, refresh?.Owned == true, reportedPid);
            lastQosCheck = now;
        }
        if (foregroundChanged || now - lastSoftCheck >= 1000)
        {
            softPreference.Update(refresh?.SoftPlacement == true, refresh?.Fresh == true, idle >= 15000,
                reportedPid, refresh?.StateAppId ?? "", refresh?.PreferredCcd);
            lastSoftCheck = now;
        }
        using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await PipeProtocol.WriteMessageAsync(pipe, message, writeTimeout.Token); }
        catch (IOException) { break; }
        catch (ObjectDisposedException) { break; }
        catch (OperationCanceledException) when (writeTimeout.IsCancellationRequested) { break; }
        if (idle < 1200) await Task.Delay(250);
        else if (refresh is { Online: false, Open: true, Fresh: true })
        {
            // Only read the last input timestamp between idle heartbeats.
            for (int step = 0; step < 5; step++)
            {
                await Task.Delay(300);
                if (GetIdleMilliseconds() < idle || GetForegroundWindow() != window) break;
            }
        }
        else await Task.Delay(1500);
    }
    qos.Update(false, false, false, false, false, 0);
    softPreference.Update(false, false, false, 0, "", null);
    RestoreRefreshBaseline();
    }
}
}

static bool IsControlSurface(IntPtr window, string executable)
{
    var name = Path.GetFileName(executable);
    if (name.Equals("Pilot.exe", StringComparison.OrdinalIgnoreCase)) return true;
    if (!name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return false;
    var className = new StringBuilder(96);
    GetClassName(window, className, className.Capacity);
    return className.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
}

static uint GetIdleMilliseconds()
{
    var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
    if (!GetLastInputInfo(ref info)) return 0;
    return unchecked((uint)Environment.TickCount - info.Time);
}

static string GetExecutable(int pid, ref int cachedPid, ref string cachedPath)
{
    if (pid == cachedPid) return cachedPath;
    cachedPid = pid;
    cachedPath = "";
    if (pid <= 0) return cachedPath;
    try
    {
        using SafeProcessHandle process = OpenProcess(0x1000, false, pid);
        if (!process.IsInvalid)
        {
            var path = new StringBuilder(32768);
            uint length = (uint)path.Capacity;
            if (QueryFullProcessImageName(process, 0, path, ref length))
                cachedPath = path.ToString(0, (int)length);
        }
    }
    catch { }
    if (cachedPath.Length != 0) return cachedPath;
    try { using var process = Process.GetProcessById(pid); cachedPath = process.MainModule?.FileName ?? process.ProcessName; }
    catch { }
    return cachedPath;
}

static string HashApp(string executable)
{
    if (string.IsNullOrWhiteSpace(executable)) return "";
    byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant()));
    return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
}

internal static string GetAppId(string? executable) => string.IsNullOrWhiteSpace(executable) ? "" : HashApp(executable);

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
    bool activeWork = false;
    foreach (var process in Process.GetProcesses())
    {
        try
        {
            seen.Add(process.Id);
            if (critical.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
            {
                TimeSpan current = process.TotalProcessorTime;
                bool hadPrevious = previousCpu.TryGetValue(process.Id, out TimeSpan previous);
                previousCpu[process.Id] = current;
                if (hadPrevious && (current - previous).TotalMilliseconds >= 30) activeWork = true;
            }
        }
        catch { }
        finally { process.Dispose(); }
    }
    foreach (int pid in previousCpu.Keys.Where(pid => !seen.Contains(pid)).ToArray()) previousCpu.Remove(pid);
    return activeWork;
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
[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder buffer, int size);
[DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
[DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowRect(IntPtr window, out Rect rect);
[DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
[DllImport("user32.dll", CharSet = CharSet.Auto)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
[DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder imageName, ref uint size);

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

static void ApplyRefresh(RefreshRequest? request)
{
    if (request is null || !request.Fresh || !request.Open || !request.Owned || request.RefreshHz < 0)
    {
        RestoreRefreshBaseline();
        return;
    }
    if (request.RefreshHz == 0 && _lastAppliedRefresh == 0) return;
    if (!TryGetUniqueInternalDisplay(out string device, out DevMode current)) return;
    int desired = request.RefreshHz == 0 ? (request.Online ? 180 : 60) : request.RefreshHz;
    if (request.RefreshHz != 0 && _manualBaseline is null)
        _manualBaseline = new DisplayMode(device, current.PelsWidth, current.PelsHeight, current.DisplayFrequency);
    int targetHz = request.RefreshHz == 0 ? desired : request.RefreshHz;
    if (!TryFindMode(device, current.PelsWidth, current.PelsHeight, targetHz, out DevMode target)) return;
    if (target.DisplayFrequency != current.DisplayFrequency || target.PelsWidth != current.PelsWidth || target.PelsHeight != current.PelsHeight)
    {
        int result = ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, 0, IntPtr.Zero);
        if (result == 0) _lastAppliedRefresh = request.RefreshHz == 0 ? 0 : request.RefreshHz;
        else LogStatus($"Refresh change to {targetHz} Hz failed with code {result}");
    }
    else _lastAppliedRefresh = request.RefreshHz;
}

static void RestoreRefreshBaseline()
{
    if (_lastAppliedRefresh == 0 || _manualBaseline is null || !TryGetUniqueInternalDisplay(out string device, out DevMode current)) return;
    if (current.DisplayFrequency != _lastAppliedRefresh)
    {
        _lastAppliedRefresh = 0;
        _manualBaseline = null;
        LogStatus("Refresh restore skipped because the current mode changed independently");
        return;
    }
    if (!TryFindMode(device, _manualBaseline.Width, _manualBaseline.Height, _manualBaseline.Frequency, out DevMode baseline)) return;
    if (ChangeDisplaySettingsEx(device, ref baseline, IntPtr.Zero, 0, IntPtr.Zero) == 0)
    {
        _lastAppliedRefresh = 0;
        _manualBaseline = null;
        LogStatus("Refresh restored after stale or ineligible daemon state");
    }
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
    // A single active internal target is required above. Its active GDI source is unique here.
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
        string path = Path.Combine(directory, "userprobe.log");
        if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024) File.WriteAllText(path, "");
        string boundedMessage = message.Length > 1024 ? message[..1024] : message;
        File.AppendAllText(path, $"{DateTimeOffset.Now:O} {boundedMessage}{Environment.NewLine}");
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
        bool fresh = state.UpdatedAt <= now.AddSeconds(2) && state.UpdatedAt >= now.AddSeconds(-12);
        bool online = state.PowerSource is "AC" or "PD";
        bool knownPower = online || state.PowerSource == "BAT";
        bool eligible = fresh && knownPower && state.Options?.Enabled == true && state.OwnerMode == "DaemonOwned" &&
            state.ActiveScenario.EndsWith("_Open", StringComparison.Ordinal) && state.Options.RefreshHz is 0 or 60 or 180;
        bool softPlacement = fresh && knownPower && state.Options?.Enabled == true && state.Options.SoftPlacement &&
            state.Diagnostics?.PreferredCcd is 0 or 1;
        return new RefreshRequest(eligible ? state.Options!.RefreshHz : -1, state.Options?.EcoBackground == true,
            fresh, online, eligible && state.LidOpen, eligible && state.OwnerMode == "DaemonOwned",
            softPlacement, state.AppId, state.Diagnostics?.PreferredCcd);
    }
    catch { return null; }
}

record RefreshRequest(int RefreshHz, bool EcoBackground, bool Fresh, bool Online, bool Open, bool Owned,
    bool SoftPlacement, string StateAppId, int? PreferredCcd);
record DisplayMode(string DeviceName, int Width, int Height, int Frequency);
sealed class DaemonState
{
    public DateTime UpdatedAt { get; set; }
    public string OwnerMode { get; set; } = "";
    public string ActiveScenario { get; set; } = "";
    public string PowerSource { get; set; } = "";
    public bool LidOpen { get; set; }
    public DaemonOptions? Options { get; set; }
    public string AppId { get; set; } = "";
    public DaemonDiagnostics? Diagnostics { get; set; }
}
sealed class DaemonOptions { public bool Enabled { get; set; } public int RefreshHz { get; set; } public bool EcoBackground { get; set; } public bool SoftPlacement { get; set; } }
sealed class DaemonDiagnostics { public int? PreferredCcd { get; set; } }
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
