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
        new(now, false, false, true, owned, battery, 12, 40, 70, 15, 40, 0, 0, 8, 14, 50, 55, frame, activity)
        { EnergySampleMs = now };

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
            Check(learnedEngine.RecordFrameEnergyWindow(Sample(2920 + i * 2000 + (tier == LoadTier.Work ? 6000 : 0)), tier, "matched-" + i, 120, 2,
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
    var windowSample = Sample(1360, 16);
    EfficiencyResult? windowState = null;
    for (int i = 0; i < 60; i++) windowState = windowEngine.Update(Sample(300 + i, 16), LoadTier.Work, 60, true);
    bool recorded = windowEngine.RecordFrameEnergyWindow(windowSample, LoadTier.Work, "window-1", 60, 1, 0.0033, 60, true);
    bool duplicateWindow = windowEngine.RecordFrameEnergyWindow(windowSample, LoadTier.Work, "window-1", 60, 1, 0.0033, 60, true);
    bool overlapWindow = windowEngine.RecordFrameEnergyWindow(Sample(1860), LoadTier.Work, "window-overlap", 60, 1, 0.0033, 60, true);
    bool missingEnergy = windowEngine.RecordFrameEnergyWindow(windowSample with { Watts = null }, LoadTier.Work, "window-2", 60, 1, null, 60, true);
    Check(recorded && !duplicateWindow && !overlapWindow && !missingEnergy, "Frame windows must reject duplicate, overlapping or missing-energy segments");

    var automatic = new Efficiency(Path.Combine(dataDirectory, "automatic-frame-energy"));
    for (int i = 0; i < 1252; i++)
    {
        long frameAt = 1000 + i * 16;
        automatic.Update(Sample(frameAt, 16) with { EnergySampleMs = frameAt - frameAt % 1000 }, LoadTier.Work, 60, true);
    }
    string automaticPath = Path.Combine(dataDirectory, "automatic-frame-energy", "efficiency-v1.json");
    using var automaticData = System.Text.Json.JsonDocument.Parse(File.ReadAllText(automaticPath));
    var automaticFrame = automaticData.RootElement.GetProperty("FrameEnergy").EnumerateObject().Single().Value;
    double measuredWh = automaticFrame.GetProperty("WattHours").GetDouble();
    Check(Math.Abs(measuredWh - 12 * 20 / 3600.0) < 0.00001, "Reused battery readings must contribute energy only once per energy timestamp");
    var automaticReloaded = new Efficiency(Path.Combine(dataDirectory, "automatic-frame-energy"));
    var automaticResult = automaticReloaded.Update(Sample(3000, 16), LoadTier.Work, 60, true);
    Check(automaticResult.CompletionSamples > 0, "Update learn=true must automatically integrate real battery watts and stable frame samples");

    var legacyDirectory = Path.Combine(dataDirectory, "legacy-v1");
    Directory.CreateDirectory(legacyDirectory);
    string legacyKey = "local-hash-A|False|False|game|interactive|" +
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("build")) + "|" + (int)LoadTier.Work;
    var legacyData = new
    {
        Version = 1,
        Completions = new Dictionary<string, object>
        {
            [legacyKey] = new { Seconds = 36.0, Samples = 3, Units = 300.0, WattHours = 1.0, UpdatedUtcTicks = DateTime.UtcNow.Ticks }
        }
    };
    File.WriteAllText(Path.Combine(legacyDirectory, "efficiency-v1.json"), System.Text.Json.JsonSerializer.Serialize(legacyData));
    var legacyResult = new Efficiency(legacyDirectory).Update(Sample(4000), LoadTier.Work, 60, true);
    Check(legacyResult.CompletionSamples == 3, "Version 1 completion records must remain loadable");

    var markedActivity = activity with { AppId = new string('a', 32) };
    var marked = new Efficiency(Path.Combine(dataDirectory, "marked-task"));
    var taskStart = Sample(5000) with { Activity = markedActivity, RemainingWh = 40, EnergySampleMs = 5000 };
    marked.Mark("start", taskStart, LoadTier.Work, true);
    var repeatedBattery = taskStart with { NowMs = 55000, RemainingWh = 39 };
    bool staleTaskRejected = false;
    try { marked.Mark("complete", repeatedBattery, LoadTier.Work, true); }
    catch (InvalidOperationException) { staleTaskRejected = true; }
    Check(staleTaskRejected, "A repeated battery energy timestamp must not complete a marked task");
    var taskEnd = repeatedBattery with { EnergySampleMs = 55000 };
    marked.Mark("complete", taskEnd, LoadTier.Work, true);
    bool duplicateTaskRejected = false;
    try { marked.Mark("complete", taskEnd, LoadTier.Work, true); }
    catch (InvalidOperationException) { duplicateTaskRejected = true; }
    Check(duplicateTaskRejected, "A completed task segment cannot be recorded twice");

    var measured = marked.Describe(taskStart, LoadTier.Work, true);
    Check(measured.CurrentSamples == 1 && measured.Completions == 1 && !measured.Measuring, "Evidence count includes completed tasks only");
    marked.Mark("start", taskStart, LoadTier.Work, true);
    marked.CheckTask(taskStart with { NowMs = 6000, EnergySampleMs = 4000 }, LoadTier.Work, true);
    Check(marked.Measuring, "A cached pre-start sample must not cancel a new measurement");
    marked.CheckTask(taskStart with { Activity = markedActivity with { TaskProcessStartedUtc = 100 } }, LoadTier.Work, true);
    Check(!marked.Measuring, "Process replacement invalidates the task even if app and PID are unchanged");
    marked.Mark("start", taskStart, LoadTier.Work, true);
    marked.CheckTask(taskStart with { Activity = markedActivity with { Kind = "task-2" } }, LoadTier.Work, true);
    Check(!marked.Measuring, "A changed workload group cancels an active measurement");
    marked.Mark("start", taskStart, LoadTier.Work, true);
    marked.CheckTask(taskStart, LoadTier.Light, true);
    Check(!marked.Measuring, "A changed manual tier cancels a measurement");
    var other = taskStart with { Activity = markedActivity with { AppId = new string('c',32) } };
    marked.RecordTaskCompletion(other, LoadTier.Light, "task", 1, 60, 0.2, true);
    marked.Forget(markedActivity.AppId);
    var reloaded = new Efficiency(Path.Combine(dataDirectory, "marked-task"));
    Check(reloaded.Describe(taskStart, LoadTier.Work, false).Completions == 0 &&
        reloaded.Describe(other, LoadTier.Work, false).Completions == 1, "Deleting one application is durable and preserves other records");
    var invalid = Path.Combine(dataDirectory, "unsupported");
    Directory.CreateDirectory(invalid);
    string damaged = Path.Combine(invalid, "efficiency-v1.json");
    File.WriteAllText(damaged, "malformed");
    var damagedModel = new Efficiency(invalid);
    Check(!damagedModel.StorageAvailable && !damagedModel.PreferLower(taskStart, LoadTier.Work), "Unreadable data pauses learning");
    try { damagedModel.Forget(markedActivity.AppId); } catch (IOException) { }
    Check(File.ReadAllText(damaged) == "malformed", "Do not overwrite unreadable evidence");
    var failedWrite = Path.Combine(dataDirectory, "storage-error");
    var fault = new Efficiency(failedWrite);
    Directory.CreateDirectory(Path.Combine(failedWrite, "efficiency-v1.json"));
    try { fault.RecordTaskCompletion(taskStart, LoadTier.Work, "task", 1, 60, 0.2, true); } catch (IOException) { }
    Check(fault.Describe(taskStart, LoadTier.Work, true).Completions == 0 && fault.StorageError != null,
        "Failed persistence must roll back the in-memory aggregate");
    var result = new Efficiency(Path.Combine(dataDirectory, "tail"));
    EfficiencyResult? tail = null;
    for (int i = 0; i < 100; i++) tail = result.Update(Sample(1000 + i * 16, i == 5 ? 100 : 16), LoadTier.Work, 60, false);
    Check(tail!.Stutters == 1 && tail.FrameP99Ms == 16 && tail.OnePercentLowFps == 10, "The 1% low statistic is independent of P99");
    for (int i = 100; i < 225; i++) tail = result.Update(Sample(1000 + i * 16), LoadTier.Work, 60, false);
    Check(tail!.Stutters == 0, "Windowed stutters expire");
    result.ResetFrames();
    Check(result.Update(Sample(5000), LoadTier.Work, 60, true).OnePercentLowFps == null, "Short samples cannot claim 1% low");
    foreach (string kind in new[] { "future", "frozen", "outlier" })
    {
        var directory = Path.Combine(dataDirectory, kind);
        var check = new Efficiency(directory);
        for (int i = 0; i < 1252; i++)
        {
            long at = 1000 + i * 16;
            check.Update(Sample(at, kind == "outlier" && i == 500 ? 130 : 16) with
                { EnergySampleMs = kind == "future" ? at + 1 : at - at % 1000 }, LoadTier.Work, 60, true, kind != "frozen");
        }
        Check(!File.Exists(Path.Combine(directory, "efficiency-v1.json")), $"{kind} must not become an accepted energy window");
    }

    var impossibleTask = new Efficiency(Path.Combine(dataDirectory, "impossible-task"));
    bool impossibleOutputRejected = false;
    try { impossibleTask.RecordTaskCompletion(Sample(6000), LoadTier.Work, "build", 10, 10, 1, true); }
    catch (ArgumentOutOfRangeException) { impossibleOutputRejected = true; }
    Check(impossibleOutputRejected, "Physically impossible task energy must be rejected");
    var noLearning = new Efficiency(Path.Combine(dataDirectory, "no-learning"));
    noLearning.RecordTaskCompletion(Sample(200), LoadTier.Work, "ignored", 1, 1, 0.1, false);
    Check(!File.Exists(Path.Combine(dataDirectory, "no-learning", "efficiency-v1.json")), "learn=false must not persist task data");

    var blocked = new Efficiency(Path.Combine(dataDirectory, "blocked"));
    var critical = activity with { BackgroundCritical = true };
    var noControl = Sample(1000) with { Activity = critical };
    Check(blocked.Update(noControl, LoadTier.Work, 60, true).Suggested == LoadTier.Work, "Critical background task must prevent control");

    var lowBattery = Sample(1001, battery: 15);
    Check(blocked.Update(lowBattery, LoadTier.Work, 60, true).Suggested == LoadTier.Work, "Low battery must prevent a boost");
    Console.WriteLine("PASS: fresh battery integration, frame-window isolation, legacy load, task guards, learn-off and safety holds");
}
finally
{
    Directory.Delete(dataDirectory, true);
}
