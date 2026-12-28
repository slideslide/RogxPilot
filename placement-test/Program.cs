using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using RogxPowerDaemon;

if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
{
    using var placement = new Placement();
    var sample = new PowerSample(Environment.TickCount64, false, false, true, true, 100, null, null, null,
        null, null, null, null, null, null, null, null, null,
        new ActivitySignal(60000, "idle", "test", "office", Environment.ProcessId, false, false, false));
    PlacementResult result = placement.Update(sample, false);
    if (result.Enabled || result.Applied || result.Decision != "Disabled") throw new InvalidOperationException("Disabled contract failed.");
    Console.WriteLine(JsonSerializer.Serialize(new { selfTest = "PASS", result }));
    return;
}

string format = GetArg("--format", "json");
double seconds = double.Parse(GetArg("--seconds", "2"), System.Globalization.CultureInfo.InvariantCulture);
double? watts = TryDouble(GetArg("--watts", ""));
double? cc6 = TryDouble(GetArg("--cc6", ""));
bool useSmu = !Environment.GetCommandLineArgs().Contains("--no-smu", StringComparer.OrdinalIgnoreCase);
string smuDir = GetArg("--smu-dir", @"C:\ProgramData\RogxPowerDaemon");
SmuController? smu = null;
if (useSmu) { Logger.Init(AppContext.BaseDirectory); smu = new SmuController(smuDir); }
var rows = new List<object>();
foreach (string spec in GetMany("--single"))
{
    Cpu cpu = Cpu.Parse(spec);
    var measured = RunWithTelemetry(smu, () => RunOn(cpu, seconds, () => Compute(seconds)));
    rows.Add(new { kind = "single-core", cpu = cpu.ToString(), ccd = cpu.Ccd, durationSeconds = measured.ElapsedSeconds, operations = measured.Value, operationsPerSecond = measured.Value / measured.ElapsedSeconds, watts, cc6, placement = "thread ideal preference", measured.Telemetry });
}
foreach (string spec in GetMany("--pair"))
{
    string[] halves = spec.Split(',', StringSplitOptions.TrimEntries);
    if (halves.Length != 2) throw new ArgumentException("--pair expects GROUP:LP:CCD,GROUP:LP:CCD");
    Cpu left = Cpu.Parse(halves[0]);
    Cpu right = Cpu.Parse(halves[1]);
    var measured = RunWithTelemetry(smu, () => RunPingPong(left, right, seconds));
    var result = measured.Value;
    rows.Add(new { kind = left.Ccd == right.Ccd ? "same-ccd-communication" : "cross-ccd-communication", first = left.ToString(), second = right.ToString(), firstCcd = left.Ccd, secondCcd = right.Ccd, durationSeconds = result.Elapsed, roundTrips = result.RoundTrips, roundTripsPerSecond = result.Elapsed == 0 ? 0 : result.RoundTrips / result.Elapsed, latencyMicroseconds = result.RoundTrips == 0 ? (double?)null : result.Elapsed * 1_000_000 / result.RoundTrips, watts, cc6, placement = "thread ideal preference", measured.Telemetry });
}
if (rows.Count == 0) throw new ArgumentException("Supply one or more --single GROUP:LP:CCD or --pair GROUP:LP:CCD,GROUP:LP:CCD arguments.");
if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("record_json");
    foreach (object row in rows) { string json = JsonSerializer.Serialize(row); string quote = ((char)34).ToString(); Console.WriteLine(quote + json.Replace(quote, quote + quote) + quote); }
}
else Console.WriteLine(JsonSerializer.Serialize(new { schema = "rogx-placement-benchmark-v1", generatedAt = DateTimeOffset.UtcNow, wattMeasurement = watts is null ? "not supplied" : "externally measured average system battery watts", cc6Measurement = cc6 is null ? "not supplied" : "externally measured average hardware CC6 percent", results = rows }, new JsonSerializerOptions { WriteIndented = true }));
smu?.Dispose();

static (T Value, double ElapsedSeconds, object Telemetry) RunWithTelemetry<T>(SmuController? smu, Func<T> benchmark)
{
    using var stop = new CancellationTokenSource();
    var samples = new List<(long Tick, DateTimeOffset Utc, double[] CoreWatts, double[] Cc6)>();
    object gate = new();
    Thread? sampler = null;
    if (smu is not null)
    {
        sampler = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { var sample = smu.ReadCoreAndCc6(); lock (gate) samples.Add((Environment.TickCount64, DateTimeOffset.UtcNow, sample.CoreWatts, sample.Cc6)); }
                catch { }
                if (stop.Token.WaitHandle.WaitOne(250)) break;
            }
        }) { IsBackground = true, Name = "PlacementTelemetry" };
        sampler.Start();
    }
    DateTimeOffset startUtc = DateTimeOffset.UtcNow; long startTick = Environment.TickCount64;
    T value = benchmark();
    long endTick = Environment.TickCount64; DateTimeOffset endUtc = DateTimeOffset.UtcNow;
    stop.Cancel(); sampler?.Join(3000);
    (long Tick, DateTimeOffset Utc, double[] CoreWatts, double[] Cc6)[] captured;
    lock (gate) captured = samples.Where(s => s.Tick >= startTick && s.Tick <= endTick).ToArray();
    double?[] avgPower = Enumerable.Range(0, 16).Select(i => Average(captured.Select(s => s.CoreWatts[i]))).ToArray();
    double?[] avgCc6 = Enumerable.Range(0, 16).Select(i => Average(captured.Select(s => s.Cc6[i]))).ToArray();
    return (value, (endTick - startTick) / 1000.0, new { startUtc, endUtc, startTickCount64 = startTick, endTickCount64 = endTick, smuSamples = captured.Length, corePowerWatts = avgPower, cc6Percent = avgCc6, externalSystemWatts = (double?)null, externalAverageCc6Percent = (double?)null });
}
static double? Average(IEnumerable<double> values) { double[] valid = values.Where(double.IsFinite).ToArray(); return valid.Length == 0 ? null : valid.Average(); }

