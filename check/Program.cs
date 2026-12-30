using RogxPowerDaemon;
using System.Diagnostics;

var cfg = DaemonConfig.LoadOrCreate(args[0]);
int checks = 0;
void Assert(bool value, string name)
{
    if (!value) throw new InvalidOperationException(name);
    checks++;
}
// Each replay owns a temporary file, including the legacy configuration and broken input cases.
var cfgPath = Path.Combine(Path.GetTempPath(), $"pilot-cfg-{Guid.NewGuid():N}.json");
try
{
    try { DaemonConfig.Load(cfgPath); }
    catch (FileNotFoundException) { Assert(!File.Exists(cfgPath), "read-only config lookup"); }
    var legacy = DaemonConfig.LoadOrCreate(cfgPath);
    Assert(legacy.Scenarios.Count == 12, "twelve default scenarios");
    var summaries = SceneSummary.From(legacy);
    Assert(summaries.Count == 12 && summaries.Values.Count(s => s.Dynamic) == 2 &&
        summaries["Home_AC_Open"].SplW == legacy.Scenarios["Home_AC_Open"].SplW &&
        summaries["Home_BAT_Open"] is { Dynamic: true, SplW: null, Epp: null }, "scene previews distinguish fixed and dynamic limits");
    legacy.AdaptiveBattery = false;
    Assert(!SceneSummary.From(legacy).Values.Any(s => s.Dynamic), "fixed policy has no dynamic targets");
    foreach (string key in legacy.Scenarios.Keys.Where(k => k.Contains("_PD_")).ToArray()) legacy.Scenarios.Remove(key);
    File.WriteAllText(cfgPath, System.Text.Json.JsonSerializer.Serialize(legacy));
    Assert(DaemonConfig.Load(cfgPath).Scenarios.Count == 8, "legacy profiles can use AC fallback");
    var fallback = SceneSummary.From(legacy);
    Assert(fallback.Count == 12 && fallback["Home_PD_Closed"].Fallback &&
        fallback["Home_PD_Closed"].SpptW == fallback["Home_AC_Closed"].SpptW, "preview matches legacy PD fallback");
    legacy.Scenarios["Home_AC_Open"].SplW = 200;
    foreach (string bad in new[] { "", "null", "{", "{\"Scenarios\":{}}", System.Text.Json.JsonSerializer.Serialize(legacy) })
    {
        File.WriteAllText(cfgPath, bad);
        bool rejected = false;
        try { DaemonConfig.LoadOrCreate(cfgPath); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException) { rejected = true; }
        Assert(rejected && File.ReadAllText(cfgPath) == bad, "preserve invalid configuration");
    }
}
finally { File.Delete(cfgPath); }
Assert(!DaemonEngine.InputsConfirmed(false, true, 1, 77), "cannot apply before first lid event");
Assert(!DaemonEngine.InputsConfirmed(true, null, 1, 77), "no power source");
Assert(!DaemonEngine.InputsConfirmed(true, true, null, 77) && !DaemonEngine.InputsConfirmed(true, true, 0, 77), "unknown charger");
Assert(DaemonEngine.InputsConfirmed(true, true, 1, 77) && DaemonEngine.InputsConfirmed(true, true, 2, 77), "AC and PD");
Assert(DaemonEngine.InputsConfirmed(true, false, null, 0) && !DaemonEngine.InputsConfirmed(true, false, 1, 255), "battery boundaries");
var freshnessNow = DateTimeOffset.Parse("2026-12-28T15:00:00Z");
var table = new float[SensorSample.SupportedBytes / 4];
table[3] = 5;
table[19] = 41;
table[0x550 / 4] = 47;
table[0x54C / 4] = 71;
for (int core = 0; core < 16; core++)
{
    table[0xB90 / 4 + core] = .03125f;
    table[0xCD0 / 4 + core] = 2;
    table[0xD10 / 4 + core] = 8;
    table[0xD50 / 4 + core] = 90;
}
SensorSample ParseTable() => SensorSample.Parse(table, 0x64020C);
Assert(SensorSample.Parse(null, 0x64020C) == null && SensorSample.Parse(table, 0x64020D) == null, "revision boundary");
Assert(SensorSample.Parse(table[..(0xE50/4)], 0x64020C) == null, "unsupported table size");
var reference = ParseTable();
Assert(reference is { CoreWatts: .5, PackageWatts: 5, GfxMHz: 0, Temp: 41, GfxTempC: 47, Cc6: 90, Quality: "valid" }, "known firmware domains");
Assert(reference.GpuWatts == null && reference.SocWatts == null, "ambiguous offset cannot become watts");
table[0x558 / 4] = float.NaN;
Assert(ParseTable() is { GfxMHz: null, Cc6: 90, Quality: "partial" }, "isolate frequency");
table[0xD10 / 4 + 3] = 50;
var partial = ParseTable();
Assert(partial.Cc6 == null && partial.CoreCc6[3] == null && partial.CoreCc6[2] == 90 && partial.CoreWatts == .5, "isolate residency");
table[0xB90 / 4] = float.PositiveInfinity;
Assert(ParseTable() is { CoreWatts: null, PackageWatts: 5 }, "never sum incomplete cores");
BatteryMeter Meter(int rate, bool charging = false, bool drawing = true, bool online = false) =>
    BatteryMeter.Parse(online, online, true, charging, drawing, 64000, 48000, rate);
