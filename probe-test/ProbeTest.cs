using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

// All changes are confined to this short-lived process, including external overrides.
internal static class ProbeTest
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool GetThreadIdealProcessorEx(IntPtr thread, out uint ideal);
    [DllImport("kernel32.dll")] private static extern bool SetThreadIdealProcessorEx(IntPtr thread, ref uint ideal, out uint previous);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessInformation(IntPtr process, int kind,
        ref BackgroundQoS.ProcessPowerState state, uint bytes);
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind,
        ref BackgroundQoS.ProcessPowerState state, uint bytes);

    private static readonly List<string> Passed = new();
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Passed.Add(label);
    }

    private static uint Ideal()
    {
        if (!GetThreadIdealProcessorEx(GetCurrentThread(), out uint number)) throw new InvalidOperationException("read ideal");
        return number;
    }

    private static void CheckPlacement(Process process)
    {
        var initial = Ideal();
        var app = Program.GetAppId(process.MainModule!.FileName);
        int ccd = (initial >> 16) < 16 ? 1 : 0;
        using var placement = new SoftPreference(_ => { });
        void Apply(int target, bool fresh = true) => placement.Update(true, fresh, true, process.Id, app, target);
        try
        {
            placement.Update(true, true, true, process.Id, "mismatch", ccd);
            Check(Ideal() == initial, "unrelated app rejected");
            Apply(ccd);
            Check((Ideal() >> 16) / 16 == ccd, "requested CCD");
            Apply(1 - ccd);
            Check((Ideal() >> 16) / 16 == 1 - ccd, "new CCD replaces old preference");
            Apply(ccd, fresh: false);
            Check(Ideal() == initial, "stale state restores original preference");
            Apply(ccd);
            uint other = (uint)((1 - ccd) * 16) << 16;
            Check(SetThreadIdealProcessorEx(GetCurrentThread(), ref other, out _), "simulated application override");
            Apply(ccd);
            Apply(ccd);
            placement.Dispose();
            Check(Ideal() == other, "preserve external preference until release");
        }
        finally { SetThreadIdealProcessorEx(GetCurrentThread(), ref initial, out _); }
    }

    private static bool CheckPower(Process process)
    {
        uint size = (uint)Marshal.SizeOf<BackgroundQoS.ProcessPowerState>();
        var original = new BackgroundQoS.ProcessPowerState { Version = 1 };
        long started = process.StartTime.ToFileTimeUtc();
        if (!GetProcessInformation(process.Handle, 4, ref original, size))
        {
            int code = Marshal.GetLastWin32Error();
            if (code != 87 || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                throw new InvalidOperationException($"read initial process QoS: {code}");
            Check(!BackgroundQoS.TryEnable(process.Id, started, out _), "unavailable QoS readback blocks writes");
            return false;
        }
        try
        {
            var normal = original;
            normal.ControlMask |= 1;
            normal.StateMask &= ~1u;
            Check(SetProcessInformation(process.Handle, 4, ref normal, size), "known baseline for this process");
            Check(!BackgroundQoS.TryEnable(process.Id, started + 1, out _), "different process lifetime rejected");
            Check(BackgroundQoS.TryEnable(process.Id, started, out var prior), "enable own EcoQoS");
            var tracked = new BackgroundQoS.TrackedPowerState(started, prior);
            Check(!BackgroundQoS.TryEnable(process.Id, started, out _), "existing EcoQoS is not claimed");
            Check(BackgroundQoS.TryRestoreIfSameProcess(process.Id, tracked), "release own EcoQoS");
            var restored = new BackgroundQoS.ProcessPowerState { Version = 1 };
            Check(GetProcessInformation(process.Handle, 4, ref restored, size) && restored.Equals(normal), "QoS readback");
            Check(BackgroundQoS.TryEnable(process.Id, started, out _) && SetProcessInformation(process.Handle, 4, ref normal, size),
                "application changed its QoS");
            Check(!BackgroundQoS.TryRestoreIfSameProcess(process.Id, tracked), "respect new QoS owner");
        }
        finally { SetProcessInformation(process.Handle, 4, ref original, size); }
        return true;
    }

    public static int Main(string[] args)
    {
        if (args.Length > 1) return 2;
        using var process = Process.GetCurrentProcess();
        using var file = args.Length == 1 ? File.Open(args[0], FileMode.CreateNew, FileAccess.Write) : null;
        string? error = null;
        bool dual = Environment.ProcessorCount == 32, qosReadback = false;
        try
        {
            qosReadback = CheckPower(process);
            if (dual) CheckPlacement(process);
        }
        catch (Exception ex) { error = ex.Message; }
        var result = new { dual, qosReadback, Passed, error };
        if (file != null) JsonSerializer.Serialize(file, result);
        else Console.WriteLine(JsonSerializer.Serialize(result));
        return error == null ? 0 : 1;
    }
}