static string GetArg(string name, string fallback)
{
    int index = Array.FindIndex(Environment.GetCommandLineArgs(), x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < Environment.GetCommandLineArgs().Length ? Environment.GetCommandLineArgs()[index + 1] : fallback;
}
static IEnumerable<string> GetMany(string name)
{
    string[] all = Environment.GetCommandLineArgs();
    for (int i = 0; i < all.Length; i++) if (all[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < all.Length) yield return all[++i];
}
static double? TryDouble(string value) => double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : null;
static long Compute(double seconds)
{
    long count = 0; long stopAt = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency); ulong x = 0x9e3779b97f4a7c15;
    while (Stopwatch.GetTimestamp() < stopAt) { x ^= x >> 12; x ^= x << 25; x ^= x >> 27; x *= 0x2545F4914F6CDD1D; count++; }
    GC.KeepAlive(x); return count;
}
static long RunOn(Cpu cpu, double seconds, Func<long> action)
{
    long result = 0; Exception? error = null;
    var thread = new Thread(() => { try { using var preference = new IdealPreference(cpu); result = action(); } catch (Exception ex) { error = ex; } });
    thread.Start(); thread.Join(); if (error is not null) throw new InvalidOperationException($"CPU preference failed for {cpu}: {error.Message}", error); return result;
}
static (long RoundTrips, double Elapsed) RunPingPong(Cpu first, Cpu second, double seconds)
{
    using var start = new ManualResetEventSlim();
    using var done = new ManualResetEventSlim();
    long rounds = 0; long stopAt = 0; int turn = 0;
    Exception? error = null;
    var a = new Thread(() => { try { using var preference = new IdealPreference(first); start.Wait(); while (Stopwatch.GetTimestamp() < stopAt) { if (Volatile.Read(ref turn) != 0) { Thread.SpinWait(20); continue; } Volatile.Write(ref turn, 1); } } catch (Exception ex) { error = ex; } });
    var b = new Thread(() => { try { using var preference = new IdealPreference(second); start.Wait(); while (Stopwatch.GetTimestamp() < stopAt) { if (Volatile.Read(ref turn) != 1) { Thread.SpinWait(20); continue; } Interlocked.Increment(ref rounds); Volatile.Write(ref turn, 0); } } catch (Exception ex) { error = ex; } finally { done.Set(); } });
    a.Start(); b.Start(); long begin = Stopwatch.GetTimestamp(); stopAt = begin + (long)(seconds * Stopwatch.Frequency); start.Set(); done.Wait(); a.Join(); b.Join();
    if (error is not null) throw new InvalidOperationException($"Pair preference failed: {error.Message}", error);
    return (rounds, (Stopwatch.GetTimestamp() - begin) / (double)Stopwatch.Frequency);
}
internal readonly record struct Cpu(ushort Group, byte Lp, int Ccd)
{
    public static Cpu Parse(string text) { string[] p = text.Split(':'); if (p.Length != 3) throw new ArgumentException("CPU format is GROUP:LP:CCD"); return new(ushort.Parse(p[0]), byte.Parse(p[1]), int.Parse(p[2])); }
    public override string ToString() => $"{Group}:{Lp}:ccd{Ccd}";
}
internal sealed class IdealPreference : IDisposable
{
    private readonly nint _thread;
    private ProcessorNumber _previous;
    private readonly bool _hasPrevious;
    public IdealPreference(Cpu cpu)
    {
        _thread = Native.GetCurrentThread();
        _hasPrevious = Native.GetThreadIdealProcessorEx(_thread, out _previous);
        var target = new ProcessorNumber { Group = cpu.Group, Number = cpu.Lp };
        if (!Native.SetThreadIdealProcessorEx(_thread, ref target, out _)) throw new InvalidOperationException($"SetThreadIdealProcessorEx error {Marshal.GetLastWin32Error()}");
    }
    public void Dispose() { if (_hasPrevious) Native.SetThreadIdealProcessorEx(_thread, ref _previous, out _); }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessorNumber { public ushort Group; public byte Number; public byte Reserved; }
    private static class Native
    {
        [DllImport("kernel32.dll")] internal static extern nint GetCurrentThread();
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetThreadIdealProcessorEx(nint thread, out ProcessorNumber ideal);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetThreadIdealProcessorEx(nint thread, ref ProcessorNumber ideal, out ProcessorNumber previous);
    }
}
namespace RogxPowerDaemon
{
    public sealed partial class SmuController
    {
        public (double[] CoreWatts, double[] Cc6) ReadCoreAndCc6()
        {
            lock (_lock)
            {
                if (!EnsureInit()) throw new InvalidOperationException("SMU_UNAVAILABLE");
                _refreshPt.Invoke(_cpu, null);
                var table = (float[])_tableProp.GetValue(_pt)!;
                if (table.Length < 0xD90 / 4) throw new InvalidDataException($"Power table too short for CC6 at 0xD50. Bytes={table.Length * 4:X}");
                var power = new double[16];
                var cc6 = new double[16];
                for (int i = 0; i < 16; i++)
                {
                    power[i] = table[0xB90 / 4 + i];
                    cc6[i] = table[0xD50 / 4 + i];
                }
                return (power, cc6);
            }
        }
    }
}
