using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

internal static class Program
{
    private const int CoreCount = 16;
    private const int BatchIterations = 2048;
    private static readonly BigInteger Mask = (BigInteger.One << 512) - BigInteger.One;
    private static readonly BigInteger Addend = new BigInteger(0x9E3779B97F4A7C15UL);

    private static int Main(string[] args)
    {
        try
        {
            int duration = IntOption(args, "--duration-seconds", 2, 1, 3600);
            int co = IntOption(args, "--expected-co", -30, -35, -30);
            int[] offsets = OffsetOption(args, co);
            string scenario = StringOption(args, "--scenario", "unspecified");
            string appliedCoStatus = StringOption(args, "--applied-co-status", "not-read");
            string output = StringOption(args, "--output", Path.Combine(AppContext.BaseDirectory, "co-core-report.json"));
            if (!OperatingSystem.IsWindows() || !X86Base.IsSupported)
                throw new PlatformNotSupportedException("Requires x64 Windows and CPUID support.");
            if (!Native.GetSystemPowerStatus(out var power) || power.AcLineStatus != 1)
                throw new InvalidOperationException($"AC required. AcLineStatus={power.AcLineStatus}.");

            var report = new Report
            {
                StartedUtc = DateTimeOffset.UtcNow,
                Machine = Environment.MachineName,
                Cpu = CpuBrand(),
                ExpectedCo = co,
                ExpectedOffsets = offsets,
                Scenario = scenario,
                AppliedCoStatus = appliedCoStatus,
                DurationSecondsPerCore = duration,
                AcPowerOnline = true,
                Mapping = new(),
                Results = new(),
                WheaBefore = ReadWhea()
            };
            var reference = OnLp(0, () =>
            {
                var map = ReadCurrentApicId();
                if (map.Error != null || map.Group != 0 || map.Lp != 0)
                    throw new InvalidOperationException($"LP0 affinity verification failed. Group={map.Group}, LP={map.Lp}, error={map.Error}");
                return (map.ApicId, Digest());
            });
            report.ReferenceDigest = reference.Item2;

            for (int core = 0; core < CoreCount; core++)
            {
                int lp = checked(core * 2);
                var execution = OnLp(lp, () =>
                {
                    var map = ReadCurrentApicId();
                    var mapped = new Mapping { Core = core, LogicalProcessor = lp, Group = map.Group, ObservedLp = map.Lp, ApicId = map.ApicId, Error = map.Error };
                    if (map.Error != null || map.Group != 0 || map.Lp != lp)
                    return new CoreExecution(mapped, new Result { Core = core, LogicalProcessor = lp, ApicId = map.ApicId, ExpectedCo = offsets[core], Error = map.Error ?? $"Affinity mismatch, ran on group {map.Group}, LP {map.Lp}.", Passed = false });
                    return new CoreExecution(mapped, RunCore(core, lp, map.ApicId, offsets[core], report.ReferenceDigest, duration));
                });
                report.Mapping.Add(execution.Mapping);
                report.Results.Add(execution.Result);
            }

            report.WheaAfter = ReadWhea();
            var beforeIds = report.WheaBefore.Events.Select(e => e.RecordId).ToHashSet();
            report.NewWhea = report.WheaAfter.Events.Where(e => !beforeIds.Contains(e.RecordId)).ToList();
            report.FinishedUtc = DateTimeOffset.UtcNow;
            bool apicMappingUnique = report.Mapping.Count == CoreCount &&
                report.Mapping.All(m => m.Error == null && m.ApicId.HasValue && m.Group == 0 && m.ObservedLp == m.LogicalProcessor) &&
                report.Mapping.Select(m => m.ApicId).Distinct().Count() == CoreCount;
            report.Passed = apicMappingUnique && report.Results.Count == CoreCount && report.Results.All(r => r.Passed) &&
                report.WheaBefore.Error == null && report.WheaAfter.Error == null && report.NewWhea.Count == 0;
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            File.WriteAllText(output, json, new UTF8Encoding(false));
            Console.WriteLine(json);
            Console.WriteLine("REPORT=" + Path.GetFullPath(output));
            return report.Passed ? 0 : 2;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static (uint? ApicId, ushort Group, int Lp, string? Error) ReadCurrentApicId()
    {
        Native.GetCurrentProcessorNumberEx(out var current);
        var cpuid = X86Base.CpuId(0xB, 0);
        if (cpuid.Ebx == 0) return (null, current.Group, current.Number, "CPUID leaf 0xB unavailable.");
        return (unchecked((uint)cpuid.Edx), current.Group, current.Number, null);
    }

    private static T OnLp<T>(int lp, Func<T> action)
    {
        if (lp is < 0 or > 63) throw new ArgumentOutOfRangeException(nameof(lp), "Expected processor group 0, LP 0..63.");
        var affinity = new Native.GroupAffinity { Mask = (UIntPtr)(1UL << lp), Group = 0 };
        if (!Native.SetThreadGroupAffinity(Native.GetCurrentThread(), ref affinity, out var old))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"Bind LP {lp} failed.");
        try
        {
            return action();
        }
        finally { Native.SetThreadGroupAffinity(Native.GetCurrentThread(), ref old, out _); }
    }

    private static string Digest()
    {
        BigInteger value = new BigInteger(0x6A09E667F3BCC909UL);
        for (int i = 0; i < BatchIterations; i++) value = (value * value + Addend + (uint)i) & Mask;
        return Convert.ToHexString(SHA256.HashData(value.ToByteArray(isUnsigned: true, isBigEndian: true)));
    }

    private static Result RunCore(int core, int lp, uint? apicId, int expectedCo, string referenceDigest, int durationSeconds)
    {
        var result = new Result { Core = core, LogicalProcessor = lp, ApicId = apicId, ExpectedCo = expectedCo, StartedUtc = DateTimeOffset.UtcNow };
        var watch = Stopwatch.StartNew();
        var before = ReadCurrentApicId();
        if (before.Error != null || before.Group != 0 || before.Lp != lp || before.ApicId != apicId)
        {
            result.Error = $"Pre-load binding/APIC mismatch. Group={before.Group}, LP={before.Lp}, APIC={before.ApicId}, error={before.Error}.";
            result.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return result;
        }
        try
        {
            while (watch.Elapsed < TimeSpan.FromSeconds(durationSeconds))
            {
                string digest = Digest();
                result.Batches++;
                result.LastDigest = digest;
                if (!String.Equals(digest, referenceDigest, StringComparison.Ordinal))
                {
                    result.Error = $"Calculation mismatch at batch {result.Batches}.";
                    break;
                }
            }
        }
        catch (Exception ex) { result.Error = ex.ToString(); }
        var after = ReadCurrentApicId();
        if (after.Error != null || after.Group != 0 || after.Lp != lp || after.ApicId != apicId)
            result.Error ??= $"Post-load binding/APIC mismatch. Group={after.Group}, LP={after.Lp}, APIC={after.ApicId}, error={after.Error}.";
        result.ElapsedMilliseconds = watch.ElapsedMilliseconds;
        result.Passed = result.Error == null && result.Batches > 0;
        return result;
    }

    private static string CpuBrand()
    {
        byte[] bytes = new byte[48];
        for (int i = 0; i < 3; i++)
        {
            var v = X86Base.CpuId(unchecked((int)(0x80000002u + (uint)i)), 0);
            Buffer.BlockCopy(BitConverter.GetBytes(v.Eax), 0, bytes, i * 16, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(v.Ebx), 0, bytes, i * 16 + 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(v.Ecx), 0, bytes, i * 16 + 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(v.Edx), 0, bytes, i * 16 + 12, 4);
        }
        return Encoding.ASCII.GetString(bytes).Trim('\0', ' ');
    }

    private static Whea ReadWhea()
    {
        var snapshot = new Whea { CapturedUtc = DateTimeOffset.UtcNow, Events = new() };
        using var p = new Process { StartInfo = new ProcessStartInfo("wevtutil.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        foreach (string arg in new[] { "qe", "System", "/q:*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger']]]", "/rd:true", "/c:128", "/f:xml" }) p.StartInfo.ArgumentList.Add(arg);
        p.Start(); string xml = p.StandardOutput.ReadToEnd(); string error = p.StandardError.ReadToEnd(); p.WaitForExit();
        if (p.ExitCode != 0) { snapshot.Error = $"wevtutil exit {p.ExitCode}: {error}"; return snapshot; }
        if (String.IsNullOrWhiteSpace(xml)) return snapshot;
        try
        {
            foreach (var ev in XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "Event"))
            {
                var system = ev.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
                if (system == null) continue;
                string? id = system.Elements().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value;
                string? time = system.Elements().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
                string? record = system.Elements().FirstOrDefault(e => e.Name.LocalName == "EventRecordID")?.Value;
                snapshot.Events.Add(new WheaEvent { EventId = id, TimeUtc = DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null, RecordId = long.TryParse(record, out long n) ? n : -1 });
            }
        }
        catch (Exception ex) { snapshot.Error = ex.Message; }
        return snapshot;
    }

    private static int IntOption(string[] args, string name, int fallback, int min, int max)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return fallback;
        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out int n) || n < min || n > max) throw new ArgumentException($"{name} must be {min}..{max}.");
        return n;
    }
    private static int[] OffsetOption(string[] args, int fallback)
    {
        string? value = StringOption(args, "--offsets", "");
        if (String.IsNullOrWhiteSpace(value)) return Enumerable.Repeat(fallback, CoreCount).ToArray();
        int[] offsets = value.Split(',').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        if (offsets.Length != CoreCount || offsets.Any(item => item is < -35 or > -30))
            throw new ArgumentException("--offsets requires exactly 16 comma-separated values in the -35..-30 range.");
        return offsets;
    }
    private static string StringOption(string[] args, string name, string fallback)
    { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
}

