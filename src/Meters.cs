using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

// Wall time describes the sample for consumers. Scheduling never depends on the wall clock.
internal sealed class MeterClock
{
    private long? _previousMs, _lastReadMs;
    private DateTime _previousUtc;
    private string _source;

    public (bool Due, bool Reset) Step(long nowMs, DateTime nowUtc, string source, bool resumed)
    {
        long elapsed = nowMs - (_previousMs ?? nowMs);
        bool reset = resumed || _source != source || elapsed is < 0 or > 25000 ||
            Math.Abs((nowUtc - _previousUtc).TotalMilliseconds - elapsed) > 3000;
        _source = source;
        _previousMs = nowMs;
        _previousUtc = nowUtc;
        bool due = reset || !_lastReadMs.HasValue || nowMs - _lastReadMs.Value >= 10000;
        if (due) _lastReadMs = nowMs;
        return (due, reset);
    }
}

internal sealed class FramePowerHistory
{
    private readonly Queue<BatteryMeter> _recent = new();
    private long _lastRead;

    public void Reset()
    {
        _recent.Clear();
        _lastRead = 0;
    }

    public void Read(long now, BatteryMeter current)
    {
        if (current?.SampleMs > _lastRead && now - current.SampleMs is >= 0 and <= 250) Add(current);
        else if (now - _lastRead >= 800)
        {
            _lastRead = now;
            Add(BatteryMeter.Read(false));
        }
    }

    internal void Add(BatteryMeter reading)
    {
        if (reading is not { Quality: "valid", Online: false, Discharging: true, Watts: > 0 and <= 150 })
        {
            _recent.Clear();
            return;
        }
        if (_recent.Count > 0 && reading.SampleMs <= _recent.Last().SampleMs) return;
        _lastRead = reading.SampleMs;
        if (_recent.Count == 8) _recent.Dequeue();
        _recent.Enqueue(reading);
    }

    public BatteryMeter At(long frameMs, long stableSince)
    {
        BatteryMeter latest = null;
        foreach (var meter in _recent)
        {
            if (meter.SampleMs > frameMs) break;
            if (meter.SampleMs >= stableSince && frameMs - meter.SampleMs <= 2000) latest = meter;
        }
        return latest;
    }
}

internal sealed record TrendPoint(DateTime SampledUtc, long SampleMs, string Source, double? Watts, string Tier,
    double? RemainingWh, double? FullWh);

internal sealed record SensorSample
{
    public const uint SupportedRevision = 0x64020C;
    public const int SupportedBytes = 0x1028;
    public string Source => "ZenStates.PowerTable";
    public string Domain => "apu";
    public object Units => new { CoreWatts = "W", PackageWatts = "W", CorePower = "W", Temp = "°C", GfxTempC = "°C",
        C0 = "%", C1 = "%", Cc6 = "%", CoreCc6 = "%", GfxMHz = "MHz", FastLimitW = "W", SlowLimitW = "W" };
    public uint TableRevision => SupportedRevision;
    public int TableBytes => SupportedBytes;
    public long SampleId => SampleMs;
    public long SampleMs { get; init; } = Environment.TickCount64;
    public DateTime SampledUtc { get; init; } = DateTime.UtcNow;
    public int ValidMs => 18000;
    public double? CoreWatts { get; init; }
    public double? PackageWatts { get; init; }
    public double? Cc6 { get; init; }
    public double?[] CoreCc6 { get; init; }
    public double?[] CorePower { get; init; }
    public double? GfxMHz { get; init; }
    public double? GfxTempC { get; init; }
    public double? Temp { get; init; }
    public double? C0 { get; init; }
    public double? C1 { get; init; }
    public double? FastLimitW { get; init; }
    public double? SlowLimitW { get; init; }
    public string Quality => CoreWatts.HasValue && PackageWatts.HasValue && Cc6.HasValue && Temp.HasValue &&
        GfxMHz.HasValue && GfxTempC.HasValue ? "valid" : "partial";
    public string Reason => Quality == "valid" ? null : "out_of_range_or_missing";
    // The GFX voltage/power labels conflict at 0x54C on this table. Neither is a verified power source.
    public double? GpuWatts => null;
    public string GpuSource => null;
    public string GpuQuality => "unverified";
    public string GpuReason => "ambiguous_mapping";
    public double? SocWatts => null;
    public string SocSource => null;
    public string SocQuality => "unverified";
    public string SocReason => "no_verified_domain";

    internal static bool Supported(float[] table, uint revision) =>
        revision == SupportedRevision && table?.Length == SupportedBytes / sizeof(float);

