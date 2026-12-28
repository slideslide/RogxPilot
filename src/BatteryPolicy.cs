using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

public enum LoadTier { Fixed, Idle, Light, Work, Compute, Graphics }

// Only publish the targets needed by the scene picker. Dynamic limits come from the active tier.
internal sealed record SceneSummary(bool Dynamic, bool Fallback, int? SplW, int? SpptW, int? FpptW, int? Epp)
{
    public static Dictionary<string, SceneSummary> From(DaemonConfig config)
    {
        var result = new Dictionary<string, SceneSummary>();
        foreach (string key in DaemonConfig.BuildDefaultScenarios().Keys)
        {
            bool fallback = !config.Scenarios.TryGetValue(key, out var profile);
            if (fallback) profile = config.Scenarios[key.Replace("_PD_", "_AC_")];
            result[key] = config.AdaptiveBattery && key.EndsWith("_BAT_Open", StringComparison.Ordinal)
                ? new SceneSummary(true, false, null, null, null, null)
                : new SceneSummary(false, fallback, profile.SplW, profile.SpptW, profile.FpptW, profile.Epp);
        }
        return result;
    }
}

public sealed class BatteryPolicy
{
    public LoadTier Tier { get; private set; }
    private long _lowerSince;
    private LoadTier _highestDuringDelay;
    private int _gpuSamples;

    public static string Scenario(bool away, string source, bool open) =>
        $"{(away ? "Away" : "Home")}_{source}_{(open ? "Open" : "Closed")}";

    public LoadTier Select(bool enabled, double? cpu, double? gpu, long now, double? compute = null)
    {
        if (!enabled)
        {
            _gpuSamples = 0;
            _lowerSince = 0;
            return Tier = LoadTier.Fixed;
        }
        _gpuSamples = gpu >= 40 || compute >= 65 ? Math.Min(2, _gpuSamples + 1) : 0;
        LoadTier request = _gpuSamples >= 2 ? LoadTier.Graphics
            : cpu >= 18 ? LoadTier.Compute
            : cpu == null || cpu >= 7 || gpu >= 18 || compute >= 50 ? LoadTier.Work
            : cpu >= 2 || gpu >= 6 ? LoadTier.Light : LoadTier.Idle;
        if (request >= Tier)
        {
            _lowerSince = 0;
            return Tier = request;
        }
        if (_lowerSince == 0)
        {
            _lowerSince = now;
            _highestDuringDelay = request;
        }
        if (request > _highestDuringDelay) _highestDuringDelay = request;
        if (now - _lowerSince >= 20000)
        {
            _lowerSince = 0;
            Tier = _highestDuringDelay;
        }
        return Tier;
    }

    public static ScenarioProfile Resolve(ScenarioProfile source, LoadTier tier, int percent)
    {
        if (tier == LoadTier.Fixed) return source;
        var p = source.Copy();
        (p.SplW, p.SpptW, p.FpptW, p.Epp) = tier switch
        {
            LoadTier.Idle => (12, 16, 25, 90),
            LoadTier.Light => (15, 22, 32, 82),
            LoadTier.Work => (18, 26, 38, 75),
            LoadTier.Compute => (24, 32, 42, 65),
            LoadTier.Graphics => (28, 35, 45, 60),
            _ => throw new ArgumentOutOfRangeException(nameof(tier))
        };
        if (percent is >= 0 and <= 20)
        {
            p.Epp = Math.Min(100, p.Epp + 10);
            p.SplW = Math.Min(p.SplW, 18);
            p.SpptW = Math.Min(p.SpptW, 26);
            p.FpptW = Math.Min(p.FpptW, 35);
        }
        return p;
    }
}

// Only collect counters while active on battery. CPU is machine-wide, GPU is
// the busiest 3D/compute engine aggregated across its client processes.
internal sealed class LoadSampler : IDisposable
{
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("pdh.dll")]
    private static extern uint PdhOpenQueryW(IntPtr source, UIntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr data);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public IntPtr Name; public uint Status; public double Value; }
    private ulong _idle, _total;
    private IntPtr _query, _counter, _buffer;
    private uint _capacity;
    private bool _primed;

    public LoadSampler()
    {
        if (PdhOpenQueryW(IntPtr.Zero, UIntPtr.Zero, out _query) != 0 ||
            PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", UIntPtr.Zero, out _counter) != 0)
            Logger.Warn("GPU Engine counter unavailable, using CPU demand");
    }

    public double? ReadCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        ulong total = kernel + user;
        double? value = null;
        if (_total > 0 && total > _total && idle >= _idle)
            value = Math.Clamp(100 - 100.0 * (idle - _idle) / (total - _total), 0, 100);
        _idle = idle;
        _total = total;
        return value;
    }

    public double? ComputeBusy { get; private set; }
    public double? VideoBusy { get; private set; }
    public double? ReadGpu()
    {
        ComputeBusy = null;
        VideoBusy = null;
        if (_counter == IntPtr.Zero || PdhCollectQueryData(_query) != 0)
        {
            _primed = false;
            return null;
        }
        if (!_primed)
        {
            _primed = true;
            return null;
        }
        const uint formatDouble = 0x200;
        uint size = _capacity;
        uint status = PdhGetFormattedCounterArrayW(_counter, formatDouble, ref size, out var count, _buffer);
        if (status == 0x800007D2 && size > _capacity && size < 16 * 1024 * 1024)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _capacity = size;
            _buffer = Marshal.AllocHGlobal((int)size);
            status = PdhGetFormattedCounterArrayW(_counter, formatDouble, ref size, out count, _buffer);
        }
        if (status != 0 || count == 0) return null;
        int stride = Marshal.SizeOf<Item>();
        var usage = new EngineUsage();
        for (int i = 0; i < count; i++)
        {
            var item = Marshal.PtrToStructure<Item>(_buffer + i * stride);
            if (item.Status > 1 || (item.Value == 0 && usage.AllObserved)) continue;
            usage.Add(Marshal.PtrToStringUni(item.Name), item.Value);
        }
        VideoBusy = usage.Video;
        ComputeBusy = usage.Compute;
        return usage.Graphics;
    }

    // Valid zeroes establish the presence of an engine. Failed counters stay unknown.
    internal sealed class EngineUsage
    {
        private readonly Dictionary<string, double> _busy = new(StringComparer.OrdinalIgnoreCase);
        public double? Graphics { get; private set; }
        public double? Video { get; private set; }
        public double? Compute { get; private set; }
        public bool AllObserved => Graphics.HasValue && Video.HasValue && Compute.HasValue;

        public void Add(string name, double value)
        {
            if (string.IsNullOrEmpty(name) || !double.IsFinite(value) || value is < 0 or > 100) return;
            int start = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            int kind = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (start < 0 || kind <= start) return;
            var type = name.AsSpan(kind + "_engtype_".Length);
            double total = 0;
            if (value > 0)
            {
                string engine = name[start..kind];
                total = Math.Min(100, _busy.GetValueOrDefault(engine) + value);
                _busy[engine] = total;
            }
            if (type.StartsWith("3D", StringComparison.OrdinalIgnoreCase)) Graphics = Math.Max(Graphics ?? 0, total);
            else if (type.StartsWith("Video", StringComparison.OrdinalIgnoreCase)) Video = Math.Max(Video ?? 0, total);
            else if (type.StartsWith("Compute", StringComparison.OrdinalIgnoreCase)) Compute = Math.Max(Compute ?? 0, total);
        }
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _query = _counter = _buffer = IntPtr.Zero;
    }
}
