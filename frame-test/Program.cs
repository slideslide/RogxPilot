using System.Text.Json;
using RogxPowerDaemon;

string path = Path.Combine(Path.GetTempPath(), $"rogx-frame-test-{Guid.NewGuid():N}.csv");
Environment.SetEnvironmentVariable("ROGX_PRESENTMON_CSV", path);
try
{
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

static void Assert(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {description}");
    Console.WriteLine($"PASS: {description}");
}
