using RogxPowerDaemon;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

static PowerSample Sample(long now, bool online = false, double? watts = null,
    double? remaining = 20, double? temp = 50, bool pd = false) =>
    new(now, online, pd, true, true, 60, watts, remaining, 40, null, null, null,
        null, null, null, null, temp, null,
        new ActivitySignal(1000, "idle", "hash", "unknown", 0, false, false, false));

var policy = new Endurance();
var first = policy.Update(Sample(1000, watts: 10), 180, null, true, false, null, null);
var second = policy.Update(Sample(21000, watts: 10), 180, null, true, false, null, null);
Check(second.MinutesLeft is null && !second.Save, "Two samples cannot establish a forecast");
var forecast = policy.Update(Sample(61000, watts: 10), 180, null, true, false, null, null);
Check(forecast.MinutesLeft == 120, "20 Wh at 10 W estimates 120 minutes");
Check(forecast.Save, "10 W exceeds the 180-minute target budget");
Check(first.ChargeLimit is null, "battery operation has no charging limit");

var home = policy.Update(Sample(62000, online: true, watts: null), 180, null, true, false, null, null);
Check(home.MinutesLeft is null, "Plugging in clears discharge history");
var away = policy.Update(Sample(63000, online: true, watts: null, pd: true), 180, null, false, false, 12, 65);
var manual = policy.Update(Sample(64000, online: true, watts: null), 180, 73, true, false, 12, 65);
Check(home.ChargeLimit == 80, "home AC default is 80 percent");
Check(away.ChargeLimit == 100, "away AC default is 100 percent");
Check(manual.ChargeLimit == 73, "manual charge target takes precedence");
var yielded = policy.Update(Sample(65000, online: true) with { Owned = false }, 180, 73, true, false, null, null);
Check(yielded.ChargeLimit is null, "ownership handoff suppresses charge recommendations");
Check(away.PdRatedWatts == 65 && away.BatteryChargeWatts == 12 && away.PdHeadroomWatts is null,
    "PD rating and battery input remain separate with unknown adapter headroom");

var heat = new Endurance();
heat.Update(Sample(1000, watts: 10, temp: 82), 0, null, true, true, null, null);
heat.Update(Sample(61000, watts: 10, temp: 84), 0, null, true, true, null, null);
var thermal = heat.Update(Sample(121000, watts: 10, temp: 86), 0, null, true, true, null, null);
Check(thermal.ThermalGuard, "tablet high temperature and rising trend trigger guard");
Check(thermal.TemperatureTrendCPerMinute > 1.5, "temperature trend is exposed");
Check(thermal.NoiseProxy.HasValue, "noise proxy is exposed with temperature and power data");

var missing = new Endurance().Update(Sample(1000, watts: null, remaining: null), 180,
    null, true, false, null, null);
Check(missing.MinutesLeft is null && !missing.Save, "missing telemetry yields unknown endurance without invented savings");
EnduranceResult Replay(int stepMs)
{
    var estimator = new Endurance();
    EnduranceResult result = null!;
    for (long tick = 0; tick <= 40000; tick += stepMs)
    {
        long stamp = tick / 10000 * 10000;
        var sample = Sample(tick, watts: stamp == 10000 ? 60 : 10, temp: 81 + stamp / 10000)
            with { EnergySampleMs = stamp, SensorSampleMs = stamp };
        result = estimator.Update(sample, 180, null, true, true, null, null);
        if (tick < 20000 && result.MinutesLeft != null) throw new InvalidOperationException("reused energy over-counted");
    }
    return result;
}
var expected = Replay(5000);
Check(expected is { EnergySamples: 5, TemperatureSamples: 5, MinutesLeft: 120, ThermalGuard: true }, "source sample count and median");
foreach (int step in new[] { 2000, 1000, 100, 20 })
    Check(Replay(step) == expected, $"equivalent estimates at {step} ms polling");
var discontinuity = new Endurance();
EnduranceResult At(long time, long source, bool ac = false, double temp = 55) =>
    discontinuity.Update(Sample(time, online: ac, watts: 11, temp: temp) with { EnergySampleMs = source, SensorSampleMs = source },
        150, null, true, false, null, null);
At(0, 0);
At(10000, 10000);
Check(At(20000, 20000).MinutesLeft.HasValue, "fresh matched window");
Check(At(21000, 10000, temp: 98) is { EnergySamples: 3, TemperatureSamples: 3, MinutesLeft: null, Save: false, ThermalGuard: false },
    "out-of-order sample cannot drive policy or add weight");
Check(At(22000, 20000) is { EnergySamples: 3, MinutesLeft: not null }, "fresh source resumes without duplicate weight");
Check(At(45000, 20000, temp: 97) is { MinutesLeft: null, ThermalGuard: false }, "expired source");
Check(At(48000, 48000) is { MinutesLeft: null, EnergySamples: 1 }, "sampling gap invalidates previous estimate");
Check(At(49000, 49000, true).TemperatureSamples == 1, "AC transition splits temperature");
Check(At(50000, 60000) is { EnergySamples: 0, TemperatureSamples: 0 }, "future source");
Check(At(500, 500) is { EnergySamples: 1, TemperatureSamples: 1 }, "monotonic clock restart");
Console.WriteLine("ALL ENDURANCE CHECKS PASSED");
