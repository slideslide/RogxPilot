using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal sealed class BackgroundQoS : IDisposable
{
    private const int ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessSetInformation = 0x0200;
    private const int PowerThrottling = 4;
    private const uint Version = 1;
    private const uint ExecutionSpeed = 1;
    private readonly Dictionary<int, TrackedPowerState> _original = new();

    public string Status { get; private set; } = "disabled";

    public void Update(bool enabled, bool fresh, bool online, bool lidOpen, bool daemonOwned, int foregroundPid)
    {
        bool allowed = enabled && fresh && !online && lidOpen && daemonOwned;
        var candidates = allowed
            ? Process.GetProcessesByName("HYPHelper")
            : Array.Empty<Process>();
        var current = new HashSet<int>();
        try
        {
            foreach (Process process in candidates)
            {
                using (process)
                {
                    int pid = process.Id;
                    if (pid == foregroundPid || !IsCurrentUser(process)) continue;
                    long startTicks;
                    try { startTicks = process.StartTime.ToFileTimeUtc(); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { continue; }
                    current.Add(pid);
                    if (_original.TryGetValue(pid, out var tracked))
                    {
                        if (tracked.StartTicks == startTicks) continue;
                        _original.Remove(pid);
                    }
                    if (TryEnable(pid, startTicks, out ProcessPowerState original))
                    {
                        _original[pid] = new TrackedPowerState(startTicks, original);
                        Report(pid, "EcoQoS enabled for background HYPHelper");
                    }
                }
            }
        }
        finally
        {
            foreach (int pid in _original.Keys.Where(pid => !allowed || !current.Contains(pid) || pid == foregroundPid).ToArray())
            {
                if (TryRestoreIfSameProcess(pid, _original[pid])) Report(pid, "EcoQoS restored");
                _original.Remove(pid);
            }
        }
        Status = allowed ? $"enabled for {_original.Count} background HYPHelper process(es)" : "disabled, original process states restored";
    }

    internal static bool TryEnable(int pid, long expectedCreationTime, out ProcessPowerState original)
    {
        original = default;
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
        if (process.IsInvalid || !HasCreationTime(process, expectedCreationTime)) return false;
        var state = new ProcessPowerState { Version = Version, ControlMask = ExecutionSpeed, StateMask = 0 };
        if (!GetProcessInformation(process, PowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerState>())) return false;
        original = state;
        if ((state.ControlMask & ExecutionSpeed) != 0 && (state.StateMask & ExecutionSpeed) != 0) return false;
        state.ControlMask |= ExecutionSpeed;
        state.StateMask |= ExecutionSpeed;
        return SetProcessInformation(process, PowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerState>());
    }

    internal static bool TryRestoreIfSameProcess(int pid, TrackedPowerState tracked)
    {
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
        if (process.IsInvalid || !HasCreationTime(process, tracked.StartTicks)) return false;
        var current = new ProcessPowerState { Version = Version };
        uint size = (uint)Marshal.SizeOf<ProcessPowerState>();
        if (!GetProcessInformation(process, PowerThrottling, ref current, size)) return false;
        // Release only our flag. Keep changes to timer resolution and any newer app override.
        if ((current.ControlMask & current.StateMask & ExecutionSpeed) == 0) return false;
        current.ControlMask = (current.ControlMask & ~ExecutionSpeed) | (tracked.Original.ControlMask & ExecutionSpeed);
        current.StateMask = (current.StateMask & ~ExecutionSpeed) | (tracked.Original.StateMask & ExecutionSpeed);
        return SetProcessInformation(process, PowerThrottling, ref current, size);
    }

    private static bool HasCreationTime(SafeProcessHandle process, long expected) =>
        GetProcessTimes(process, out var creation, out _, out _, out _) &&
        ((long)creation.High << 32 | creation.Low) == expected;

    private static bool IsCurrentUser(Process process)
    {
        try
        {
            using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
            if (handle.IsInvalid || !OpenProcessToken(handle, 0x0008, out IntPtr token)) return false;
            try
            {
                using var identity = new WindowsIdentity(token);
                using var owner = WindowsIdentity.GetCurrent();
                return owner.User is not null && identity.User?.Equals(owner.User) == true;
            }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    private void Report(int pid, string message)
    {
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RogxPowerDaemon");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "userprobe.log"), $"{DateTimeOffset.Now:O} PID={pid} {message}{Environment.NewLine}");
        }
        catch { }
    }

    public void Dispose()
    {
        foreach (var item in _original.ToArray())
            if (TryRestoreIfSameProcess(item.Key, item.Value)) Report(item.Key, "EcoQoS restored at probe exit");
        _original.Clear();
        Status = "disposed";
    }

    [StructLayout(LayoutKind.Sequential)] internal struct ProcessPowerState { public uint Version, ControlMask, StateMask; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low, High; }
    internal readonly record struct TrackedPowerState(long StartTicks, ProcessPowerState Original);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessInformation(SafeProcessHandle process, int type, ref ProcessPowerState state, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessInformation(SafeProcessHandle process, int type, ref ProcessPowerState state, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