var invalidSource = PowerNative.BatteryInfo(new PowerNative.SystemPowerStatus { ACLineStatus = 255, BatteryLifePercent = 255 });
Assert(invalidSource.Online == null && invalidSource.Percent == -1, "unknown power does not authorize a profile");
Assert(PowerNative.BatteryInfo(new PowerNative.SystemPowerStatus { ACLineStatus = 1, BatteryLifePercent = 79 }) == (true,79), "AC status");
var history = new FramePowerHistory();
history.Add(Meter(-9000) with { SampleMs = 900 });
history.Add(Meter(-18000) with { SampleMs = 1900 });
history.Add(Meter(-25000) with { SampleMs = 1900 });
Assert(history.At(899, 0) == null && history.At(1700,1000) == null, "no future samples or earlier profiles");
Assert(history.At(1300,500)?.Watts == 9 && history.At(1900,900)?.Watts == 18, "display timestamp selects the matching unique measurement");
Assert(history.At(3901,900) == null, "frame power expires after two seconds");
history.Add(Meter(-1000, true, true, true));
Assert(history.At(2000,900) == null, "power conflict drops the energy segment");
Assert(Meter(-8518) is { Watts: 8.518, ChargeWatts: null, RemainingWh: 48, RawRateMw: -8518 }, "signed mW to W");
Assert(Meter(18000, true, false, true) is { Watts: null, ChargeWatts: 18 }, "charge direction");
Assert(Meter(-800, false, true, true) is { Watts: .8, Online: true }, "PD battery supplement");
Assert(Meter(0, false, false, true) is { Direction: "idle", Watts: null }, "AC at rest");
Assert(Meter(0) is { Quality: "invalid", RawRateMw: 0, Reason: "waiting_for_rate", Watts: null } &&
    Meter(-1) is { Quality: "invalid", RawRateMw: -1, Reason: "invalid_rate", Watts: null }, "waiting for discharge versus unavailable");
Assert(Meter(0, true, false, true) is { Quality: "invalid", ChargeWatts: null }, "charging before first rate sample");
Assert(Meter(1000).Watts == null && Meter(int.MinValue).Watts == null && Meter(-300000).Watts == null, "direction and outliers");
Assert(Meter(-1000, true, true, true) is { Watts: null, ChargeWatts: null, Quality: "invalid" }, "conflicting battery flags");
Assert(BatteryMeter.Parse(false, true, true, false, true, 64000, 48000, -9000) == null, "discard source transition");
Assert(BatteryMeter.Parse(false, false, true, false, true, 64000, 65000, -9000) == null, "capacity boundary");
var usage = new LoadSampler.EngineUsage();
usage.Add("pid_1_luid_A_phys_0_eng_0_engtype_3D", 0);
usage.Add("pid_1_luid_A_phys_0_eng_1_engtype_Compute 0", double.NaN);
Assert(usage.Graphics == 0 && usage.Compute == null && usage.Video == null, "real idle and missing counters");
usage.Add("pid_2_luid_A_phys_0_eng_1_engtype_Compute 0", 55);
usage.Add("pid_3_luid_A_phys_0_eng_1_engtype_Compute 0", 12);
usage.Add("pid_3_luid_B_phys_0_eng_1_engtype_Compute 0", 61);
usage.Add("pid_3_luid_A_phys_0_eng_7_engtype_Video Codec Engine", 11);
Assert(usage.AllObserved && usage.Compute == 67 && usage.Video == 11, "busiest engine across adapters and spaced types");
var display = new ActivitySignal(0, "idle", "", "unknown", 0, false, false, false) { DisplayHz = 180, DisplaySampleMs = 10 };
Assert(display.DisplayFresh(15010) && !display.DisplayFresh(15011) && !display.DisplayFresh(9), "display sample TTL");
Assert(!(display with { DisplayHz = null }).DisplayFresh(10), "display readback absent");
// A driver acknowledgement is scoped to the current power source and ownership period.
var limitConfig = new DaemonConfig { HomeBatteryLimit = 80, AwayAcBatteryLimit = 98 };
Assert(ChargeLimitPolicy.Resolve(limitConfig, 0, false) == 80 && ChargeLimitPolicy.Resolve(limitConfig, 0, true) == 98,
    "automatic home and away limits");
limitConfig.AwayAcBatteryLimit = null;
Assert(ChargeLimitPolicy.Resolve(limitConfig, 0, false) == null && ChargeLimitPolicy.Resolve(limitConfig, 92, true) == 92,
    "opt out of automatic management still allows an explicit limit");
var chargePolicy = new ChargeLimitPolicy();
var chargeWrites = new List<int>();
int driverResult = 1;
int RecordLimit(int limit) { chargeWrites.Add(limit); return driverResult; }
void ChargeStep(long now, string source = "AC", int? limit = 92, BatteryMeter sample = null) =>
    chargePolicy.Update(limit, source, now, sample, RecordLimit);
BatteryMeter Idle(long at, int percent = 80) => Meter(0, false, false, true) with { SampleMs = at, RemainingWh = .64 * percent };
ChargeStep(0, "BAT");
Assert(chargePolicy.Accepted == null && chargeWrites.Count == 0, "defer battery-only request");
ChargeStep(1000);
ChargeStep(2000);
Assert(chargePolicy.Accepted == 92 && chargeWrites.SequenceEqual(new[] {92}), "connect once and ignore ordinary ticks");
ChargeStep(3000, "BAT");
ChargeStep(4000);
ChargeStep(5000, "PD");
Assert(chargeWrites.SequenceEqual(new[] {92, 92, 92}), "replug and AC to PD require fresh requests");
chargePolicy.Reset();
Assert(chargePolicy.Accepted == null, "yield clears driver response");
ChargeStep(6000, "PD");
chargePolicy.Reset();
ChargeStep(7000, "PD");
Assert(chargeWrites.Count == 5, "reclaim and resume with unchanged target");
ChargeStep(8000, "PD", 81);
Assert(chargeWrites.Last() == 81 && chargePolicy.Accepted == 81, "never round a custom limit up to 100");
ChargeStep(9000, "AC", null);
Assert(chargePolicy.Accepted == null && chargeWrites.Count == 6, "no writes with automatic control disabled");
chargeWrites.Clear();
driverResult = -5;
foreach (int ms in new[] { 0, 1000, 9999, 10000, 20000, 39999, 40000, 60000, 1000000 }) ChargeStep(ms);
Assert(chargeWrites.Count == 3 && chargePolicy.Status == "rejected" && chargePolicy.Accepted == null, "bounded driver failure retries");
chargePolicy.Reset();
driverResult = 1;
chargeWrites.Clear();
for (int ms = 0; ms <= 180000; ms += 10000) ChargeStep(ms, sample: Idle(ms));
Assert(chargeWrites.SequenceEqual(new[] {92, 92}) && chargePolicy.Status == "idle", "retry sustained idle once at the exact limit");
ChargeStep(190000, sample: Meter(18000, true, false, true) with { SampleMs = 190000 });
Assert(chargePolicy.Status == "accepted", "actual charge clears idle warning");
foreach (var mode in new[] { "near", "stale", "supplement", "invalid", "gap", "charging", "future", "missing" })
{
    chargePolicy.Reset();
    chargeWrites.Clear();
    for (int ms = 0; ms <= 180000; ms += 10000)
    {
        BatteryMeter reading = mode switch
        {
            "near" => Idle(ms, 90), "stale" => Idle(0), "future" => Idle(ms + 1),
            "gap" => ms % 30000 == 0 ? Idle(ms) : null,
            "supplement" => Meter(-4000, false, true, true) with { SampleMs = ms },
            "invalid" => Idle(ms) with { Reason = "invalid_rate" },
            "charging" => Meter(4500, true, false, true) with { SampleMs = ms },
            _ => null
        };
        ChargeStep(ms, sample: reading);
    }
    Assert(chargeWrites.Count == 1 && chargePolicy.Status == "accepted", "no idle recovery on " + mode);
}

