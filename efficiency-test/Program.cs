using RogxPowerDaemon;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

string dataDirectory = Path.Combine(Path.GetTempPath(), "rogx-efficiency-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dataDirectory);
try
{
    var engine = new Efficiency(dataDirectory);
    var activity = new ActivitySignal(0, "interactive", "local-hash-A", "game", 42, false, true, false);
    PowerSample Sample(long now, double? frame = 16.0, int battery = 70, bool owned = true) =>
        new(now, false, false, true, owned, battery, 12, 40, 70, 15, 40, 0, 0, 8, 14, 50, 55, frame, activity);

    Check(engine.Update(Sample(1), LoadTier.Work, 60, true).Suggested == LoadTier.Work, "Short frame history must hold tier");
    for (int i = 1; i <= 40; i++)
    {
        engine.RecordTaskCompletion(Sample(i + 1), LoadTier.Work, "build", 100, 12, 0.5, true);
        engine.RecordTaskCompletion(Sample(i + 1), LoadTier.Light, "build", 100, 14, 0.4, true);
    }
    var learnedEngine = new Efficiency(dataDirectory);
    var learned = learnedEngine.Update(Sample(2), LoadTier.Work, 60, true);
    Check(learned.CompletionSamples == 80 && learned.BestMeasuredWhPerUnit is null, "Task completion evidence must persist without implying an unmeasured tier comparison");
    for (int i = 0; i < 35; i++) learned = learnedEngine.Update(Sample(100 + i, 16.0), LoadTier.Work, 60, true);
    Check(learned.Suggested == LoadTier.Work, "Task energy cannot substitute for measured frame energy");
    foreach (var tier in new[] { LoadTier.Light, LoadTier.Work })
    {
        for (int i = 1; i <= 120; i++) learnedEngine.Update(Sample(1000 + 16 * i), tier, 60, true);
        for (int i = 0; i < 3; i++)
            Check(learnedEngine.RecordFrameEnergyWindow(Sample(2920), tier, "matched-" + i, 120, 2,
                tier == LoadTier.Work ? 0.01 : 0.008, 60, true), "Matched frame windows should be accepted");
    }
    learned = learnedEngine.Update(Sample(2936), LoadTier.Work, 60, true);
    Check(learned.Suggested == LoadTier.Light && Math.Abs(learned.BestMeasuredWhPerUnit.GetValueOrDefault() - 0.008 / 120) < 0.000001, "Stable frame target and matched frame evidence should suggest one lower tier");

    var switchedApp = activity with { AppId = "local-hash-B" };
    var afterSwitch = engine.Update(Sample(200, 16) with { Activity = switchedApp }, LoadTier.Work, 60, true);
    Check(afterSwitch.FrameSamples == 1, "Switching AppId must clear the previous application's frame window");
    var duplicate = engine.Update(Sample(200, 16) with { Activity = switchedApp }, LoadTier.Work, 60, true);
    Check(duplicate.FrameSamples == 1, "Duplicate timestamps must not add duplicate frame samples");
    var missingFrame = engine.Update(Sample(201, null) with { Activity = switchedApp }, LoadTier.Work, 60, true);
    Check(missingFrame.FrameSamples == 1, "Missing frame time must be skipped");

    var windowEngine = new Efficiency(Path.Combine(dataDirectory, "frame-window"));
    var windowSample = Sample(300, 16);
    EfficiencyResult? windowState = null;
    for (int i = 0; i < 60; i++) windowState = windowEngine.Update(Sample(300 + i, 16), LoadTier.Work, 60, true);
    bool recorded = windowEngine.RecordFrameEnergyWindow(windowSample, LoadTier.Work, "window-1", 60, 1, 0.8, 60, true);
    bool duplicateWindow = windowEngine.RecordFrameEnergyWindow(windowSample, LoadTier.Work, "window-1", 60, 1, 0.8, 60, true);
    bool missingEnergy = windowEngine.RecordFrameEnergyWindow(windowSample with { Watts = null }, LoadTier.Work, "window-2", 60, 1, null, 60, true);
    Check(recorded && !duplicateWindow && !missingEnergy, "Stable real frame window must persist once and skip duplicate or missing-energy windows");

    var automatic = new Efficiency(Path.Combine(dataDirectory, "automatic-frame-energy"));
    for (int i = 0; i < 1252; i++) automatic.Update(Sample(1000 + i * 16, 16), LoadTier.Work, 60, true);
    var automaticReloaded = new Efficiency(Path.Combine(dataDirectory, "automatic-frame-energy"));
    var automaticResult = automaticReloaded.Update(Sample(3000, 16), LoadTier.Work, 60, true);
    Check(automaticResult.CompletionSamples > 0, "Update learn=true must automatically integrate real battery watts and stable frame samples");

    var noLearning = new Efficiency(Path.Combine(dataDirectory, "no-learning"));
    noLearning.RecordTaskCompletion(Sample(200), LoadTier.Work, "ignored", 1, 1, 0.1, false);
    Check(!File.Exists(Path.Combine(dataDirectory, "no-learning", "efficiency-v1.json")), "learn=false must not persist task data");

    var blocked = new Efficiency(Path.Combine(dataDirectory, "blocked"));
    var critical = activity with { BackgroundCritical = true };
    var noControl = Sample(1000) with { Activity = critical };
    Check(blocked.Update(noControl, LoadTier.Work, 60, true).Suggested == LoadTier.Work, "Critical background task must prevent control");

    var lowBattery = Sample(1001, battery: 15);
    Check(blocked.Update(lowBattery, LoadTier.Work, 60, true).Suggested == LoadTier.Work, "Low battery must prevent a boost");
    Console.WriteLine("PASS: frame-window gating, per-tier completion persistence, measured low-tier comparison, learn-off, critical-task hold, low-battery hold");
}
finally
{
    Directory.Delete(dataDirectory, true);
}
