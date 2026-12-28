namespace RogxPowerDaemon;

internal sealed record ActivitySignal(long IdleMs, string Kind, string AppId, string Category,
    int ProcessId, bool Launched, bool Fullscreen, bool BackgroundCritical)
{
    // The measured process can remain selected while Pilot or its tray popup has focus.
    public int TaskProcessId { get; init; }
    public long TaskProcessStartedUtc { get; init; }
    public long AppBuild { get; init; }
    public string? ProbeVersion { get; init; }
    public Guid? ProbeBuild { get; init; }
    public string? ProbeRuntime { get; init; }
    public int? DisplayHz { get; init; }
    public long? DisplaySampleMs { get; init; }
    public string? DisplayStatus { get; init; }

    public bool DisplayFresh(long now) => DisplayHz is >= 20 and <= 500 && DisplaySampleMs is long stamp &&
        stamp >= 0 && now >= stamp && now - stamp <= 15000;
}

internal sealed record PowerSample(long NowMs, bool Online, bool Pd, bool Open, bool Owned,
    int Battery, double? Watts, double? RemainingWh, double? FullWh, double? Cpu,
    double? Gpu, double? Compute, double? Video, double? CoreWatts, double? PackageWatts,
    double? Cc6, double? Temp, double? FrameMs, ActivitySignal Activity)
{
    // Source timestamps are monotonic. The controller can reuse a physical sample for several ticks.
    public long? EnergySampleMs { get; init; }
    public long? SensorSampleMs { get; init; }
}