chargePolicy.Reset();
chargeWrites.Clear();
ChargeStep(0);
for (int ms = 1000; ms < 61000; ms += 10000) ChargeStep(ms, sample: Idle(ms));
Assert(chargeWrites.Count == 1, "no early retry before a full minute of idle battery samples");
ChargeStep(61000, sample: Idle(61000));
Assert(chargePolicy.Status == "idle" && chargeWrites.Count == 2, "full minute of idle readings allows a single retry");
ChargeStep(62000, limit: 80, sample: Idle(62000));
Assert(chargePolicy.Accepted == 80 && chargePolicy.Status == "accepted" && chargeWrites.Last() == 80, "lowering the cap resets idle recovery");
ChargeStep(63000, limit: 100, sample: Idle(63000));
Assert(chargePolicy.Accepted == 100 && chargeWrites.Last() == 100, "request full charge when explicitly selected");
driverResult = 0;
ChargeStep(64000);
Assert(chargePolicy.Accepted == null && chargePolicy.Status == "retry", "a failed change invalidates the previous acknowledgement");
driverResult = 1;
ChargeStep(74000);
Assert(chargePolicy.Accepted == 92 && chargePolicy.Status == "accepted", "recover after a transient driver error");

var meterClock = new MeterClock();
var baseTime = freshnessNow.UtcDateTime;
Assert(meterClock.Step(0, baseTime, "BAT", false) == (true, true), "initial sample");
for (int ms = 100; ms <= 20000; ms += 100)
    Assert(meterClock.Step(ms, baseTime.AddMilliseconds(ms), "BAT", false) == (ms % 10000 == 0, false), "events do not cause oversampling");
Assert(meterClock.Step(20100, baseTime.AddSeconds(20), "PD", false) == (true, true), "source change resets");
Assert(meterClock.Step(20200, baseTime.AddSeconds(-5), "PD", false) == (true, true), "clock jump resets");
Assert(meterClock.Step(20300, baseTime.AddSeconds(-5), "PD", true) == (true, true), "resume resets");
Assert(meterClock.Step(54000, baseTime.AddSeconds(29), "PD", false) == (true, true), "long gap resets");
Assert(SnapshotFreshness.Check("2026-12-28T14:59:50Z", freshnessNow).State == SnapshotAgeState.Fresh, "fresh telemetry timestamp");
Assert(SnapshotFreshness.Check("2026-12-28T14:59:42Z", freshnessNow).State == SnapshotAgeState.Fresh, "freshness boundary");
Assert(SnapshotFreshness.Check("2026-12-28T14:59:41Z", freshnessNow).State == SnapshotAgeState.Stale, "stale telemetry timestamp");
Assert(SnapshotFreshness.Check("2026-12-28T15:00:06Z", freshnessNow).State == SnapshotAgeState.Future, "future telemetry timestamp");
Assert(SnapshotFreshness.Check(null, freshnessNow).State == SnapshotAgeState.Missing, "missing telemetry timestamp");
Assert(SnapshotFreshness.Check("not-a-timestamp", freshnessNow).State == SnapshotAgeState.Invalid, "invalid telemetry timestamp");
var policy = new BatteryPolicy();
foreach (bool away in new[] {false, true})
foreach (string source in new[] {"BAT", "AC", "PD"})
foreach (bool open in new[] {false, true})
{
    string key = BatteryPolicy.Scenario(away, source, open);
    var original = cfg.Scenarios[key];
    bool adaptive = cfg.AdaptiveBattery && source == "BAT" && open;
    var selected = policy.Select(adaptive, 40, 0, 100);
    var result = BatteryPolicy.Resolve(original, selected, 80);
    Assert(adaptive ? result.SplW == 24 : result == original, key);
    Assert(result.LidAction == (away ? 1 : 0), key + " lid");
    Assert(result.StandbyIdleSec == original.StandbyIdleSec, key + " timeout");
    if (adaptive)
    {
        foreach (int pct in new[] {100, 20, 1, 255, -1})
        foreach (LoadTier tier in Enum.GetValues<LoadTier>().Skip(1))
        {
            var p = BatteryPolicy.Resolve(original, tier, pct);
            Assert(p.SplW <= p.SpptW && p.SpptW <= p.FpptW && p.FpptW <= 45, "ppt");
            Assert(p.Epp <= 100 && (pct is not (>=0 and <=20) || p.SplW <= 18), "low battery");
        }
    }
}
policy = new BatteryPolicy();
Assert(policy.Select(true, null, null, 1) == LoadTier.Work, "start");
Assert(policy.Select(true, 20, 0, 2000) == LoadTier.Compute, "cpu boost");
Assert(policy.Select(true, 2, 75, 4000) == LoadTier.Compute, "gpu debounce");
Assert(policy.Select(true, 2, 75, 6000) == LoadTier.Graphics, "gpu");
Assert(policy.Select(true, 1, 0, 8000) == LoadTier.Graphics, "hold");
Assert(policy.Select(true, 1, 0, 27999) == LoadTier.Graphics, "hold 20s");
Assert(policy.Select(true, 1, 0, 28000) == LoadTier.Idle, "idle");
Assert(policy.Select(true, 4, 2, 30000) == LoadTier.Light, "light");
Assert(policy.Select(true, 7, 5, 32000) == LoadTier.Work, "work");
Assert(policy.Select(false, 99, 99, 33000) == LoadTier.Fixed, "AC override");
Assert(policy.Select(true, 4, 3, 35000, 42) == LoadTier.Light, "background compute");
Assert(policy.Select(true, 4, 3, 37000, 70) == LoadTier.Work, "compute first sample");
Assert(policy.Select(true, 4, 3, 39000, 70) == LoadTier.Graphics, "compute second sample");
Console.WriteLine($"{checks} checks passed");
if (args.Length == 3 && args[1] == "bench")
{
    int threads = int.Parse(args[2]);
    if (threads is not (1 or 3 or 12)) throw new ArgumentOutOfRangeException();
    long count = 0;
    var sw = Stopwatch.StartNew();
    var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
    {
        long runs = 0;
        while (sw.ElapsedMilliseconds < 12000)
        {
            double x = 1;
            for (int j = 1; j < 100000; j++) x = Math.Sqrt(x + j);
            if (x is < 315 or > 318 || !double.IsFinite(x)) throw new ArithmeticException();
            runs++;
        }
        Interlocked.Add(ref count, runs);
    })).ToArray();
    foreach (var worker in workers) worker.Start();
    foreach (var worker in workers) worker.Join();
    Console.WriteLine($"workers={threads} cycles={count} time={sw.ElapsedMilliseconds}");
}
if (args.Length > 1 && args[1] == "sample")
{
    Logger.EchoConsole = true;
    var panel = new PanelBrightness();
    panel.Update(true, true, 45, Environment.TickCount64);
    using var counters = new LoadSampler();
    for (int i = 0; i < 5; i++)
    {
        Console.WriteLine($"CPU={counters.ReadCpu():F2}% GPU={counters.ReadGpu():F2}%");
        Thread.Sleep(1000);
    }
}
var options = new PilotOptions();
PilotOptions Merge(string json) => options.Merge(System.Text.Json.JsonDocument.Parse(json).RootElement);
foreach(var bad in new[]{"{}","{\"ChargeLimit\":101}","{\"TargetMinutes\":-1}","{\"Mode\":\"unlocked\"}","{\"Bias\":3}","{\"SceneBias\":2}","{\"RefreshHz\":90}","{\"Feedback\":\"other\"}","{\"AllowPlacement\":true}"})
{
    bool rejected = false;
    try { Merge(bad); } catch(InvalidDataException) { rejected = true; }
    Assert(rejected,"must reject "+bad);
}
foreach(var scenario in cfg.Scenarios.Keys)
    Assert(Merge(System.Text.Json.JsonSerializer.Serialize(new { Scene=scenario,SceneBias=1 })).SceneBiases[scenario]==1,scenario);