    public static SensorSample Parse(float[] table, uint revision)
    {
        if (!Supported(table, revision)) return null;
        double? Read(int offset, double min, double max, int precision = 1)
        {
            double raw = table[offset / sizeof(float)];
            return raw >= min && raw <= max ? Math.Round(raw, precision) : null;
        }
        var power = new double?[16];
        var deep = new double?[16];
        double activeSum = 0, lightSum = 0, totalPower = 0;
        for (int i = 0; i < power.Length; i++)
        {
            int delta = i * sizeof(float);
            power[i] = Read(0xB90 + delta, 0, 100, 4);
            if (power[i].HasValue) totalPower += table[0xB90 / sizeof(float) + i];
            double? active = Read(0xCD0 + delta, 0, 100.5, 4);
            double? light = Read(0xD10 + delta, 0, 100.5, 4);
            double? idle = Read(0xD50 + delta, 0, 100.5, 4);
            if (active + light + idle is not double sum || Math.Abs(sum - 100) > 1) continue;
            deep[i] = idle;
            activeSum += active.Value;
            lightSum += light.Value;
        }
        bool allStates = Array.TrueForAll(deep, n => n.HasValue);
        return new SensorSample
        {
            CorePower = power, CoreCc6 = deep,
            CoreWatts = Array.TrueForAll(power, n => n.HasValue) ? Math.Round(totalPower, 3) : null,
            Cc6 = allStates ? Math.Round(deep.Average().Value, 2) : null,
            C0 = allStates ? Math.Round(activeSum / 16, 2) : null,
            C1 = allStates ? Math.Round(lightSum / 16, 2) : null,
            PackageWatts = Read(0x00C, .001, 300, 3),
            FastLimitW = Read(0x008, 1, 300), SlowLimitW = Read(0x010, 1, 300),
            Temp = Read(0x04C, 1, 125), GfxTempC = Read(0x550, 1, 125), GfxMHz = Read(0x558, 0, 5000)
        };
    }
}

internal sealed record BatteryMeter(double? Watts, double RemainingWh, double FullWh, double? ChargeWatts, DateTime SampledUtc)
{
    public string Source => "SystemBatteryState";
    public string Domain => "battery_terminal";
    public string Unit => "W";
    public long SampleId => SampleMs;
    public long SampleMs { get; init; } = Environment.TickCount64;
    public int ValidMs => 18000;
    public int RawRateMw { get; init; }
    public bool Online { get; init; }
    public bool Charging { get; init; }
    public bool Discharging { get; init; }
    public string Reason { get; init; }
    public string Quality => Reason == null ? "valid" : "invalid";
    public string Direction => Reason != null ? "unknown" : Charging ? "charging" : Discharging ? "discharging" : "idle";

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryState
    {
        public byte Online, Present, Charging, Discharging;
        public uint Spare, Full, Remaining;
        public int Rate;
        public uint Time, AlertOne, AlertTwo;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int info, IntPtr input, int length, out BatteryState state, int outputLength);

    public static BatteryMeter Read(bool online)
    {
        if (CallNtPowerInformation(5, IntPtr.Zero, 0, out var state, Marshal.SizeOf<BatteryState>()) != 0) return null;
        return Parse(online, state.Online != 0, state.Present != 0, state.Charging != 0, state.Discharging != 0,
            state.Full, state.Remaining, state.Rate);
    }

    internal static BatteryMeter Parse(bool expectedOnline, bool online, bool present, bool charging,
        bool discharging, uint full, uint remaining, int rate)
    {
        if (!present || online != expectedOnline || full is < 1000 or > 150000 || remaining > full) return null;
        double magnitude = Math.Abs((double)rate) / 1000;
        string reason = null;
        if (charging && (!online || discharging)) reason = "conflicting_flags";
        else if (rate is int.MinValue or -1 || magnitude > 250) reason = "invalid_rate";
        else if (charging && rate < 0 || discharging && rate > 0) reason = "unexpected_sign";
        else if (!charging && !discharging && rate != 0) reason = "missing_direction";
        else if ((!online && !discharging) || (charging || discharging) && rate == 0) reason = "waiting_for_rate";
        return new BatteryMeter(reason == null && discharging ? magnitude : null, remaining / 1000.0, full / 1000.0,
            reason == null && charging ? magnitude : null, DateTime.UtcNow)
        {
            Online = online, Charging = charging, Discharging = discharging, RawRateMw = rate, Reason = reason
        };
    }
}
