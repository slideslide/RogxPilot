using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RogxPowerDaemon;

/// <summary>Measured placement evidence. Throughput and watts must come from the same repeatable workload.
/// LogicalProcessor is the Windows processor number in Group. CCD is an operator-provided topology label.
/// </summary>
internal sealed record CorePlacementProfile(ushort Group, byte LogicalProcessor, int Ccd, double Throughput, double Watts, double Cc6);
internal sealed record CcdLinkProfile(int FirstCcd, int SecondCcd, double SameCcdThroughput, double CrossCcdThroughput, double SameCcdWatts, double CrossCcdWatts);
internal sealed record PlacementProfile(int Version, DateTimeOffset MeasuredAt, string Workload, List<CorePlacementProfile> Cores, List<CcdLinkProfile> Links);
internal sealed record PlacementConsent(string AppId, string Category, bool Enabled);
internal sealed record PlacementSettings(bool Enabled, List<PlacementConsent> Consents);

/// <summary>JSON-safe status. Applied is true only while a per-thread CPU-set lease is active.</summary>
internal sealed record PlacementResult(bool Enabled, bool Applied, string Decision, string AppId, int ProcessId, int? Ccd, double? EstimatedThroughput, double? EstimatedWatts, double? CrossCcdPenalty, int ThreadsChanged, string? Error);

