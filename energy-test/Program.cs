using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Windows is required."); return 2; }
if (args is ["--replay", string input])
{
    var raw = JsonSerializer.Deserialize<Report>(File.ReadAllText(input)) ?? throw new InvalidDataException();
    var normalized = raw.Samples.Select(s => s with { RateMilliwatts = BatterySampler.Normalize(s.RateMilliwatts) }).ToList();
    var corrected = raw with { SchemaVersion = 2, Samples = normalized, Battery = Energy(normalized, 0, long.MaxValue) };
    Console.WriteLine(JsonSerializer.Serialize(corrected, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
if (!Options.Parse(args, out var options, out string? error))
{ Console.Error.WriteLine(error); Console.Error.WriteLine("Usage: dotnet run --project energy-test/EnergyTest.csproj -- --duration-seconds 30 [--output result.json]"); return 2; }

var samples = new List<BatterySample>(); var sampler = new BatterySampler();
using var stop = new CancellationTokenSource();
long start = Stopwatch.GetTimestamp();
Task sampling = Sample(sampler, samples, stop.Token);
var fixedWork = Fixed(5_000_000);
var concurrency = Concurrent(4, 1_000_000);
var response = await SmallTasks(options.Seconds, stop.Token);
stop.Cancel(); await sampling;
long end = Stopwatch.GetTimestamp();
var report = new Report(2, DateTimeOffset.UtcNow - Stopwatch.GetElapsedTime(start, end), options.Seconds,
    Stopwatch.GetElapsedTime(start, end).TotalSeconds, 1000,
    "Battery counters often update about every 10 seconds. One-second polling is not one-second sensor resolution.",
    Energy(samples, start, end), response, fixedWork, concurrency, samples);
string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
if (options.Output is null) Console.WriteLine(json);
else { string path = Path.GetFullPath(options.Output); Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllTextAsync(path, json); Console.WriteLine("JSON report written to " + path); }
return 0;

static async Task Sample(BatterySampler sampler, List<BatterySample> samples, CancellationToken token)
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    try { do { lock (samples) samples.Add(sampler.Read(Stopwatch.GetTimestamp())); } while (await timer.WaitForNextTickAsync(token)); }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
}
static ulong Work(long start, int count)
{
    ulong hash = 14695981039346656037UL;
    for (int i = 0; i < count; i++) { hash ^= unchecked((ulong)(start + i) + 0x9E3779B97F4A7C15UL); hash *= 1099511628211UL; hash ^= hash >> 29; }
    return hash;
}
static FixedResult Fixed(int count)
{ long t = Stopwatch.GetTimestamp(); ulong sum = Work(0, count); double seconds = Stopwatch.GetElapsedTime(t).TotalSeconds; return new(count, seconds, count / seconds, sum); }
static ConcurrencyResult Concurrent(int workers, int each)
{
    long t = Stopwatch.GetTimestamp(); ulong expected = 0;
    for (int i = 0; i < workers; i++) expected = unchecked(expected + Work((long)i * each, each));
    double serial = Stopwatch.GetElapsedTime(t).TotalSeconds; ulong[] parts = new ulong[workers]; t = Stopwatch.GetTimestamp();
    Parallel.For(0, workers, i => parts[i] = Work((long)i * each, each));
    ulong actual = 0; foreach (ulong x in parts) actual = unchecked(actual + x);
    return new(workers, each * workers, serial, Stopwatch.GetElapsedTime(t).TotalSeconds, expected, actual, expected == actual);
}
static async Task<ResponseResult> SmallTasks(int seconds, CancellationToken token)
{
    var latencies = new List<double>(); var tasks = new List<Task>(); int id = 0; long start = Stopwatch.GetTimestamp();
    long end = start + (long)(seconds * (double)Stopwatch.Frequency);
    while (Stopwatch.GetTimestamp() < end)
    {
        long scheduled = Stopwatch.GetTimestamp(); int current = id++;
        tasks.Add(Task.Run(() => { GC.KeepAlive(Work((long)current * 50_000, 50_000)); lock (latencies) latencies.Add(Stopwatch.GetElapsedTime(scheduled).TotalMilliseconds); }, token));
        await Task.Delay(100, token);
    }
    await Task.WhenAll(tasks); double[] values; lock (latencies) values = latencies.ToArray();
    double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
    return new("50000 integer iterations, scheduled every 100ms", values.Length, elapsed, values.Length / elapsed,
        new(Percentile(values, .50), Percentile(values, .90), Percentile(values, .95), Percentile(values, .99), values.Length == 0 ? null : values.Max()));
}
static double? Percentile(double[] source, double p)
{ if (source.Length == 0) return null; double[] v = (double[])source.Clone(); Array.Sort(v); return v[Math.Clamp((int)Math.Ceiling(p * v.Length) - 1, 0, v.Length - 1)]; }
static EnergyInterval Energy(List<BatterySample> samples, long start, long end)
{
    BatterySample[] v; lock (samples) v = samples.Where(x => x.Timestamp >= start && x.Timestamp <= end).ToArray();
    double[] rates = v.Where(x => x.RateMilliwatts is > 0).Select(x => x.RateMilliwatts!.Value / 1000.0).ToArray();
    uint? first = v.FirstOrDefault(x => x.RemainingMWh.HasValue)?.RemainingMWh, last = v.LastOrDefault(x => x.RemainingMWh.HasValue)?.RemainingMWh;
    double? used = first.HasValue && last.HasValue && last <= first ? (first.Value - last.Value) / 1000.0 : null;
    string note = used.HasValue ? "Estimated from capacity delta; approximately 10-second counter updates quantize the result." : "Wh unavailable because capacity is missing, unchanged, or increased. No estimate from percent.";
    return new(v.Length, v.FirstOrDefault()?.Percent, v.LastOrDefault()?.Percent, first, last, used,
        rates.Length == 0 ? null : rates.Average(), rates.Length == 0 ? null : rates.Max(), note);
}

internal sealed class BatterySampler
{
    public static uint? Normalize(uint? raw)
    {
        if (raw is null or uint.MaxValue) return null;
        long rate = Math.Abs((long)unchecked((int)raw.Value));
        return rate is > 0 and < 500000 ? (uint)rate : null;
    }
    [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, int inputLength, out BatteryState output, int outputLength);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [StructLayout(LayoutKind.Sequential)] private struct BatteryState { public byte AcOn, Present, Charging, Discharging; public uint Spare; public uint MaxMWh, RemainingMWh, RateMilliwatts, EstimatedTime, Alert1, Alert2; }
    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte Ac, Flags, Percent, Reserved; public uint LifeTime, FullLifeTime; }
    public BatterySample Read(long tick)
    {
        bool p = GetSystemPowerStatus(out var ps); uint rc = CallNtPowerInformation(5, IntPtr.Zero, 0, out var b, Marshal.SizeOf<BatteryState>()); bool ok = rc == 0 && b.Present != 0;
        return new(tick, DateTimeOffset.UtcNow, p ? ps.Ac : null, p && ps.Percent != 255 ? ps.Percent : null,
            ok ? b.RemainingMWh : null, ok ? b.MaxMWh : null, ok && b.Discharging != 0 ? Normalize(b.RateMilliwatts) : null,
            ok ? b.Charging != 0 : null, ok ? b.Discharging != 0 : null, p, rc == 0 ? b.Present != 0 : null, rc);
    }
}
internal sealed record Options(int Seconds, string? Output)
{
    public static bool Parse(string[] args, out Options result, out string? error)
    {
        int seconds = 30; string? output = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--duration-seconds" && i + 1 < args.Length && int.TryParse(args[++i], out int n)) seconds = n;
            else if (args[i] == "--output" && i + 1 < args.Length) output = args[++i];
            else { result = new(seconds, output); error = "Unknown or incomplete argument: " + args[i]; return false; }
        }
        if (seconds is < 20 or > 40) { result = new(seconds, output); error = "Duration must be between 20 and 40 seconds."; return false; }
        result = new(seconds, output); error = null; return true;
    }
}
internal sealed record BatterySample(long Timestamp, DateTimeOffset Utc, byte? AcLineStatus, byte? Percent, uint? RemainingMWh, uint? MaximumMWh, uint? RateMilliwatts, bool? Charging, bool? Discharging, bool PowerStatusRead, bool? BatteryPresent, uint BatteryApiStatus);
internal sealed record EnergyInterval(int SampleCount, byte? StartPercent, byte? EndPercent, uint? StartRemainingMWh, uint? EndRemainingMWh, double? EstimatedUsedWh, double? MeanDischargeWatts, double? PeakDischargeWatts, string ErrorNote);
internal sealed record Latency(double? P50, double? P90, double? P95, double? P99, double? Maximum);
internal sealed record ResponseResult(string Task, int Count, double Seconds, double TasksPerSecond, Latency LatencyMs);
internal sealed record FixedResult(int Iterations, double Seconds, double IterationsPerSecond, ulong Checksum);
internal sealed record ConcurrencyResult(int Workers, int Iterations, double SerialSeconds, double ParallelSeconds, ulong ExpectedChecksum, ulong ActualChecksum, bool ChecksumMatch);
internal sealed record Report(int SchemaVersion, DateTimeOffset StartedUtc, int DurationSecondsRequested, double DurationSecondsObserved, int SamplingIntervalMilliseconds, string BatteryNote, EnergyInterval Battery, ResponseResult SmallTasks, FixedResult FixedWork, ConcurrencyResult Concurrency, IReadOnlyList<BatterySample> Samples);