internal sealed record CoreExecution(Mapping Mapping, Result Result);
internal sealed class Report
{
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset FinishedUtc { get; set; }
    public string Machine { get; set; } = "";
    public string Cpu { get; set; } = "";
    public int ExpectedCo { get; set; }
    public int[] ExpectedOffsets { get; set; } = Array.Empty<int>();
    public string Scenario { get; set; } = "";
    public string AppliedCoStatus { get; set; } = "";
    public int DurationSecondsPerCore { get; set; }
    public bool AcPowerOnline { get; set; }
    public string ReferenceDigest { get; set; } = "";
    public List<Mapping> Mapping { get; set; } = new();
    public List<Result> Results { get; set; } = new();
    public Whea WheaBefore { get; set; } = new();
    public Whea WheaAfter { get; set; } = new();
    public List<WheaEvent> NewWhea { get; set; } = new();
    public bool Passed { get; set; }
}
internal sealed class Mapping { public int Core { get; set; } public int LogicalProcessor { get; set; } public ushort Group { get; set; } public int ObservedLp { get; set; } public uint? ApicId { get; set; } public string? Error { get; set; } }
internal sealed class Result { public int Core { get; set; } public int LogicalProcessor { get; set; } public uint? ApicId { get; set; } public int ExpectedCo { get; set; } public DateTimeOffset StartedUtc { get; set; } public int Batches { get; set; } public long ElapsedMilliseconds { get; set; } public string? LastDigest { get; set; } public string? Error { get; set; } public bool Passed { get; set; } }
internal sealed class Whea { public DateTimeOffset CapturedUtc { get; set; } public List<WheaEvent> Events { get; set; } = new(); public string? Error { get; set; } }
internal sealed class WheaEvent { public string? EventId { get; set; } public DateTimeOffset? TimeUtc { get; set; } public long RecordId { get; set; } }

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct GroupAffinity { public UIntPtr Mask; public ushort Group; public ushort R0; public ushort R1; public ushort R2; }
    [StructLayout(LayoutKind.Sequential)] internal struct ProcessorNumber { public ushort Group; public byte Number; public byte Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct PowerStatus { public byte AcLineStatus; public byte BatteryFlag; public byte BatteryPercent; public byte SystemStatusFlag; public uint BatteryLifeTime; public uint BatteryFullLifeTime; }
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetThreadGroupAffinity(IntPtr thread, ref GroupAffinity affinity, out GroupAffinity previous);
    [DllImport("kernel32.dll")] internal static extern void GetCurrentProcessorNumberEx(out ProcessorNumber number);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetSystemPowerStatus(out PowerStatus status);
}
