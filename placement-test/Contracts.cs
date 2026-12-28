namespace RogxPowerDaemon;

internal enum LoadTier { Fixed, Idle, Light, Work, Compute, Graphics }
internal sealed record ActivitySignal(long IdleMs, string Kind, string AppId, string Category, int ProcessId, bool Launched, bool Fullscreen, bool BackgroundCritical);
internal sealed record PowerSample(long NowMs, bool Online, bool Pd, bool Open, bool Owned, int Battery, double? Watts, double? RemainingWh, double? FullWh, double? Cpu, double? Gpu, double? Compute, double? Video, double? CoreWatts, double? PackageWatts, double? Cc6, double? Temp, double? FrameMs, ActivitySignal Activity);
