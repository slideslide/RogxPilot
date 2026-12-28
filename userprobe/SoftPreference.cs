using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal sealed class SoftPreference : IDisposable
{
    private const int ThreadQueryLimitedInformation = 0x0800;
    private const int ThreadSetInformation = 0x0020;
    private readonly Dictionary<int, ThreadPreference> _tracked = new();
    private readonly Action<string> _report;

    public SoftPreference(Action<string> report) => _report = report;

    public void Update(bool enabled, bool fresh, bool idle, int foregroundPid, string stateAppId, int? preferredCcd)
    {
        if (!enabled || !fresh || !idle || foregroundPid <= 0 || preferredCcd is not (0 or 1) ||
            string.IsNullOrEmpty(stateAppId))
        {
            RestoreAll();
            return;
        }

        try
        {
            using Process process = Process.GetProcessById(foregroundPid);
            if (!IsAllowedProcess(process) || !IsCurrentUser(process) ||
                !string.Equals(Program.GetAppId(process.MainModule?.FileName), stateAppId, StringComparison.Ordinal))
            {
                RestoreAll();
                return;
            }

            long processStart = process.StartTime.ToFileTimeUtc();
            var activeThreads = new HashSet<int>();
            foreach (ProcessThread thread in process.Threads)
            {
                using (thread)
                {
                    int tid = thread.Id;
                    activeThreads.Add(tid);
                    if (_tracked.TryGetValue(tid, out ThreadPreference tracked))
                    {
                        bool sameThread = tracked.ProcessId == foregroundPid && tracked.ProcessStart == processStart &&
                            tracked.ThreadStart == thread.StartTime.ToFileTimeUtc();
                        if (sameThread)
                        {
                            if (tracked.Yielded) continue;
                            if (!IsStillOurs(tid, tracked.SetGroup, tracked.SetNumber))
                            {
                                // An explicit change by the application wins until it loses eligibility.
                                _tracked[tid] = tracked with { Yielded = true };
                                continue;
                            }
                            if (tracked.SetNumber / 16 == preferredCcd.Value) continue;
                            RestoreOne(tid);
                            if (_tracked.ContainsKey(tid)) continue;
                        }
                        else _tracked.Remove(tid);
                    }
                    TrySet(foregroundPid, processStart, thread, preferredCcd.Value);
                }
            }

            foreach (int tid in _tracked.Keys.Where(tid => !activeThreads.Contains(tid) || _tracked[tid].ProcessId != foregroundPid).ToArray())
                RestoreOne(tid);
        }
        catch { RestoreAll(); }
    }

    private void TrySet(int pid, long processStart, ProcessThread thread, int ccd)
    {
        try
        {
            using SafeThreadHandle handle = OpenThread(ThreadQueryLimitedInformation | ThreadSetInformation, false, thread.Id);
            if (handle.IsInvalid || !HasThreadStartTime(handle, thread.StartTime.ToFileTimeUtc()) ||
                !GetThreadIdealProcessorEx(handle, out ProcessorNumber original)) return;
            byte targetNumber = (byte)((ccd == 0 ? 0 : 16) + thread.Id % 16);
            var target = new ProcessorNumber { Group = 0, Number = targetNumber };
            if (original.Group == target.Group && original.Number == target.Number) return;
            if (!SetThreadIdealProcessorEx(handle, ref target, out ProcessorNumber previous)) return;
            _tracked[thread.Id] = new ThreadPreference(pid, processStart, thread.StartTime.ToFileTimeUtc(),
                previous.Group, previous.Number, target.Group, target.Number);
            _report($"Soft preference applied PID={pid} TID={thread.Id} CCD={ccd}");
        }
        catch { }
    }

    private void RestoreAll()
    {
        foreach (int tid in _tracked.Keys.ToArray()) RestoreOne(tid);
    }

    private void RestoreOne(int tid)
    {
        if (!_tracked.TryGetValue(tid, out ThreadPreference tracked)) return;
        if (tracked.Yielded) { _tracked.Remove(tid); return; }
        try
        {
            using SafeThreadHandle handle = OpenThread(ThreadQueryLimitedInformation | ThreadSetInformation, false, tid);
            if (handle.IsInvalid || !HasThreadStartTime(handle, tracked.ThreadStart) ||
                !IsStillOurs(handle, tracked.SetGroup, tracked.SetNumber))
            {
                _tracked.Remove(tid);
                return;
            }
            using Process process = Process.GetProcessById(tracked.ProcessId);
            if (process.StartTime.ToFileTimeUtc() != tracked.ProcessStart) { _tracked.Remove(tid); return; }
            var original = new ProcessorNumber { Group = tracked.OriginalGroup, Number = tracked.OriginalNumber };
            if (!SetThreadIdealProcessorEx(handle, ref original, out _)) return;
            _tracked.Remove(tid);
            _report($"Soft preference restored PID={tracked.ProcessId} TID={tid}");
        }
        catch (ArgumentException) { _tracked.Remove(tid); }
        catch (InvalidOperationException) { _tracked.Remove(tid); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static bool IsStillOurs(int tid, ushort group, byte number)
    {
        using SafeThreadHandle handle = OpenThread(ThreadQueryLimitedInformation, false, tid);
        return !handle.IsInvalid && IsStillOurs(handle, group, number);
    }

    private static bool IsStillOurs(SafeThreadHandle handle, ushort group, byte number) =>
        GetThreadIdealProcessorEx(handle, out ProcessorNumber current) && current.Group == group && current.Number == number;

    private static bool HasThreadStartTime(SafeThreadHandle thread, long expected) =>
        GetThreadTimes(thread, out var creation, out _, out _, out _) &&
        ((long)creation.High << 32 | creation.Low) == expected;

    private static bool IsAllowedProcess(Process process)
    {
        string name = process.ProcessName;
        string[] excluded = { "Pilot", "HYPHelper", "ssh", "sshd", "tailscale", "wireguard", "openvpn", "zerotier",
            "mstsc", "anydesk", "parsec", "rustdesk", "teamviewer", "sunshine", "moonlight", "chrome", "msedge",
            "firefox", "brave", "opera", "vivaldi", "curl", "wget", "aria2c", "steam", "steamwebhelper",
            "git", "node", "python", "pythonw", "docker", "code", "devenv",
            "rider64", "idea64", "pycharm64", "pwsh", "powershell", "wsl", "svchost", "services", "lsass",
            "winlogon", "wininit", "csrss", "dwm", "system", "registry", "explorer" };
        return !name.StartsWith("Pilot", StringComparison.OrdinalIgnoreCase) &&
            !excluded.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsCurrentUser(Process process)
    {
        try
        {
            using SafeProcessHandle handle = OpenProcess(0x1000, false, process.Id);
            if (handle.IsInvalid || !OpenProcessToken(handle, 0x0008, out IntPtr token)) return false;
            try
            {
                using var identity = new WindowsIdentity(token);
                using var current = WindowsIdentity.GetCurrent();
                return current.User is not null && identity.User?.Equals(current.User) == true;
            }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    public void Dispose() => RestoreAll();

    private readonly record struct ThreadPreference(int ProcessId, long ProcessStart, long ThreadStart,
        ushort OriginalGroup, byte OriginalNumber, ushort SetGroup, byte SetNumber, bool Yielded = false);
    [StructLayout(LayoutKind.Sequential)] private struct ProcessorNumber { public ushort Group; public byte Number; public byte Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low, High; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeThreadHandle OpenThread(int access, bool inherit, int tid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadIdealProcessorEx(SafeThreadHandle thread, out ProcessorNumber processor);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetThreadIdealProcessorEx(SafeThreadHandle thread, ref ProcessorNumber processor, out ProcessorNumber previous);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadTimes(SafeThreadHandle thread, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class SafeThreadHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private SafeThreadHandle() : base(true) { }
    protected override bool ReleaseHandle() => CloseHandle(handle);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