/// <summary>V2.5 measured-evidence soft placement. No affinity masks are ever written.</summary>
internal sealed class Placement : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly Dictionary<uint, ThreadLease> _leases = new();
    private PlacementProfile? _profile;
    private PlacementSettings _settings = new(false, new());
    private bool _disposed;

    /// <summary>Loads a measured topology/profile and explicit user-consent settings from caller-selected local files.</summary>
    public void Load(string profilePath, string settingsPath)
    {
        _profile = JsonSerializer.Deserialize<PlacementProfile>(File.ReadAllText(profilePath), JsonOptions);
        _settings = JsonSerializer.Deserialize<PlacementSettings>(File.ReadAllText(settingsPath), JsonOptions) ?? new(false, new());
        if (_profile is null || _profile.Version != 1 || _profile.Cores.Count == 0)
            throw new InvalidDataException("Placement profile is missing measured core evidence or has an unsupported version.");
    }

    public static void SaveProfile(string path, PlacementProfile profile) => SaveJson(path, profile);
    public static void SaveSettings(string path, PlacementSettings settings) => SaveJson(path, settings);

    private static void SaveJson<T>(string path, T value)
    {
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string temp = fullPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(temp, fullPath, true);
    }

    public PlacementResult Update(PowerSample s, bool enabled)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Placement));
        if (!enabled || !_settings.Enabled)
        {
            int restored = RestoreAll();
            return Result(false, false, restored == 0 ? "Disabled" : "DisabledRestored", s, 0, null, null, null, null, restored, null);
        }
        if (_profile is null) return Result(true, false, "NoMeasuredProfile", s, 0, null, null, null, null, 0, null);

        ActivitySignal a = s.Activity;
        int desiredPid = a is not null && s.Owned && s.Open && s.Battery > 20 && !a.BackgroundCritical && !a.Fullscreen && !a.Launched && a.IdleMs >= 15000 && a.Category is not ("remote" or "development") && _settings.Consents.Any(c => c.Enabled && c.AppId == a.AppId && c.Category == a.Category) ? a.ProcessId : 0;
        ProcessLeaseResult lease = ReconcileLeases(desiredPid);
        if (!s.Owned || !s.Open || s.Battery <= 20 || a is null || a.ProcessId <= 0 ||
            a.BackgroundCritical || a.Fullscreen || a.Launched || a.IdleMs < 15000 ||
            a.Category is "remote" or "development" || !_settings.Consents.Any(c => c.Enabled && c.AppId == a.AppId && c.Category == a.Category))
        {
            int restored = RestoreProcess(a?.ProcessId ?? 0);
            return Result(true, false, "ProtectedOrNotConsented", s, a?.ProcessId ?? 0, null, null, null, null, lease.Changed + restored, lease.Error);
        }

        Process? process;
        try { process = Process.GetProcessById(a.ProcessId); }
        catch (ArgumentException) { return Result(true, false, "ProcessExited", s, a.ProcessId, null, null, null, null, lease.Changed, lease.Error); }
        if (process.Id == Environment.ProcessId || IsProtectedName(process.ProcessName))
            return Result(true, false, "ProtectedProcess", s, a.ProcessId, null, null, null, null, lease.Changed, lease.Error);

        CorePlacementProfile? target = ChooseCore(s, a.Category, out double? throughput, out double? watts, out double? penalty);
        if (target is null) return Result(true, false, "InsufficientEvidence", s, a.ProcessId, null, throughput, watts, penalty, lease.Changed, lease.Error);

        try
        {
            foreach (ProcessThread thread in process.Threads)
            {
                uint tid = unchecked((uint)thread.Id);
                if (_leases.ContainsKey(tid)) continue;
                IntPtr handle = Native.OpenThread(Native.ThreadQueryLimitedInformation | Native.ThreadSetInformation, false, tid);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    Native.GetThreadSelectedCpuSets(handle, null, 0, out uint required);
                    if (required != 0) continue; // Respect an existing CPU Sets choice.
                    if (!Native.GetThreadIdealProcessorEx(handle, out var prior)) continue;
                    uint[] cpuSetIds = _profile.Cores.Where(c => c.Ccd == target.Ccd)
                        .Select(c => Native.FindCpuSetId(c.Group, c.LogicalProcessor)).Where(id => id != 0).Distinct().ToArray();
                    if (cpuSetIds.Length == 0) continue;
                    if (!Native.SetThreadSelectedCpuSets(handle, cpuSetIds, (uint)cpuSetIds.Length)) continue;
                    _leases[tid] = new ThreadLease(tid, process.Id, process.StartTime.ToUniversalTime().Ticks, cpuSetIds, prior);
                }
                finally { Native.CloseHandle(handle); }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            int restored = RestoreProcess(process.Id);
            return Result(true, false, "PlacementFailedRestored", s, process.Id, target.Ccd, throughput, watts, penalty, lease.Changed + restored, ex.Message);
        }
        return Result(true, _leases.Values.Any(l => l.ProcessId == process.Id), "MeasuredSoftPreference", s, process.Id, target.Ccd, throughput, watts, penalty, lease.Changed + _leases.Values.Count(l => l.ProcessId == process.Id), lease.Error);
    }

    private CorePlacementProfile? ChooseCore(PowerSample sample, string category, out double? estimatedThroughput, out double? estimatedWatts, out double? crossPenalty)
    {
        estimatedThroughput = estimatedWatts = crossPenalty = null;
        var valid = _profile!.Cores.Where(c => double.IsFinite(c.Throughput) && c.Throughput > 0 && double.IsFinite(c.Watts) && c.Watts > 0 && double.IsFinite(c.Cc6) && c.Cc6 is >= 0 and <= 100).ToList();
        if (valid.Count < 2) return null;
        bool performance = category is "game" or "video" or "other";
        double headroom = sample.Battery <= 20 ? 0 : sample.Online ? 0.18 : 0.05;
        double? best = null; CorePlacementProfile? chosen = null;
        foreach (CorePlacementProfile c in valid)
        {
            double score = performance ? c.Throughput * (1 - c.Cc6 / 250.0) : c.Throughput / c.Watts;
            if (sample.PackageWatts is double package && package > 0 && package + c.Watts > (sample.Online ? 80 : 25) * (1 + headroom)) continue;
            if (best is null || score > best) { best = score; chosen = c; }
        }
        if (chosen is null) return null;
        estimatedThroughput = chosen.Throughput; estimatedWatts = chosen.Watts;
        CcdLinkProfile? link = _profile.Links.FirstOrDefault(l => l.FirstCcd == chosen.Ccd || l.SecondCcd == chosen.Ccd);
        if (link is not null && link.SameCcdThroughput > 0)
            crossPenalty = Math.Clamp(1 - link.CrossCcdThroughput / link.SameCcdThroughput, 0, 1);
        return chosen;
    }

    private ProcessLeaseResult ReconcileLeases(int keepProcessId)
    {
        int changed = 0; string? error = null;
        foreach (ThreadLease lease in _leases.Values.ToArray())
        {
            if (keepProcessId != 0 && lease.ProcessId == keepProcessId) continue;
            bool ok = TryRestore(lease, out bool didRestore, out string? failure);
            if (ok && didRestore) changed++;
            error ??= failure;
            if (ok) _leases.Remove(lease.ThreadId);
        }
        return new ProcessLeaseResult(changed, error);
    }

    private int RestoreProcess(int pid)
    {
        int restored = 0;
        foreach (ThreadLease lease in _leases.Values.Where(x => x.ProcessId == pid).ToArray())
        {
            if (TryRestore(lease, out bool didRestore, out _)) restored += didRestore ? 1 : 0;
            _leases.Remove(lease.ThreadId);
        }
        return restored;
    }

    private int RestoreAll()
    {
        int restored = 0;
        foreach (ThreadLease lease in _leases.Values.ToArray())
        {
            if (TryRestore(lease, out bool didRestore, out _)) restored += didRestore ? 1 : 0;
            _leases.Remove(lease.ThreadId);
        }
        return restored;
    }

    private static bool TryRestore(ThreadLease lease, out bool restored, out string? error)
    {
        restored = false; error = null;
        IntPtr handle = Native.OpenThread(Native.ThreadQueryLimitedInformation | Native.ThreadSetInformation, false, lease.ThreadId);
        if (handle == IntPtr.Zero) return true;
        try
        {
            if (Native.GetProcessIdOfThread(handle) != unchecked((uint)lease.ProcessId)) return true;
            Native.GetThreadSelectedCpuSets(handle, null, 0, out uint required);
            if (required == 0) return true;
            var current = new uint[required];
            if (!Native.GetThreadSelectedCpuSets(handle, current, required, out required)) return false;
            if (!current.OrderBy(id => id).SequenceEqual(lease.CpuSetIds.OrderBy(id => id))) return true;
            if (!Native.SetThreadSelectedCpuSets(handle, null, 0))
            { error = Marshal.GetLastWin32Error().ToString(); return false; }
            restored = true; return true;
        }
        finally { Native.CloseHandle(handle); }
    }

    private static bool IsProtectedName(string name) => new[] { "system", "idle", "registry", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "explorer", "ssh", "sshd", "dotnet", "powershell", "pwsh", "code", "devenv" }.Contains(name, StringComparer.OrdinalIgnoreCase);
    private static PlacementResult Result(bool enabled, bool applied, string decision, PowerSample s, int pid, int? ccd, double? throughput, double? watts, double? penalty, int changed, string? error) => new(enabled, applied, decision, s.Activity?.AppId ?? "", pid, ccd, throughput, watts, penalty, changed, error);

    public void Dispose() { if (_disposed) return; RestoreAll(); _disposed = true; }
    private sealed record ThreadLease(uint ThreadId, int ProcessId, long ProcessStartTicks, uint[] CpuSetIds, Native.PROCESSOR_NUMBER PriorIdeal);
    private sealed record ProcessLeaseResult(int Changed, string? Error);

    private static class Native
    {
        internal const uint ThreadSetInformation = 0x0020;
        internal const uint ThreadQueryLimitedInformation = 0x0800;
        [StructLayout(LayoutKind.Sequential)] internal struct PROCESSOR_NUMBER { public ushort Group; public byte Number; public byte Reserved; }
        [StructLayout(LayoutKind.Sequential)] private struct CPU_SET_INFORMATION { public uint Size; public CPU_SET_TYPE Type; public uint Id; public ushort Group; public byte LogicalProcessorIndex; public byte CoreIndex; public byte LastLevelCacheIndex; public byte NumaNodeIndex; public byte EfficiencyClass; public byte AllFlags; public uint Reserved; public ulong AllocationTag; }
        private enum CPU_SET_TYPE { CpuSetInformation = 0 }
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetProcessIdOfThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemCpuSetInformation(IntPtr info, uint length, out uint returnedLength, IntPtr process, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetThreadSelectedCpuSets(IntPtr thread, uint[]? cpuSetIds, uint count, out uint required);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetThreadSelectedCpuSets(IntPtr thread, uint[]? cpuSetIds, uint count);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetThreadIdealProcessorEx(IntPtr thread, out PROCESSOR_NUMBER idealProcessor);
        internal static uint FindCpuSetId(ushort group, byte lp)
        {
            GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint size, IntPtr.Zero, 0);
            if (size == 0 || size > 4 * 1024 * 1024) return 0;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetSystemCpuSetInformation(buffer, size, out _, IntPtr.Zero, 0)) return 0;
                int offset = 0;
                while (offset + Marshal.SizeOf<CPU_SET_INFORMATION>() <= size)
                {
                    var item = Marshal.PtrToStructure<CPU_SET_INFORMATION>(buffer + offset);
                    if (item.Size < Marshal.SizeOf<CPU_SET_INFORMATION>() || offset + item.Size > size) break;
                    if (item.Type == CPU_SET_TYPE.CpuSetInformation && item.Group == group && item.LogicalProcessorIndex == lp) return item.Id;
                    offset += (int)item.Size;
                }
                return 0;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }
}
