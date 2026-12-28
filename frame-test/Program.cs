using System.Text.Json;
using RogxPowerDaemon;

if (args.Length > 0)
{
    if (args is ["--observe", var root, var process, var length, var output] &&
        int.TryParse(process, out int target) && target > 0 && int.TryParse(length, out int seconds) && seconds is >= 4 and <= 300)
    {
        using var wake = new AutoResetEvent(false);
        using var frames = new LiveFrames(root, () => wake.Set());
        using var report = new StreamWriter(File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        long end = Environment.TickCount64 + seconds * 1000L;
        long previous = 0;
        int total = 0;
        while (Environment.TickCount64 < end)
        {
            frames.Read(target, true, 60);
            long now = Environment.TickCount64;
            foreach (var sample in frames.NewSamples)
            {
                if (sample.AtMs <= previous || sample.AtMs > now || now - sample.AtMs > 10100)
                    throw new InvalidDataException("Stale, duplicate or out-of-order frame.");
                previous = sample.AtMs;
                total++;
            }
            if (frames.CanControl && now - previous > 2100) throw new InvalidDataException("Stale frame feedback.");
            report.WriteLine(JsonSerializer.Serialize(new { now, total, frames.NewSamples, frames.Status }));
            wake.WaitOne(1500);
        }
        frames.Read(0, false);
        Assert(total > 0 && frames.NewSamples.Count == 0 && !frames.CanControl, "live source emits only timestamped displayed frames and stops");
        return;
    }
    if (args is ["--csv", var file, var pid] && int.TryParse(pid, out var sourcePid))
    {
        var session = new DisplayFrameCsvSession(sourcePid, 1);
        var rows = new List<DisplayFrameRow>();
        foreach (string line in File.ReadLines(file))
            if (session.TryRead(line, out var row) && row is not null) rows.Add(row);
        string? chain = DisplayFrameAnalysis.SelectPrimarySwapChain(rows);
        Assert(chain is not null, "found a displayed swap chain");
        var selected = rows.Where(row => row.SwapChain == chain).ToArray();
        var statistics = DisplayFrameAnalysis.Calculate(selected, session.HasDroppedColumn, 60, 0, 0);
        Console.WriteLine(JsonSerializer.Serialize(new { statistics, session.DuplicateRows, session.InvalidDropFlags,
            Unmapped = selected.Count(row => row.Disposition == DisplayFrameDisposition.Displayed &&
                (row.PresentQpc is null || row.DisplayDelayMs is null)) }));
        return;
    }
    throw new ArgumentException("Use --csv path pid or --observe daemonRoot pid seconds newReportPath.");
}

string path = Path.Combine(Path.GetTempPath(), $"rogx-frame-test-{Guid.NewGuid():N}.csv");
Environment.SetEnvironmentVariable("ROGX_PRESENTMON_CSV", path);
try
{
    TestProductionDisplayPath();
    TestProductionCsvReplay();
    File.WriteAllText(path, "Application,ProcessID,MsBetweenDisplayChange\nold.exe,22,16\n");
    using var source = new FrameSource();
    Assert(source.Read(11, true) is null, "pre-existing rows are ignored");
    File.AppendAllText(path, "game.exe,11,16.0\nother.exe,22,12.0\ngame.exe,11,16.0\n");
    Assert(source.Read(11, true) is not null, "new foreground rows are consumed");
    Assert(source.Read(11, true) is null, "same rows are not returned twice");
    using (JsonDocument status = JsonDocument.Parse(JsonSerializer.Serialize(source.Status)))
    {
        JsonElement root = status.RootElement;
        Assert(root.GetProperty("Samples").GetInt64() == 2, "background PID is excluded");
        Assert(root.GetProperty("FrameSequence").GetInt64() == 2, "frame sequence advances once per accepted frame");
        Assert(root.GetProperty("LastSampleAtMs").GetInt64() > 0, "last valid sample time is exposed");
        Assert(Math.Abs(root.GetProperty("FrameTimeMs").GetDouble() - 16) < 0.001, "median frame time");
    }
    Assert(source.Read(22, true) is null, "PID switch ignores already-existing history");
    File.AppendAllText(path, "other.exe,22,20.0\n");
    Assert(source.Read(22, true) is not null, "PID switch accepts subsequent foreground frames");
    using (JsonDocument status = JsonDocument.Parse(JsonSerializer.Serialize(source.Status)))
        Assert(status.RootElement.GetProperty("FrameSequence").GetInt64() == 1, "sequence resets for the new PID window");

    TestIntervalColumn("Application,ProcessID,MsBetweenPresents\nlegacy.exe,31,10.0\n", 31, path, "legacy interval column accepted");
    TestIntervalColumn("Application,ProcessId,MsBetweenDisplayChanges\nnew.exe,32,12.5\n", 32, path, "alternate newer column names accepted");
    Environment.SetEnvironmentVariable("ROGX_PRESENTMON_CSV", null);
    using (var defaultSource = new FrameSource())
    using (JsonDocument defaultStatus = JsonDocument.Parse(JsonSerializer.Serialize(defaultSource.Status)))
        Assert(defaultStatus.RootElement.GetProperty("Path").GetString() == @"C:\ProgramData\RogxPowerDaemon\PilotData\frames.csv", "authorized local CSV is the default path");

    string bulkPath = Path.Combine(Path.GetTempPath(), $"rogx-frame-bulk-{Guid.NewGuid():N}.csv");
    try
    {
        File.WriteAllText(bulkPath, "Application,ProcessID,MsBetweenDisplayChange\n");
        Environment.SetEnvironmentVariable("ROGX_PRESENTMON_CSV", bulkPath);
        using var bulk = new FrameSource();
        Assert(bulk.Read(41, true) is null, "bulk input skips historical rows");
        File.AppendAllText(bulkPath, string.Concat(Enumerable.Repeat("game.exe,41,16.0\n", 600)));
        Assert(bulk.Read(41, true) is not null, "bounded batch consumes initial frame rows");
        using (JsonDocument first = JsonDocument.Parse(JsonSerializer.Serialize(bulk.Status)))
            Assert(first.RootElement.GetProperty("Samples").GetInt64() == 512, "one call processes no more than the row budget");
        Assert(bulk.Read(41, true) is not null, "buffered rows continue without another disk read");
        Assert(bulk.Read(41, true) is null, "fully consumed batch is not duplicated");
        using (JsonDocument final = JsonDocument.Parse(JsonSerializer.Serialize(bulk.Status)))
            Assert(final.RootElement.GetProperty("Samples").GetInt64() == 600, "all rows are consumed exactly once");
    }
    finally
    {
        File.Delete(bulkPath);
        Environment.SetEnvironmentVariable("ROGX_PRESENTMON_CSV", path);
    }
    Console.WriteLine("PASS: fresh-only ingestion, PID filtering, duplicate suppression, sequence/time status, old/new schemas");
}
finally
{
    File.Delete(path);
}

static void TestIntervalColumn(string initial, int processId, string path, string description)
{
    File.WriteAllText(path, initial);
    using var source = new FrameSource();
    Assert(source.Read(processId, true) is null, $"{description} ignores old data");
    File.AppendAllText(path, initial[(initial.IndexOf('\n') + 1)..]);
    Assert(source.Read(processId, true) is not null, description);
}

static void TestProductionDisplayPath()
{
    const string header = "Application,ProcessID,SwapChainAddress,CPUStartQPC,MsBetweenDisplayChange,MsBetweenPresents,Dropped";
    const long startTicks = 639025120000000000;
    var session = new DisplayFrameCsvSession(11, startTicks);
    Assert(!session.TryRead(header, out _), "production PresentMon header is consumed");
    Assert(!session.TryRead("\"game, exe\",22,0x01,1,16.0,17.0,0", out _), "production parser excludes other PID");
    Assert(session.TryRead("\"game, exe\",11,0x01,1,16.0,17.0,0", out DisplayFrameRow? first), "quoted application CSV row parses");
    Assert(first is not null && first.Disposition == DisplayFrameDisposition.Displayed, "display interval is classified as a displayed frame");
    Assert(first is not null && first.ProcessStartTimeUtcTicks == startTicks && first.PresentIntervalMs == 17.0, "PID start identity and submit interval are separate from display interval");
    Assert(!session.TryRead("\"game, exe\",11,0x01,1,18.0,19.0,0", out _), "duplicate PresentMon identity is suppressed");
    Assert(session.DuplicateRows == 1, "production parser retains duplicate-row quality count");
    Assert(session.TryRead("game.exe,11,0x01,2,0.0,16.0,1", out DisplayFrameRow? dropped), "dropped row is preserved");
    Assert(dropped is not null && dropped.Disposition == DisplayFrameDisposition.Dropped && dropped.DispositionReason.Contains("Dropped=1"), "drop cause is retained");
    Assert(session.TryRead("game.exe,11,0x01,3,1200.0,1201.0,0", out DisplayFrameRow? longFrame), "long displayed frame is preserved");
    Assert(longFrame is not null && longFrame.IsLongFrame && longFrame.DisplayIntervalMs == 1200.0, "long display frame remains in the display statistics input");
    Assert(session.TryRead("game.exe,11,0x01,4,120001.0,120001.0,0", out DisplayFrameRow? overLimit), "over-limit frame row is retained for quality reporting");
    Assert(overLimit is not null && overLimit.Disposition == DisplayFrameDisposition.TooLong, "over-120-second frame is classified separately");
    Assert(session.TryRead("game.exe,11,0x01,5,0,16,0", out DisplayFrameRow? notDisplayed), "non-displayed row is preserved");
    Assert(notDisplayed is not null && notDisplayed.Disposition == DisplayFrameDisposition.NotDisplayed, "zero display interval is not counted as a displayed frame");

    var timed = new DisplayFrameCsvSession(11, startTicks);
    timed.TryRead("ProcessID,SwapChainAddress,msBetweenDisplayChange,Dropped,TimeInSeconds,msUntilDisplayed,QPCTime", out _);
    var clock = new DisplayClock(10_000_000, 5000, 10_000_000);
    Assert(timed.TryRead("11,0x22,16.6,0,0.1,11.4,11000000", out var mapped) && mapped is not null &&
        clock.At(mapped) == 5111, "V1 displayed time is the QPC of Present plus display delay");
    Assert(timed.TryRead("11,0x22,16.6,0,0.1,12.1,11200000", out var next) && next is not null &&
        clock.At(next) == 5132, "QPC distinguishes rounded relative timestamps");
    Assert(timed.TryRead("11,0x22,16.6,0,0.3,12.1,0", out var invalid) && invalid is not null &&
        clock.At(invalid) is null && clock.At(first!) is null, "unanchored rows cannot be used as fresh energy measurements");
    Assert(timed.TryRead("11,0x22,16.6,,0.4,-1,9000000", out var badDelay) && badDelay is not null &&
        clock.At(badDelay) is null && timed.InvalidDropFlags == 1, "bad display delay or drop flag degrades the sample");

    var replacementProcess = new DisplayFrameCsvSession(11, startTicks + TimeSpan.TicksPerSecond);
    Assert(!replacementProcess.TryRead(header, out _), "replacement process starts a fresh CSV session");
    Assert(replacementProcess.TryRead("game.exe,11,0x01,1,16.0,17.0,0", out DisplayFrameRow? replacement), "same PID with a new start time is accepted as a different process lifetime");
    Assert(replacement is not null && replacement.ProcessStartTimeUtcTicks != first!.ProcessStartTimeUtcTicks, "process start time distinguishes PID reuse");

    var chainRows = new List<DisplayFrameRow>();
    for (int i = 0; i < 2; i++) chainRows.Add(CreateFrame(i, "0x01", 16.0));
    for (int i = 0; i < 3; i++) chainRows.Add(CreateFrame(i + 10, "0x02", 16.0));
    Assert(DisplayFrameAnalysis.SelectPrimarySwapChain(chainRows) == "0x02", "main swap chain uses highest displayed-row count");
    chainRows.Add(CreateFrame(20, "0x01", 16.0));
    chainRows.Add(CreateFrame(21, "0x01", 16.0));
    chainRows.Add(CreateFrame(22, "0x02", 16.0));
    Assert(DisplayFrameAnalysis.SelectPrimarySwapChain(chainRows) == "0x01", "main swap chain selection follows the active displayed-frame majority");

    var measured = new List<DisplayFrameRow>();
    for (int i = 0; i < 99; i++) measured.Add(CreateFrame(i, "0x10", 16.0));
    measured.Add(CreateFrame(99, "0x10", 100.0));
    DisplayFrameStatistics statistics = DisplayFrameAnalysis.Calculate(measured, true, 60, 0, 0);
    Assert(statistics.Samples == 100 && statistics.FrameTimeMs == 16.0, "P50 counts only display-change intervals");
    Assert(statistics.P95DisplayIntervalMs == 16.0 && statistics.P99DisplayIntervalMs == 16.0, "P95 and P99 use nearest-rank display intervals");
    Assert(statistics.OnePercentLowFps == 10.0, "1% low averages the slowest ceil(N times 1%) display intervals");
    Assert(statistics.TargetFrameBudgetMs.HasValue && Math.Abs(statistics.TargetFrameBudgetMs.Value - (1000.0 / 60)) < 0.001, "target frame budget is 1000 divided by target FPS");
    Assert(statistics.TargetBudgetOverruns == 1, "budget overrun uses 1.5 times the explicit target frame budget");
    Assert(statistics.MedianMultiplierStutters == 1, "median-multiplier stutters are reported separately");
    Assert(statistics.TargetBudgetOverrunsPerMinute.HasValue && Math.Abs(statistics.TargetBudgetOverrunsPerMinute.Value - (60000.0 / 1684.0)) < 0.001, "overruns per minute can be recalculated from included display intervals");
    Assert(DisplayFrameAnalysis.Calculate(measured, true, 0, 0, 0).TargetBudgetOverruns is null, "target-budget statistics are unavailable without a supplied target FPS");

    var alternate = new DisplayFrameCsvSession(31, startTicks);
    Assert(!alternate.TryRead("ProcessId,SwapChainAddress,CPUStartTime,MsBetweenDisplayChanges,MsBetweenPresent,Dropped", out _), "alternate production schema header is accepted");
    Assert(alternate.TryRead("31,0x31,100.0,12.5,13.5,0", out DisplayFrameRow? alternateRow), "alternate display and submit interval column names are parsed");
    Assert(alternateRow is not null && alternateRow.DisplayIntervalMs == 12.5 && alternateRow.PresentIntervalMs == 13.5, "alternate schema still separates display and submit intervals");

    using var live = new LiveFrames(Path.GetTempPath());
    live.Read(0, false);
    using (JsonDocument liveStatus = JsonDocument.Parse(JsonSerializer.Serialize(live.Status)))
        Assert(!liveStatus.RootElement.GetProperty("Available").GetBoolean(), "production LiveFrames remains safely disabled without launching capture");
}

static void TestProductionCsvReplay()
{
    string path = Path.Combine(Path.GetTempPath(), $"rogx-production-frame-replay-{Guid.NewGuid():N}.csv");
    const long processStart = 639025120000000000;
    var parser = new DisplayFrameCsvSession(77, processStart);
    const string header = "Application,ProcessID,SwapChainAddress,CPUStartQPC,MsBetweenDisplayChange,MsBetweenPresents,Dropped";
    var replayRows = new List<string>();
    replayRows.Add(header);
    replayRows.Add("game.exe,88,0x88,1,16.0,17.0,0");
    replayRows.Add("game.exe,77,0x77,2,16.0,17.0,0");
    replayRows.Add("game.exe,77,0x77,3,0.0,16.0,1");
    replayRows.Add("game.exe,77,0x77,4,1201.0,1202.0,0");
    try
    {
        File.WriteAllLines(path, replayRows);
        var parsed = new List<DisplayFrameRow>();
        foreach (string line in File.ReadLines(path))
            if (parser.TryRead(line, out DisplayFrameRow? row) && row is not null) parsed.Add(row);
        Assert(parsed.Count == 3, "isolated CSV fixture is replayed through the production LiveFrames parser");
        Assert(parsed[0].ProcessId == 77 && parsed[0].ProcessStartTimeUtcTicks == processStart, "CSV replay pins rows to PID and process start time");
        Assert(parsed[0].Disposition == DisplayFrameDisposition.Displayed && parsed[1].Disposition == DisplayFrameDisposition.Dropped && parsed[2].IsLongFrame, "CSV replay preserves displayed, dropped, and long-frame classifications");
        Assert(parsed[2].PresentIntervalMs == 1202.0 && parsed[2].DisplayIntervalMs == 1201.0, "CSV replay retains distinct display and submit intervals");
    }
    finally
    {
        File.Delete(path);
    }
}
static DisplayFrameRow CreateFrame(int index, string chain, double interval) => new(
    11,
    639025120000000000,
    chain,
    index.ToString(System.Globalization.CultureInfo.InvariantCulture),
    interval,
    interval + 1,
    false,
    DisplayFrameDisposition.Displayed,
    "Displayed");
static void Assert(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {description}");
    Console.WriteLine($"PASS: {description}");
}
