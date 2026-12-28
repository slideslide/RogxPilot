using RogxPowerDaemon;
using System.Diagnostics;

var cfg = DaemonConfig.LoadOrCreate(args[0]);
int checks = 0;
void Assert(bool value, string name)
{
    if (!value) throw new InvalidOperationException(name);
    checks++;
}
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
