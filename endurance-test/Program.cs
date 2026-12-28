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
Console.WriteLine("ALL ENDURANCE CHECKS PASSED");