var cmdPath = Path.Combine(Path.GetTempPath(), "pilot-check-" + Guid.NewGuid().ToString("N") + ".json");
var commands = new PilotCommands(cmdPath, new PilotOptions());
var commandId = Guid.NewGuid();
int applies = 0, marks = 0;
var instance = commands.InstanceId;
PilotReply Apply(object request) => commands.Handle(System.Text.Json.JsonSerializer.SerializeToElement(request), _ => marks++, _ => applies++);
object Request(Guid id, long expectedVersion, object patch) => new { Protocol = 2, InstanceId = instance,
    RequestId = id, ExpectedRevision = expectedVersion, Patch = patch };
try
{
    var invalidId = Guid.NewGuid();
    var badPatches = new object[] { new { ChargeLimit = 101 }, new { TargetFps = "60" }, new { ResetPerCore = 42 },
        new { ForgetApp = 1 }, new { Unknown = true }, new { Enable = 0 }, new { Learn = 0 }, 0,
        System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("{\"Bias\":0,\"Bias\":1}") };
    foreach (object patch in badPatches)
    {
        var rejected = Apply(Request(invalidId, 0, patch));
        Assert(!rejected.Ok && rejected.Status == "rejected" && rejected.RequestId == invalidId &&
            rejected.InstanceId == instance && rejected.ConfigRevision == 0, "invalid patch has a correlated rejection");
    }
    Assert(Apply(new { Protocol = 99, RequestId = invalidId }).RequestId == invalidId, "correlate unknown protocol");
    Assert(Apply(new { Protocol = 2, InstanceId = "invalid", RequestId = invalidId }).RequestId == invalidId, "correlate invalid instance");
    Assert(!Apply(Request(Guid.Empty, 0, new { TargetFps = 60 })).Ok, "empty request id");
    Assert(!Apply(new { Protocol = 2, InstanceId = instance, RequestId = invalidId, ExpectedRevision = "0", Patch = new { Bias = 1 } }).Ok,
        "typed revision required");
    var malformed = System.Text.Json.JsonSerializer.Serialize(Request(invalidId, 0, new { Bias = 1 }))
        .Replace("\"Protocol\":2", "\"Protocol\":2,\"Protocol\":2");
    Assert(!Apply(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(malformed)).Ok, "no duplicate envelope fields");
    var invalidTask = System.Text.Json.JsonSerializer.SerializeToElement(Request(invalidId, 0, new { Task = "start" }));
    var failedTask = commands.Handle(invalidTask, _ => throw new InvalidOperationException(), _ => applies++);
    Assert(!failedTask.Ok && failedTask.RequestId == invalidId && failedTask.Status == "rejected", "correlate unavailable task");
    var blockedSave = new PilotCommands(Path.Combine(cmdPath, "missing", "options.json"), new PilotOptions());
    var unsaved = blockedSave.Handle(System.Text.Json.JsonSerializer.SerializeToElement(new { Protocol = 2,
        InstanceId = blockedSave.InstanceId, RequestId = invalidId, ExpectedRevision = 0, Patch = new { Bias = 2 } }), null, _ => applies++);
    Assert(!unsaved.Ok && unsaved.Status == "rejected" && unsaved.RequestId == invalidId && blockedSave.ConfigRevision == 0 &&
        blockedSave.Current.Bias == 0, "failed save does not advance revision");
    Assert(applies == 0 && marks == 0 && commands.Last == null && commands.ConfigRevision == 0 && !File.Exists(cmdPath),
        "rejections never trigger side effects");
    var request = Request(commandId, 0, new { Bias = -1 });
    var accepted = Apply(request);
    Assert(accepted.Ok && commands.Current.Bias == -1 && accepted.ConfigRevision == 1, "versioned request");
    Assert(Apply(request) == accepted && applies == 1, "retransmit is idempotent");
    Assert(Apply(new { Protocol = 2, InstanceId = instance, RequestId = commandId }) == accepted && applies == 1, "reconnect query");
    Assert(!Apply(Request(commandId, 1, new { Bias = 2 })).Ok && applies == 1, "reject changed payload");
    Assert(!Apply(Request(Guid.NewGuid(), 0, new { Bias = 2 })).Ok, "reject previous intent");
    Assert(!Apply(new { Protocol = 99 }).Ok, "unknown protocol");
    Assert(!Apply(new { Protocol = 2, InstanceId = Guid.NewGuid(), RequestId = Guid.NewGuid(), ExpectedRevision = 1, Patch = new { Bias = 0 } }).Ok,
        "stale service instance");
    Assert(Apply(new { TargetFps = 75 }).Ok && commands.Current.TargetFps == 75 && applies == 2, "old client");
    Assert(Apply(request).Status == "superseded" && applies == 2, "do not replay superseded requests");
    var marker = Request(Guid.NewGuid(), 2, new { Task = "start" });
    Assert(Apply(marker).Ok && Apply(marker).Ok && marks == 1, "one task marker");
    Assert(Apply(new { BoostMinutes = 5 }).Ok && !Apply(new { BoostMinutes = 15 }).Ok, "no accidental extension");
    Assert(Apply(new { BoostMinutes = 0 }).Ok && commands.Current.BoostUntilUtc == null, "cancel release");
    var persisted = System.Text.Json.JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(cmdPath)).Validate();
    Assert(persisted.Bias == -1 && persisted.TargetFps == 75, "legacy settings round trip");
    bool badOptions = false;
    try { (persisted with { ChargeLimit = 125 }).Validate(); } catch (InvalidDataException) { badOptions = true; }
    Assert(badOptions, "corrupt settings rejected");
    var window = new BoostWindow();
    var end = baseTime.AddMinutes(5);
    Assert(window.Active(end, baseTime, 4000) && !window.Active(end, baseTime.AddHours(-1), 304001), "monotonic boost bound");
    var rolledBack = (persisted with { BoostUntilUtc = DateTime.UtcNow.AddHours(3) }).Validate();
    Assert(rolledBack.BoostUntilUtc == null && rolledBack.Bias == -1 && rolledBack.TargetFps == 75, "cancel only unsafe boost");
    var release = new PilotCommands(cmdPath, persisted with { BoostUntilUtc = end });
    var timed = new BoostWindow();
    Assert(release.GetEffectiveOptions(timed, baseTime, 0).BoostUntilUtc != null, "boost started");
    var expired = release.GetEffectiveOptions(timed, baseTime.AddHours(-1), 300000);
    Assert(expired.BoostUntilUtc == null && release.ConfigRevision == 1, "expiry updates revision");
    var reloaded = System.Text.Json.JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(cmdPath));
    Assert(reloaded.BoostUntilUtc == null && reloaded.Bias == -1 && reloaded.TargetFps == 75, "expired boost cannot resume on restart");
    string target = new string('b', 32);
    int deletes = 0;
    PilotReply Clear(object request) => commands.Handle(System.Text.Json.JsonSerializer.SerializeToElement(request), _ => marks++, _ => applies++,
        app => { if (app == target) deletes++; }, () => deletes++);
    Assert(!Clear(new { ForgetApp = target }).Ok && !Clear(new { ClearChart = true }).Ok, "old clients cannot erase data");
    var drop = Request(Guid.NewGuid(), commands.ConfigRevision, new { ForgetApp = target });
    Assert(Clear(drop).Ok && Clear(drop).Ok && deletes == 1, "one deletion after reconnect");
    Assert(!Clear(Request(Guid.NewGuid(), commands.ConfigRevision, new { ForgetApp = "other" })).Ok && deletes == 1, "malformed app identifier");
    Assert(Clear(Request(Guid.NewGuid(), commands.ConfigRevision, new { ClearChart = true })).Ok && deletes == 2, "clear only trend data");
    var pause = Request(Guid.NewGuid(), commands.ConfigRevision, new { PauseLearning = true, LearningApp = target });
    Assert(Apply(pause).Ok && commands.Current.PausedApps.SetEquals(new[] { target }), "pause learning for a single application");
    Assert(Apply(Request(Guid.NewGuid(), commands.ConfigRevision, new { PauseLearning = false, LearningApp = target })).Ok &&
        commands.Current.PausedApps.Count == 0, "resume one application");
    Assert(Apply(Request(Guid.NewGuid(), commands.ConfigRevision, new { ObserveFrames = true, AdaptiveFrames = false, LearnMode = "observe", TaskSeries = 3 })).Ok
        && commands.Current.ObserveFrames && !commands.Current.AdaptiveFrames, "observation mode and task series");
    bool invalidModes = false;
    try { (commands.Current with { AdaptiveFrames = true }).Validate(); } catch (InvalidDataException) { invalidModes = true; }
    Assert(invalidModes, "observation and feedback are mutually exclusive");
    int chargeRequests = 0;
    PilotReply SubmitLimit(object request) => commands.Handle(System.Text.Json.JsonSerializer.SerializeToElement(request), null, _ =>
    {
        if (commands.Last.Fields.Contains("ChargeLimit")) chargeRequests++;
    });
    var limitPatch = Request(Guid.NewGuid(), commands.ConfigRevision, new { ChargeLimit = 92 });
    Assert(SubmitLimit(limitPatch).Ok && SubmitLimit(limitPatch).Ok && chargeRequests == 1, "replay does not reset a limit twice");
    Assert(SubmitLimit(new { TargetFps = 75 }).Ok && chargeRequests == 1, "unrelated updates do not reapply a limit");
    Assert(SubmitLimit(Request(Guid.NewGuid(), commands.ConfigRevision, new { ChargeLimit = 92 })).Ok && chargeRequests == 2,
        "a deliberate same-limit submission rearms the controller");
    var oldState = new DaemonStateSnapshot { InstanceId = instance, Revision = 15 };
    var newState = new DaemonStateSnapshot { InstanceId = instance, Revision = 16, ConfigRevision = 1 };
    Assert(DaemonEngine.ChangedGroups(oldState, newState).SequenceEqual(new[] { "options" }), "changed groups");
    newState.Revision++;
    Assert(DaemonEngine.ChangedGroups(oldState, newState).Single() == "all", "revision gap requires full state");
}
finally
{
    File.Delete(cmdPath);
    File.Delete(cmdPath + ".tmp");
}
var stateDirectory = Directory.CreateTempSubdirectory("pilot-state-");
var statePath = Path.Combine(stateDirectory.FullName, "中文 快照.json");
try
{
    byte[] first = "{\"Revision\":1}"u8.ToArray();
    byte[] next = "{\"Revision\":2}"u8.ToArray();
    SnapshotFile.Publish(statePath, first);
    Assert(File.ReadAllBytes(statePath).SequenceEqual(first), "initial snapshot");
    using (var old = SnapshotFile.OpenRead(statePath))
    {
        SnapshotFile.Publish(statePath, next);
        Assert(File.ReadAllBytes(statePath).SequenceEqual(next), "new reader sees committed revision");
        var previous = new byte[first.Length];
        old.ReadExactly(previous);
        Assert(previous.SequenceEqual(first), "existing reader keeps complete old revision");
    }
    bool refused = false;
    using (File.Open(statePath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        try { SnapshotFile.Publish(statePath, first); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 1175) { refused = true; }
    }
    Assert(refused && File.ReadAllBytes(statePath).SequenceEqual(next), "exclusive reader keeps previous publication");
    var info = new FileInfo(statePath);
    var rules = info.GetAccessControl();
    rules.SetAccessRuleProtection(true, true);
    info.SetAccessControl(rules);
    var access = System.Security.AccessControl.AccessControlSections.Access;
    var savedAcl = info.GetAccessControl().GetSecurityDescriptorSddlForm(access);
    SnapshotFile.Publish(statePath, first);
    Assert(info.GetAccessControl().GetSecurityDescriptorSddlForm(access) == savedAcl, "custom snapshot DACL retained");
    Assert(!File.Exists(statePath + ".tmp") && File.ReadAllBytes(statePath).SequenceEqual(first), "recovery after lock");
}
finally
{
    File.Delete(statePath + ".tmp");
    File.Delete(statePath);
    stateDirectory.Delete();
}
var a = new ActivitySignal(30000,"task",new string('a',32),"office",12,false,false,false);
var ps = new PowerSample(1000,false,false,true,true,72,12,48,64,5,10,0,0,2,7,95,50,null,a);
var coreScores = Enumerable.Range(0, 16).Select(i => new CoreScore(i, i / 8, 100, 1, 90, i < 8 ? 88 : 100, true)).ToArray();
var profile = new CoreProfile(coreScores, 1.1, 1.4, "fixture");
var placement = new PilotOptions { SoftPlacement = true, PlacementApps = new() { a.AppId } };
Assert(profile.Suggest(ps, placement) == 1, "eligible energy profile");
Assert(profile.Suggest(ps, placement with { PlacementApps = new() }) == null, "placement requires opt-in");
Assert(profile.Suggest(ps with { Online = true }, placement) == null, "skip CCD on mains");
Assert(profile.Suggest(ps with { Activity = a with { ProcessId = 0 } }, placement) == null, "tray cannot receive a preference");
Assert(profile.Suggest(ps with { Activity = a with { BackgroundCritical = true } }, placement) == null, "protected workload");
Assert(profile.Suggest(ps with { Activity = a with { IdleMs = 500 } }, placement) == null, "no migration during input");
Assert(profile.Suggest(ps with { Activity = a with { Fullscreen = true } }, placement) == null, "fullscreen protected");
Assert(profile.Suggest(ps with { Activity = a with { Category = "remote" } }, placement) == null, "remote protected");
var endurance = new Endurance();
for(int j=0;j<3;j++)
{
    var forecast = endurance.Update(ps with { NowMs=1000+10000*j }, 360,null,true,false,null,null);
    Assert(j<2 ? forecast.MinutesLeft == null : forecast.MinutesLeft==240 && forecast.Save,"forecast");
}
Assert(endurance.Update(ps with { NowMs=35000,Temp=95 },0,77,true,true,null,null).ThermalGuard,"hot");
Assert(endurance.Update(ps with { NowMs=40000,Online=true,Watts=null },0,77,true,false,null,null).MinutesLeft==null,"AC reset");
var modelDir=Path.Combine(Path.GetTempPath(),"pilot-test-"+Guid.NewGuid());
var brain=new Efficiency(modelDir);
foreach(var tier in new[]{LoadTier.Work,LoadTier.Light})
for(int i=0;i<3;i++)
{
    brain.Mark("start",ps,tier,true);
    brain.Mark("complete",ps with { NowMs=61000,RemainingWh=tier==LoadTier.Work?47.7:47.8 },tier,true);
}
Assert(new Efficiency(modelDir).PreferLower(ps,LoadTier.Work),"matched tasks");
Assert(!brain.PreferLower(ps with {Activity=a with {AppId=new string('b',32)}},LoadTier.Work),"isolated tasks");
var g=ps with { Activity=a with {Category="game",Kind="frames-60"}, FrameMs=34 };
EfficiencyResult tailResult=null;
for(int i=0;i<35;i++)tailResult=brain.Update(g with {NowMs=10000+34*i},LoadTier.Work,60,false);
Assert(tailResult.Suggested==LoadTier.Compute,"frame tail");
Assert(brain.Update(g with {NowMs=15000},LoadTier.Work,60,false).Suggested==LoadTier.Work,"stale frame burst discarded");
Assert(brain.Update(g with {Battery=15},LoadTier.Work,60,false).Suggested==LoadTier.Work,"low charge guard");
Assert(brain.Update(g with {Owned=false},LoadTier.Work,60,false).Suggested==LoadTier.Work,"AC UI guard");
Assert(brain.Update(g with {Activity=a with {BackgroundCritical=true}},LoadTier.Work,60,false).Suggested==LoadTier.Work,"critical guard");

// v3.1 portability: multi-SSID, location precedence, ethernet filter, portable defaults, legacy options.
Assert(!DaemonConfig.IsValidSsid("") && !DaemonConfig.IsValidSsid("   ") && !DaemonConfig.IsValidSsid(DaemonConfig.PlaceholderSsid), "reject empty/placeholder SSID");
Assert(!DaemonConfig.IsValidSsid("bad\nssid") && !DaemonConfig.IsValidSsid("bad\0ssid"), "reject control-char SSID");
Assert(!DaemonConfig.IsValidSsid(new string('A', 33)) && !DaemonConfig.IsValidSsid(new string('家', 11)), "reject >32 UTF-8 byte SSID");
Assert(DaemonConfig.IsValidSsid(new string('A', 32)) && DaemonConfig.IsValidSsid(new string('家', 10)), "accept <=32 UTF-8 byte SSID");
Assert(DaemonConfig.BuildDefaultScenarios().Values.All(p => p.PowerSchemeGuid == DaemonConfig.DefaultBalancedSchemeGuid), "fresh profiles use portable Balanced scheme");
var homeFile = Path.Combine(Path.GetTempPath(), "pilot-net-" + Guid.NewGuid().ToString("N") + ".json");
try
{
    var homeCfg = new DaemonConfig { HomeWifiSsid = "Base", HomeWifiSsids = new[] { "Base", "Downstairs" } };
    var baseline = homeCfg.GetConfiguredHomeSsids();
    var networkCommands = new PilotCommands(homeFile, new PilotOptions(), baseline);
    networkCommands.ObserveNetworks(new[] { "Public", "Base" });
    networkCommands.ObserveNetworks(new[] { "Public", "Base" });
    var directory = networkCommands.ReadNetworks();
    Assert(directory.Connected.Length == 2 && directory.NetworkRevision == 1 && directory.ConfigRevision == 0 &&
        directory.Bound.SequenceEqual(baseline) && !File.Exists(homeFile), "read list is side-effect free");
    PilotReply Change(string name, bool enabled, long version) => networkCommands.Handle(
        System.Text.Json.JsonSerializer.SerializeToElement(new { Protocol = 2, InstanceId = networkCommands.InstanceId,
            RequestId = Guid.NewGuid(), ExpectedRevision = version, Patch = new { HomeWifiSsid = name, TrustWifi = enabled } }), null, _ => { });
    Assert(Change("Base", false, 0).Ok && !Change("Base", true, 0).Ok, "remove and reject stale re-add");
    Assert(Change(" 首页 & WiFi ", true, 1).Ok && !Change(new string('客', 11), true, 2).Ok, "UTF-8 network edit");
    var saved = System.Text.Json.JsonSerializer.Deserialize<PilotOptions>(File.ReadAllBytes(homeFile))!.Validate();
    networkCommands = new PilotCommands(homeFile, saved, baseline);
    Assert(networkCommands.ReadNetworks().Bound.SequenceEqual(new[] { "Downstairs", " 首页 & WiFi " }) &&
        networkCommands.ReadNetworks().Restorable.SequenceEqual(new[] { "Base" }), "reopen edited list");
    Assert(!homeCfg.ResolveLocation(directory.Connected, false, "auto", saved.ExtraHomeSsids, saved.ExcludedHomeSsids).IsHome,
        "base exclusion suppresses match on second interface");
    Assert(saved.ForSnapshot().ExcludedHomeSsids.Count + saved.ForSnapshot().ExtraHomeSsids.Count == 0,
        "snapshot excludes network lists");
    Assert(Change("Base", true, 0).Ok && networkCommands.ReadNetworks().Bound.Length == 3 &&
        networkCommands.Current.ExtraHomeSsids.Count == 1 && networkCommands.Current.ExcludedHomeSsids.Count == 0,
        "restoring base network releases exclusion without using slot");
    Assert(new DaemonConfig { AllowEmptyHomeWifi = true }.HasLocationConfig, "defer first SSID until tray setup");
}
finally { File.Delete(homeFile); }
var locCfg = new DaemonConfig { HomeWifiSsid = "Home-A", HomeWifiSsids = new[] { "Home-B", "Home-A", "home-a" } };
Assert(locCfg.GetConfiguredHomeSsids().SequenceEqual(new[] { "Home-A", "Home-B", "home-a" }), "ordinal dedup configured SSIDs");
Assert(locCfg.GetEffectiveHomeSsids(new[] { "Home-B", "Office-C" }).SequenceEqual(new[] { "Home-A", "Home-B", "home-a", "Office-C" }), "merge effective SSIDs");
Assert(locCfg.ResolveLocation(new[] { "Other", "Home-B" }, false) == (true, "wifi"), "match any connected SSID");
Assert(locCfg.ResolveLocation(new[] { "Other" }, false) == (false, "away"), "unmatched SSID is away");
Assert(locCfg.ResolveLocation(new[] { "Guest" }, false, "auto", new[] { "Guest" }) == (true, "wifi"), "runtime extra SSID matches");
Assert(locCfg.ResolveLocation(new[] { "Other" }, true, "auto") == (false, "away"), "ethernet ignored when disabled");
locCfg.HomeOnEthernet = true;
Assert(locCfg.ResolveLocation(new[] { "Other" }, true, "auto") == (true, "ethernet"), "ethernet counts as home when enabled");
locCfg.HomeLocationMode = "always_home";
Assert(locCfg.ResolveLocation(Array.Empty<string>(), false, "auto") == (true, "config_home"), "config always_home");
locCfg.HomeLocationMode = "always_away";
Assert(locCfg.ResolveLocation(new[] { "Home-A" }, true, "auto") == (false, "config_away"), "config always_away");
Assert(locCfg.ResolveLocation(Array.Empty<string>(), false, "home") == (true, "manual_home"), "override home beats config away");
Assert(locCfg.ResolveLocation(new[] { "Home-A" }, true, "away") == (false, "manual_away"), "override away beats wifi/ethernet");
Assert(new DaemonConfig { HomeWifiSsid = "" }.HasLocationConfig == false, "empty default has no location config");
Assert(new DaemonConfig { HomeOnEthernet = true }.HasLocationConfig == true, "ethernet enables location config");
Assert(new DaemonConfig { HomeLocationMode = "always_away" }.HasLocationConfig == true, "always_away enables location config");
Assert(WifiNative.IsPhysicalEthernet(System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet, "Ethernet", "Realtek PCIe 2.5GbE Family Controller"), "accept physical NIC");
foreach (var (name, desc) in new[]
{
    ("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter"),
    ("Tailscale", "Tailscale Tunnel"),
    ("Clash", "Meta Tunnel WinTun"),
    ("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter"),
    ("Ethernet 2", "TAP-Windows Adapter V9"),
    ("Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)"),
    ("Mihomo", "mihomo virtual interface"),
    ("ZeroTier", "ZeroTier One Virtual Port")
})
    Assert(!WifiNative.IsPhysicalEthernet(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, name, desc), "filter virtual NIC: " + name);
var v31Path = Path.Combine(Path.GetTempPath(), $"pilot-v31-{Guid.NewGuid():N}.json");
try
{
    var valid31 = new DaemonConfig
    {
        HomeWifiSsid = "Home-5G",
        HomeWifiSsids = new[] { "Studio-5G", "Home-5G" },
        HomeLocationMode = "wifi",
        HomeOnEthernet = true,
        HomeBatteryLimit = 85,
        AwayAcBatteryLimit = 95,
        BatteryBrightnessCap = 0
    };
    valid31.Scenarios["Home_BAT_Open"].PowerSchemeGuid = "";
    File.WriteAllText(v31Path, System.Text.Json.JsonSerializer.Serialize(valid31));
    var reloaded31 = DaemonConfig.Load(v31Path);
    Assert(reloaded31.HomeWifiSsids.SequenceEqual(new[] { "Studio-5G", "Home-5G" }) && reloaded31.BatteryBrightnessCap == 0 && reloaded31.HomeBatteryLimit == 85, "reload v3.1 config");
    void RejectCfg(DaemonConfig c, string label)
    {
        File.WriteAllText(v31Path, System.Text.Json.JsonSerializer.Serialize(c));
        bool rejected = false;
        try { DaemonConfig.Load(v31Path); }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected, label);
    }
    var badLoc = new DaemonConfig { HomeLocationMode = "gps" };
    RejectCfg(badLoc, "reject bad HomeLocationMode");
    RejectCfg(new DaemonConfig { HomeBatteryLimit = 59 }, "reject HomeBatteryLimit < 60");
    RejectCfg(new DaemonConfig { AwayAcBatteryLimit = 50 }, "reject AwayAcBatteryLimit < 60");
    RejectCfg(new DaemonConfig { BatteryBrightnessCap = 101 }, "reject BatteryBrightnessCap > 100");
    RejectCfg(new DaemonConfig { HomeWifiSsids = new[] { DaemonConfig.PlaceholderSsid } }, "reject placeholder in HomeWifiSsids");
    RejectCfg(new DaemonConfig { HomeWifiSsid = "S0", HomeWifiSsids = Enumerable.Range(1, DaemonConfig.MaxHomeSsids).Select(i => $"S{i}").ToArray() }, "reject >MaxHomeSsids total");
}
finally { File.Delete(v31Path); }
var legacyOpts = System.Text.Json.JsonSerializer.Deserialize<PilotOptions>("""{"Mode":"auto","Bias":0}""")!.Validate();
Assert(legacyOpts.LocationMode == "auto" && legacyOpts.ExtraHomeSsids != null && legacyOpts.ExtraHomeSsids.Count == 0, "legacy options normalize v3.1 fields");
var mergedLoc = legacyOpts.Merge(System.Text.Json.JsonDocument.Parse("""{"LocationMode":"away"}""").RootElement);
Assert(mergedLoc.LocationMode == "away", "merge LocationMode");
mergedLoc = mergedLoc.Merge(System.Text.Json.JsonDocument.Parse("""{"HomeWifiSsid":"Cafe-5G","TrustWifi":true}""").RootElement);
Assert(mergedLoc.ExtraHomeSsids.Contains("Cafe-5G"), "merge TrustWifi add");
mergedLoc = mergedLoc.Merge(System.Text.Json.JsonDocument.Parse("""{"HomeWifiSsid":"Cafe-5G","TrustWifi":false}""").RootElement);
Assert(!mergedLoc.ExtraHomeSsids.Contains("Cafe-5G"), "merge TrustWifi remove");
foreach (string badJson in new[]
{
    """{"LocationMode":"invalid"}""",
    """{"HomeWifiSsid":"Cafe-5G"}""",
    """{"TrustWifi":true}""",
    """{"HomeWifiSsid":"YOUR_HOME_SSID","TrustWifi":true}"""
})
{
    bool rejected = false;
    try { legacyOpts.Merge(System.Text.Json.JsonDocument.Parse(badJson).RootElement); }
    catch (InvalidDataException) { rejected = true; }
    Assert(rejected, "reject bad options patch: " + badJson);
}
{
    var full = new PilotOptions();
    for (int i = 0; i < 16; i++)
        full = full.Merge(System.Text.Json.JsonDocument.Parse($$"""{"HomeWifiSsid":"Net-{{i}}","TrustWifi":true}""").RootElement);
    bool capped = false;
    try { full.Merge(System.Text.Json.JsonDocument.Parse("""{"HomeWifiSsid":"Net-16","TrustWifi":true}""").RootElement); }
    catch (InvalidDataException) { capped = true; }
    Assert(capped, "reject >16 ExtraHomeSsids");
}

Console.WriteLine($"integrated checks={checks}");
if(args.Length>2 && args[1]=="frames")
{
    using var frames=new LiveFrames("C:/ProgramData/RogxPowerDaemon");
    for(int i=0;i<8;i++)
    {
        frames.Read(int.Parse(args[2]),true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(frames.Status));
        Thread.Sleep(1000);
    }
    frames.Read(0,false);
}
