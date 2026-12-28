using System.Diagnostics;
using System.Text.Json;

// A read-only logger independent of the controller's polling interval. Only allowlisted
// numeric/status fields are copied. No app identifiers, SSIDs or window content.
internal static class Recorder
{
    private static readonly string[] Fields = {
        "Version", "Protocol", "InstanceId", "Revision", "ConfigRevision", "UpdatedAt", "ActiveScenario", "OwnerMode", "ProfileAccepted",
        "PowerSource", "LidKnown", "LidOpen", "CpuBusyPercent", "GpuBusyPercent", "VideoBusyPercent",
        "ComputeBusyPercent", "IdleMs", "PollMs", "LoadTier", "TargetEpp", "AppliedPpt", "AppliedCoStatus",
        "WakeSource", "CpuFanRpm100", "GpuFanRpm100", "TabletMode", "ChargerModeRaw",
        "Diagnostics.ServiceBuild", "Diagnostics.ProbeBuild", "Diagnostics.Blocked", "Diagnostics.Fullscreen", "Diagnostics.BackgroundCritical", "Diagnostics.DisplayHz", "Diagnostics.DisplaySampleMs", "Diagnostics.ThermalHold", "Diagnostics.PptMatched",
        "Sensors.SampleMs", "Sensors.SampledUtc", "Sensors.Quality", "Sensors.CoreWatts", "Sensors.PackageWatts",
        "Sensors.FastLimitW", "Sensors.SlowLimitW", "Sensors.C0", "Sensors.C1", "Sensors.Cc6", "Sensors.GfxMHz", "Sensors.Temp", "Energy.SampleMs",
        "Energy.SampledUtc", "Energy.Quality", "Energy.Watts", "Energy.RawRateMw", "Energy.RemainingWh"
    };

