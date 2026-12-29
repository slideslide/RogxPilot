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
private const string ProbeVersion = "3.1.1";
private static readonly Guid ProbeBuild = typeof(Program).Assembly.ManifestModule.ModuleVersionId;
private static readonly string ProbeRuntime = Environment.Version.ToString();

public static async Task Main(string[] args)
{
if (args is ["--inspect-display", var output])
{
    using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
    JsonSerializer.Serialize(file, InternalDisplay.Inspect());
    return;
}
if (args.Length != 0) { Environment.ExitCode = 64; return; }
var display = new InternalDisplay(LogStatus);
const string statePath = @"C:\ProgramData\RogxPowerDaemon\state.json";
var previousKey = "";
var previousLaunchKey = "";
var lastNonPilotAppId = "";
var lastNonPilotCategory = "unknown";
int taskPid = 0;
long taskStartedUtc = 0;
long appBuild = 0;
long identityCheckedAt = 0;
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
AppDomain.CurrentDomain.ProcessExit += (_, _) => display.Release();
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
        display.Release();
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
        display.Release();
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
            display.Update(refresh?.RefreshHz, refresh?.Online == true);
        }
        uint idle = GetIdleMilliseconds();
        IntPtr window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out uint pidValue);
        int pid = pidValue <= int.MaxValue ? (int)pidValue : 0;
        bool reevaluate = pid != cachedForegroundPid || now - identityCheckedAt >= 10000;
        if (reevaluate)
        {
            cachedForegroundPid = -1;
            identityCheckedAt = now;
        }
        string executable = GetExecutable(pid, ref cachedForegroundPid, ref cachedExecutable);
        bool pilot = IsControlSurface(window, executable);
        if (!pilot && (reevaluate || taskPid != pid))
        {
            lastNonPilotAppId = HashApp(executable);
            lastNonPilotCategory = GetCategory(executable);
            taskPid = pid;
            taskStartedUtc = 0;
            appBuild = 0;
            if (pid > 0 && lastNonPilotAppId.Length > 0)
            {
                try
                {
                    using var target = Process.GetProcessById(pid);
                    taskStartedUtc = target.StartTime.ToUniversalTime().Ticks;
                    if (Path.IsPathFullyQualified(executable) && !executable.StartsWith(@"\\", StringComparison.Ordinal))
                        appBuild = File.GetLastWriteTimeUtc(executable).ToFileTimeUtc();
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
            }
        }
        string appId = lastNonPilotAppId;
        string category = lastNonPilotCategory;
        int reportedPid = pilot ? 0 : pid;
        string key = $"{reportedPid}:{appId}:{taskStartedUtc}";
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
            IsFullscreen(window), critical, ProbeVersion, ProbeBuild, ProbeRuntime, display.Hz, display.SampleMs, display.Status, taskPid, taskStartedUtc, appBuild);
        if (foregroundChanged || now - lastQosCheck >= 2000)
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
    display.Release();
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
record ProbeMessage(long SentAtMs, long IdleMs, string Kind, string AppId, string Category, int ProcessId, bool Launched,
    bool Fullscreen, bool BackgroundCritical, string ProbeVersion, Guid ProbeBuild, string ProbeRuntime,
    int? DisplayHz, long? DisplaySampleMs, string DisplayStatus, int TaskProcessId, long TaskProcessStartedUtc, long AppBuild);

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

private static DaemonState? _cachedState;
private static DateTime _lastModified;
private static long _cachedAt;

static RefreshRequest? ReadRefreshRequest(string path)
{
    try
    {
        DateTime modified = File.GetLastWriteTimeUtc(path);
        long tick = Environment.TickCount64;
        if (_cachedState is null || modified != _lastModified)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _cachedState = stream.Length is > 0 and <= 2097152 ? JsonSerializer.Deserialize<DaemonState>(stream) : null;
            _lastModified = modified;
            _cachedAt = tick;
        }
        return EvaluateState(_cachedState, DateTimeOffset.UtcNow, tick - _cachedAt);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
        _cachedState = null;
        return null;
    }
}

static RefreshRequest? EvaluateState(DaemonState? state, DateTimeOffset now, long cacheAgeMs)
{
    if (state is null || state.Protocol is not (null or 2) ||
        (state.Protocol is null && state.Version != "3.0")) return null;
    bool fresh = cacheAgeMs is >= 0 and <= 12000 && (now - state.UpdatedAt).TotalSeconds is >= -2 and <= 12;
    bool online = state.PowerSource is "AC" or "PD";
    bool eligible = fresh && (online || state.PowerSource == "BAT") && state.Options?.Enabled == true &&
        state.OwnerMode == "DaemonOwned" && state.LidOpen && state.LidKnown &&
        state.ActiveScenario?.EndsWith("_Open", StringComparison.Ordinal) == true && state.Options.RefreshHz is 0 or 60 or 180;
    bool softPlacement = eligible && !online && state.Options!.SoftPlacement &&
        state.Diagnostics is { PreferredCcd: 0 or 1, BackgroundCritical: false, Fullscreen: false };
    return new RefreshRequest(eligible ? state.Options!.RefreshHz : null, eligible && state.Options!.EcoBackground,
        fresh, online, eligible, eligible, softPlacement, state.AppId ?? "", state.Diagnostics?.PreferredCcd);
}

record RefreshRequest(int? RefreshHz, bool EcoBackground, bool Fresh, bool Online, bool Open, bool Owned,
    bool SoftPlacement, string StateAppId, int? PreferredCcd);
sealed class DaemonState
{
    public string Version { get; set; } = "";
    public int? Protocol { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string OwnerMode { get; set; } = "";
    public string ActiveScenario { get; set; } = "";
    public string PowerSource { get; set; } = "";
    public bool LidOpen { get; set; }
    public bool LidKnown { get; set; }
    public DaemonOptions? Options { get; set; }
    public string AppId { get; set; } = "";
    public DaemonDiagnostics? Diagnostics { get; set; }
}
sealed class DaemonOptions
{
    public bool Enabled { get; set; }
    public int RefreshHz { get; set; }
    public bool EcoBackground { get; set; }
    public bool SoftPlacement { get; set; }
}
sealed class DaemonDiagnostics
{
    public int? PreferredCcd { get; set; }
    public bool BackgroundCritical { get; set; }
    public bool Fullscreen { get; set; }
}
}