    private static Dictionary<string, JsonElement>? State(string path)
    {
        if (path == "-") return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is 0 or > 2097152) return null;
            using var data = JsonDocument.Parse(file);
            var result = new Dictionary<string, JsonElement>();
            foreach (string field in Fields)
            {
                var value = data.RootElement;
                foreach (var key in field.Split('.'))
                {
                    if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var next)) value = next;
                    else { value = default; break; }
                }
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number or JsonValueKind.String)
                    result[field] = value.Clone();
            }
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string? CheckConditions(BatterySample battery, Dictionary<string, JsonElement>? state, long elapsedMs, bool staticRun)
    {
        bool onBattery = battery.AcLineStatus == 0;
        if (staticRun || onBattery)
        {
            if (!battery.CanDischarge || battery.BatteryOnline != false || battery.RateMilliwatts == null) return "not_on_battery";
            if (battery.Percent is null or <= 40 or > 80) return "reserve";
        }
        if (state == null) return "no_snapshot";
        JsonElement Field(string key) => state.GetValueOrDefault(key);
        bool Has(string key, string expected) => Field(key).ValueKind == JsonValueKind.String && Field(key).GetString() == expected;
        long Number(string key) => Field(key).ValueKind == JsonValueKind.Number && Field(key).TryGetInt64(out long v) ? v : -1;
        if (!Has("PowerSource", onBattery ? "BAT" : "AC") || Field("LidKnown").ValueKind != JsonValueKind.True ||
            onBattery && Field("LidOpen").ValueKind != JsonValueKind.True) return "lid_or_power_changed";
        if (!Has("OwnerMode", "DaemonOwned") || Field("ProfileAccepted").ValueKind != JsonValueKind.True ||
            Field("Diagnostics.Blocked").ValueKind != JsonValueKind.False ||
            onBattery && Field("Diagnostics.PptMatched").ValueKind != JsonValueKind.True) return "control_not_confirmed";
        if (Field("UpdatedAt").ValueKind != JsonValueKind.String || !Field("UpdatedAt").TryGetDateTimeOffset(out var stamp) ||
            (battery.Utc - stamp).TotalSeconds is < -0.25 or > 18) return "stale_snapshot";
        if (Field("Diagnostics.ThermalHold").ValueKind != JsonValueKind.False ||
            Field("Sensors.Temp").ValueKind != JsonValueKind.Number || !Field("Sensors.Temp").TryGetDouble(out double temp) ||
            temp is <= 0 or >= 80 || Environment.TickCount64 - Number("Sensors.SampleMs") is < 0 or > 18000)
            return "temperature_or_guard";
        if (Number("IdleMs") < Math.Max(3000, elapsedMs - 20000)) return "input_detected";
        return null;
    }

    public static int Run(string[] args, StepWork? step = null)
    {
        bool isStatic = args[0] == "--record-static";
        int warmupSeconds = isStatic ? 120 : 0;
        if (args.Length != 7 || !int.TryParse(args[2], out var seconds) || !int.TryParse(args[3], out var interval) ||
            seconds is < 5 or > 3600 || interval is < 1 or > 30 || seconds % interval != 0 || args[5] is not ("A" or "B") ||
            isStatic && (seconds is < 480 or > 900 || interval > 5 || args[6] == "-") ||
            args[4].Length is < 1 or > 64 || args[4].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
        {
            Console.Error.WriteLine("--record output.jsonl seconds intervalSeconds pairId A|B state.json|-");
            Console.Error.WriteLine("--record-static output.jsonl 480..900 1..5 pairId A|B state.json (adds 120 s warmup)");
            return 2;
        }
        using var output = new StreamWriter(File.Open(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        void Emit(object item) { output.WriteLine(JsonSerializer.Serialize(item)); output.Flush(); }
        string runId = Guid.NewGuid().ToString("N");
        long frequency = Stopwatch.Frequency;
        var sampler = new BatterySampler();
        using var self = Process.GetCurrentProcess();
        var initialCpu = self.TotalProcessorTime;
        var recorderBuild = typeof(Recorder).Assembly.ManifestModule.ModuleVersionId;
        using var display = isStatic ? new StaticScreen() : null;
        Emit(new { @event = "run_start", schema = "rogx-battery-run/v2", runId, pairId = args[4], arm = args[5],
            startedUtc = DateTimeOffset.UtcNow, durationSeconds = seconds, intervalSeconds = interval,
            mode = isStatic ? "static" : step == null ? "record" : "step", warmupSeconds, workload = step?.Kind,
            recorderBuild, runtime = Environment.Version.ToString(), source = "SystemBatteryState",
            withSnapshot = args[6] != "-", monotonicFrequency = frequency, hardwareWrites = false });
        var start = Stopwatch.GetTimestamp();
        string reason = "completed";
        byte? initialSource = null;
        int count = 0;
        for (int i = 0; i <= seconds + warmupSeconds; i += interval)
        {
            long due = start + i * frequency;
            long wait = (due - Stopwatch.GetTimestamp()) * 1000 / frequency;
            if (wait > 0) Thread.Sleep((int)wait);
            long tick = Stopwatch.GetTimestamp();
            var b = sampler.Read(tick);
            var state = State(args[6]);
            Emit(new { @event = "sample", runId, sampleId = ++count, monotonicTicks = tick,
                monotonicFrequency = frequency, uptimeMs = Environment.TickCount64, utc = b.Utc,
                systemPowerStatusOk = b.PowerStatusRead, acLineStatus = b.AcLineStatus, batteryOnline = b.BatteryOnline,
                batteryLifePercent = b.Percent, batteryApiStatus = b.BatteryApiStatus, batteryPresent = b.BatteryPresent,
                charging = b.Charging, discharging = b.Discharging, maximumCapacityMWh = b.MaximumMWh,
                remainingCapacityMWh = b.RemainingMWh, rawRateU32 = b.RawRateU32,
                rawRateI32 = unchecked((int?)b.RawRateU32), displayOn = display?.DisplayOn, state });
            if (isStatic || step != null)
            {
                string? stop = CheckConditions(b, state, i * 1000L, isStatic);
                if (stop != null) { reason = stop; break; }
            }
            if (display != null)
            {
                if (display.DisplayOn != true) { reason = "screen_interrupted"; break; }
                if (!display.Hold()) { reason = "display_request_failed"; break; }
            }
            if (b.AcLineStatus is not (0 or 1)) { reason = "source_unknown"; break; }
            initialSource ??= b.AcLineStatus;
            if (initialSource != b.AcLineStatus) { reason = "source_changed"; break; }
            if (initialSource == 0 && b.Percent is null or <= 25) { reason = "reserve"; break; }
            if (Stopwatch.GetElapsedTime(due).TotalSeconds >= interval) { reason = "missed_deadline"; break; }
            if (step != null && i is >= 30 and < 60 && !step.RunUntil(due + frequency))
            {
                reason = "wrong_output";
                break;
            }
        }
        self.Refresh();
        Emit(new { @event = "run_stop", runId, sampleCount = count, stopReason = reason,
            elapsedSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds, cpuMs = (self.TotalProcessorTime - initialCpu).TotalMilliseconds,
            wsBytes = self.WorkingSet64, privateBytes = self.PrivateMemorySize64, step });
        return reason == "completed" ? 0 : 3;
    }
}
