using System.Globalization;
using System.Text.Json;

namespace RogxPowerDaemon;

internal sealed record EfficiencyResult(LoadTier Suggested, string Reason)
{
    public double? FrameP99Ms { get; init; }
    public double? OnePercentLowFps { get; init; }
    public int Stutters { get; init; }
    public int FrameSamples { get; init; }
    public int CompletionSamples { get; init; }
    public double? BestMeasuredWhPerUnit { get; init; }
}

internal sealed class Efficiency
{
    private const int FrameWindow = 120;
    private const int MinimumFrameSamples = 30;
    private const int MinimumCompletionSamples = 3;
    private const int MaximumPersistedEntries = 512;
    private const int MaximumSamplesPerEntry = 1000;
    private const double MaximumMeasuredWh = 100000;
    private const double MaximumMeasuredUnits = 1000000000;
    private const long EvidenceLifetimeMs = 30L * 24 * 60 * 60 * 1000;
    private readonly object _gate = new();
    private readonly string _dataPath;
    private readonly Queue<double> _frames = new();
    private Dictionary<string, CompletionAggregate> _completions = new(StringComparer.Ordinal);
    private Dictionary<string, FrameEnergyAggregate> _frameEnergy = new(StringComparer.Ordinal);
    private string _activeFrameKey = string.Empty;
    private long _lastFrameAt = long.MinValue;
    private readonly Guid _session = Guid.NewGuid();
    private int _goodSamples;
    private int _badSamples;
    private double _budgetMs;
    private int _activeFrameSamples;
    private int _energyWindowRenderedFrames;
    private double _energyWindowWh;
    private long _energyWindowStartedAt;
    private long _energyLastAt;
    private double _energyLastWatts;
    private long _energyWindowNumber;

    private sealed class CompletionAggregate
    {
        public double Seconds { get; set; }
        public int Samples { get; set; }
        public double Units { get; set; }
        public double WattHours { get; set; }
        public long UpdatedUtcTicks { get; set; }
    }

    private sealed class FrameEnergyAggregate
    {
        public Guid Session { get; set; }
        public int Samples { get; set; }
        public double Frames { get; set; }
        public double WattHours { get; set; }
        public double TargetFps { get; set; }
        public long StartEnergySampleMs { get; set; }
        public long EndEnergySampleMs { get; set; }
        public long UpdatedUtcTicks { get; set; }
    }

    private sealed record PersistedData(int Version, Dictionary<string, CompletionAggregate>? Completions,
        Dictionary<string, FrameEnergyAggregate>? FrameEnergy);

    public Efficiency(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        Directory.CreateDirectory(dataDirectory);
        _dataPath = Path.Combine(dataDirectory, "efficiency-v1.json");
        Load();
    }

    public void ResetFrames()
    {
        lock (_gate)
        {
            _activeFrameKey = string.Empty;
            _frames.Clear();
            _goodSamples = _badSamples = _activeFrameSamples = 0;
            _lastFrameAt = long.MinValue;
            ResetEnergyWindow();
        }
    }

    public EfficiencyResult Update(PowerSample s, LoadTier tier, double targetFps, bool learn, bool record = true, bool evaluate = true)
    {
        ArgumentNullException.ThrowIfNull(s);
        lock (_gate)
        {
            if ((int)tier < (int)LoadTier.Fixed || (int)tier > (int)LoadTier.Graphics)
                return Result(tier, "未知负载档位，保持当前档位");

            string frameKey = s.Activity is null ? string.Empty : FrameContext(s, tier, targetFps, learn, record);
            bool interrupted = _lastFrameAt != long.MinValue && s.NowMs - _lastFrameAt > 2000;
            if (interrupted || !string.Equals(_activeFrameKey, frameKey, StringComparison.Ordinal))
            {
                ResetFrames();
                _activeFrameKey = frameKey;
                _budgetMs = targetFps > 0 ? 1000.0 / targetFps : 0;
            }

            ActivitySignal? activity = s.Activity;
            bool canControl = activity is not null && s.Owned && !s.Online && s.Open &&
                !activity.BackgroundCritical && s.Battery > 20 &&
                IsInteractive(activity) && targetFps is >= 15 and <= 360;
            if (!canControl)
            {
                ResetFrames();
                return Result(tier, "控制条件未满足，保持当前档位");
            }

            if (s.FrameMs is > 0 and <= 1000 && s.NowMs > _lastFrameAt)
            {
                _lastFrameAt = s.NowMs;
                if (_frames.Count == FrameWindow) _frames.Dequeue();
                _frames.Enqueue(s.FrameMs.Value);
                if (learn) _activeFrameSamples++;
                if (learn && record && StorageAvailable) AccumulateFrameEnergy(s, tier, targetFps);

                double targetMs = 1000.0 / targetFps;
                if (s.FrameMs.Value > targetMs * 1.1)
                {
                    _badSamples++;
                    _goodSamples = 0;
                }
                else
                {
                    _goodSamples++;
                    _badSamples = 0;
                }
            }

            else if (s.FrameMs is > 1000 or <= 0)
            {
                ResetFrames();
                return Result(tier, "帧间隔不连续，等待重新采集");
            }
            if (!evaluate) return new EfficiencyResult(tier, string.Empty);
            double[] sorted = _frames.OrderBy(v => v).ToArray();
            double? p99 = P99(sorted);
            int completionSamples = CountStoredSamples(s);
            double? bestWhPerUnit = null;
            LoadTier suggested = tier;
            string reason = _frames.Count < MinimumFrameSamples
                ? "帧时间样本不足，等待稳定观测"
                : "帧时间处于目标范围，保持当前档位";

            if (_frames.Count >= MinimumFrameSamples)
            {
                double targetMs = 1000.0 / targetFps;
                if (_badSamples >= 5 || (p99 is double tail && tail > targetMs * 1.5))
                {
                    suggested = StepUp(tier);
                    reason = $"帧时间尾部 {(p99 ?? 0):F1} ms 超过目标 {targetMs:F1} ms，提升一档";
                }
                else if (learn && _goodSamples >= 30 && _activeFrameSamples >= MinimumFrameSamples &&
                    HasMeasuredLowerTier(s, tier, targetFps, out int comparedSamples,
                    out double currentWhPerUnit, out double lowerWhPerUnit))
                {
                    suggested = StepDown(tier);
                    completionSamples = comparedSamples;
                    bestWhPerUnit = lowerWhPerUnit;
                    reason = $"连续满足帧时间目标，低一档实测 {lowerWhPerUnit:F5} Wh/单位，当前档 {currentWhPerUnit:F5} Wh/单位";
                }
            }

            if (suggested > tier && (s.Battery <= 20 || !s.Owned || activity?.BackgroundCritical == true))
            {
                suggested = tier;
                reason = "安全边界阻止升档，保持当前档位";
            }

            return new EfficiencyResult(suggested, reason)
            {
                FrameP99Ms = p99,
                OnePercentLowFps = OnePercentLow(sorted),
                Stutters = sorted.Count(v => v > 1.5 * _budgetMs),
                FrameSamples = _frames.Count,
                CompletionSamples = completionSamples,
                BestMeasuredWhPerUnit = bestWhPerUnit
            };
        }
    }

    public void RecordTaskCompletion(PowerSample sample, LoadTier tier, string taskId,
        double completedUnits, double elapsedSeconds, double? energyWh, bool learn)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("任务标识不能为空", nameof(taskId));
        if ((int)tier < (int)LoadTier.Fixed || (int)tier > (int)LoadTier.Graphics)
            throw new ArgumentOutOfRangeException(nameof(tier));
        if (!learn) return;
        if (!double.IsFinite(completedUnits) || completedUnits <= 0 ||
            !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0 ||
            energyWh is not > 0 || !double.IsFinite(energyWh.Value) || energyWh > MaximumMeasuredWh ||
            energyWh.Value * 3600 / elapsedSeconds > 150 || completedUnits > MaximumMeasuredUnits ||
            elapsedSeconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(completedUnits), "完成量、耗时和实际任务能耗必须是正的有限数值");
        if (!IsEligibleTaskSample(sample) || string.IsNullOrWhiteSpace(sample.Activity.AppId))
            throw new ArgumentException("任务样本缺少本地 AppId", nameof(sample));

        string key = MakeKey(sample, tier, taskId);
        lock (_gate)
        {
            _completions.TryGetValue(key, out var aggregate);
            aggregate ??= new CompletionAggregate();
            if (aggregate.Samples >= MaximumSamplesPerEntry) throw new InvalidOperationException("样本数已达上限");
            var next = new CompletionAggregate
            {
                Samples = aggregate.Samples + 1,
                Units = aggregate.Units + completedUnits,
                WattHours = aggregate.WattHours + energyWh.Value,
                Seconds = aggregate.Seconds + elapsedSeconds,
                UpdatedUtcTicks = DateTime.UtcNow.Ticks
            };
            if (!IsValid(next.Samples, next.Units, next.WattHours, next.UpdatedUtcTicks)) throw new ArgumentOutOfRangeException(nameof(completedUnits));
            if (!Persist(() => _completions[key] = next)) throw new IOException("学习记录保存失败");
        }
    }

    public bool RecordFrameEnergyWindow(PowerSample sample, LoadTier tier, string windowId,
        int renderedFrames, double durationSeconds, double? energyWh, double targetFps, bool learn,
        long? startEnergySampleMs = null)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(windowId)) throw new ArgumentException("窗口标识不能为空", nameof(windowId));
        if (renderedFrames is < MinimumFrameSamples or > 1000000 ||
            !double.IsFinite(durationSeconds) || durationSeconds is < 1 or > 600 ||
            !double.IsFinite(targetFps) || targetFps is < 15 or > 360 ||
            energyWh is not > 0 || !double.IsFinite(energyWh.Value) || energyWh > MaximumMeasuredWh ||
            energyWh.Value * 3600 / durationSeconds > 150 ||
            (int)tier < (int)LoadTier.Fixed || (int)tier > (int)LoadTier.Graphics) return false;
        if (!learn || sample.Activity is null || string.IsNullOrWhiteSpace(sample.Activity.AppId) ||
            sample.Online || !sample.Owned || !sample.Open || sample.Battery <= 20 ||
            sample.Activity.BackgroundCritical || !IsInteractive(sample.Activity)) return false;

        long endSampleMs = sample.EnergySampleMs ?? sample.NowMs;
        long expectedDurationMs = (long)Math.Round(durationSeconds * 1000);
        long startSampleMs = startEnergySampleMs ?? endSampleMs - expectedDurationMs;
        if (startSampleMs <= 0 || endSampleMs <= startSampleMs || sample.NowMs - endSampleMs is < 0 or > 2000 ||
            Math.Abs((endSampleMs - startSampleMs) - expectedDurationMs) > 1000) return false;

        lock (_gate)
        {
            string key = MakeFrameEnergyKey(sample, tier, windowId, targetFps);
            bool overlapsPriorWindow = _frameEnergy.Any(pair =>
                pair.Value.Session == _session && pair.Value.StartEnergySampleMs > 0 && pair.Value.EndEnergySampleMs > pair.Value.StartEnergySampleMs &&
                startSampleMs < pair.Value.EndEnergySampleMs && endSampleMs > pair.Value.StartEnergySampleMs);
            if (_frameEnergy.ContainsKey(key) || overlapsPriorWindow ||
                !IsStableFrameWindow(sample, tier, targetFps, renderedFrames, durationSeconds)) return false;
            return Persist(() => _frameEnergy[key] = new FrameEnergyAggregate
            {
                Samples = 1,
                Session = _session,
                Frames = renderedFrames,
                WattHours = energyWh.Value,
                TargetFps = targetFps,
                StartEnergySampleMs = startSampleMs,
                EndEnergySampleMs = endSampleMs,
                UpdatedUtcTicks = DateTime.UtcNow.Ticks
            });
        }
    }

    private bool IsStableFrameWindow(PowerSample sample, LoadTier tier, double targetFps,
        int renderedFrames, double durationSeconds)
    {
        if (!string.Equals(_activeFrameKey, FrameContext(sample, tier, targetFps, true, true), StringComparison.Ordinal) ||
            _frames.Count < MinimumFrameSamples || _frames.Count < Math.Min(renderedFrames, FrameWindow)) return false;
        double observedFps = renderedFrames / durationSeconds;
        if (observedFps < targetFps * 0.90 || observedFps > targetFps * 1.50) return false;
        return _frames.All(frameMs => frameMs <= 1000.0 / targetFps * 1.5);
    }

    private void AccumulateFrameEnergy(PowerSample sample, LoadTier tier, double targetFps)
    {
        if (sample.Watts is not (> 0 and <= 150) || sample.EnergySampleMs is not long energyAt || energyAt <= 0 ||
            sample.NowMs - energyAt is < 0 or > 2000 || sample.FrameMs > 1500.0 / targetFps)
        {
            ResetEnergyWindow();
            return;
        }
        if (_energyLastAt > 0 && (energyAt - _energyLastAt is < 0 or > 2000)) ResetEnergyWindow();
        if (_energyLastAt > 0 && energyAt > _energyLastAt)
        {
            _energyWindowWh += (_energyLastWatts + sample.Watts.Value) * 0.5 * (energyAt - _energyLastAt) / 3600000.0;
            if (energyAt - _energyWindowStartedAt >= 20000)
            {
                string windowId = $"auto-{_session:N}-{++_energyWindowNumber}";
                RecordFrameEnergyWindow(sample, tier, windowId, _energyWindowRenderedFrames,
                    (energyAt - _energyWindowStartedAt) / 1000.0, _energyWindowWh, targetFps, true, _energyWindowStartedAt);
                ResetEnergyWindow();
            }
        }
        // Count frames in [start, end). Only a new meter timestamp advances the trapezoidal integral.
        if (_energyLastAt == 0) _energyWindowStartedAt = energyAt;
        _energyLastAt = energyAt;
        _energyLastWatts = sample.Watts.Value;
        _energyWindowRenderedFrames++;
    }

    private void ResetEnergyWindow()
    {
        _energyWindowRenderedFrames = 0;
        _energyWindowWh = 0;
        _energyWindowStartedAt = 0;
        _energyLastAt = 0;
        _energyLastWatts = 0;
    }

    private int CountStoredSamples(PowerSample sample)
    {
        string taskPrefix = MakeWorkloadPrefix(sample);
        string framePrefix = MakeFrameEnergyPrefix(sample);
        int completionCount = _completions.Where(pair => pair.Key.StartsWith(taskPrefix, StringComparison.Ordinal))
            .Sum(pair => pair.Value.Samples);
        int frameCount = _frameEnergy.Where(pair => pair.Key.StartsWith(framePrefix, StringComparison.Ordinal))
            .Sum(pair => pair.Value.Samples);
        return completionCount + frameCount;
    }

    private bool HasMeasuredLowerTier(PowerSample sample, LoadTier tier, double targetFps, out int comparedSamples,
        out double currentWhPerUnit, out double lowerWhPerUnit)
    {
        comparedSamples = 0;
        currentWhPerUnit = 0;
        lowerWhPerUnit = 0;
        if (string.IsNullOrWhiteSpace(sample.Activity.AppId) || (int)tier <= (int)LoadTier.Idle) return false;
        string framePrefix = MakeFrameEnergyPrefix(sample);
        var framesByTier = new Dictionary<LoadTier, FrameEnergyAggregate>();
        foreach (var entry in _frameEnergy)
        {
            if (!entry.Key.StartsWith(framePrefix, StringComparison.Ordinal) || !IsRecent(entry.Value.UpdatedUtcTicks) || entry.Value.TargetFps <= 0 ||
                Math.Abs(entry.Value.TargetFps - targetFps) >= 0.01 || entry.Value.StartEnergySampleMs <= 0 ||
                entry.Value.EndEnergySampleMs <= entry.Value.StartEnergySampleMs) continue;
            int tierSeparator = entry.Key.LastIndexOf('|');
            if (tierSeparator <= framePrefix.Length ||
                !int.TryParse(entry.Key.AsSpan(tierSeparator + 1), out int frameTier) ||
                frameTier < (int)LoadTier.Fixed || frameTier > (int)LoadTier.Graphics) continue;
            var measuredTier = (LoadTier)frameTier;
            if (!framesByTier.TryGetValue(measuredTier, out var total))
                framesByTier[measuredTier] = total = new FrameEnergyAggregate();
            total.Samples += entry.Value.Samples;
            total.Frames += entry.Value.Frames;
            total.WattHours += entry.Value.WattHours;
        }

        LoadTier lowerTier = StepDown(tier);
        var current = new CompletionAggregate();
        var lower = new CompletionAggregate();
        if (framesByTier.TryGetValue(tier, out var currentFrames))
        {
            current.Samples = currentFrames.Samples;
            current.Units = currentFrames.Frames;
            current.WattHours = currentFrames.WattHours;
        }
        if (framesByTier.TryGetValue(lowerTier, out var lowerFrames))
        {
            lower.Samples = lowerFrames.Samples;
            lower.Units = lowerFrames.Frames;
            lower.WattHours = lowerFrames.WattHours;
        }
        if (current.Samples < MinimumCompletionSamples || lower.Samples < MinimumCompletionSamples ||
            current.Units <= 0 || lower.Units <= 0) return false;
        currentWhPerUnit = current.WattHours / current.Units;
        lowerWhPerUnit = lower.WattHours / lower.Units;
        if (!double.IsFinite(currentWhPerUnit) || !double.IsFinite(lowerWhPerUnit) ||
            currentWhPerUnit <= 0 || lowerWhPerUnit >= currentWhPerUnit * 0.92)
            return false;
        comparedSamples = Math.Min(current.Samples, lower.Samples);
        return true;
    }

    private static long EnergyTimestamp(PowerSample sample) => sample.EnergySampleMs ?? sample.NowMs;

    private static bool IsEligibleTaskSample(PowerSample sample) =>
        sample.NowMs > 0 && !sample.Online && sample.Owned && sample.Open && sample.Battery > 20 &&
        sample.Activity is { BackgroundCritical: false } activity && IsInteractive(activity) &&
        !string.IsNullOrWhiteSpace(activity.AppId) && sample.RemainingWh is > 0 && double.IsFinite(sample.RemainingWh.Value);

    private static bool IsInteractive(ActivitySignal activity) =>
        activity.Category is "game" or "video" or "browser" or "development" or "office" or "other";

    private static LoadTier StepUp(LoadTier tier) => (int)tier < (int)LoadTier.Graphics ? (LoadTier)((int)tier + 1) : tier;
    private static LoadTier StepDown(LoadTier tier) => (int)tier > (int)LoadTier.Idle ? (LoadTier)((int)tier - 1) : tier;

    private EfficiencyResult Result(LoadTier tier, string reason) => new(tier, reason);

    private static double? P99(double[] sorted) => sorted.Length == 0 ? null :
        sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1];

    private static double? OnePercentLow(double[] sorted) => sorted.Length < 100 ? null :
        1000.0 / sorted.TakeLast((int)Math.Ceiling(sorted.Length * .01)).Average();

    private static string FrameContext(PowerSample sample, LoadTier tier, double targetFps, bool learn, bool record) =>
        MakeWorkloadPrefix(sample) + (int)tier + "|" + targetFps.ToString("R", CultureInfo.InvariantCulture) + "|" + learn + "|" + record;

    private static string MakeWorkloadPrefix(PowerSample sample) =>
        $"{sample.Activity.AppId}|{sample.Online}|{sample.Pd}|{sample.Activity.Category}|{sample.Activity.Kind}|";

    private static string MakeKey(PowerSample sample, LoadTier tier, string taskId) =>
        $"{MakeWorkloadPrefix(sample)}{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(taskId))}|{(int)tier}";

    private static string MakeFrameEnergyPrefix(PowerSample sample) => MakeWorkloadPrefix(sample) + "frame|";

    private static string MakeFrameEnergyKey(PowerSample sample, LoadTier tier, string windowId, double targetFps) =>
        $"{MakeFrameEnergyPrefix(sample)}{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(windowId))}|" +
        targetFps.ToString("R", CultureInfo.InvariantCulture) + "|" + (int)tier;

    private const string UserTask = "marked-task-v1";
    private (PowerSample Sample, LoadTier Tier)? _task;
    public string TaskStatus { get; private set; } = "未标记任务";
    public bool Measuring => _task.HasValue;
    public bool StorageAvailable { get; private set; } = true;
    public string? StorageError { get; private set; }

    private static bool SameTarget(PowerSample first, PowerSample next) =>
        first.Activity.ProcessId == next.Activity.ProcessId && first.Activity.TaskProcessStartedUtc == next.Activity.TaskProcessStartedUtc &&
        first.Activity.AppBuild == next.Activity.AppBuild && MakeWorkloadPrefix(first) == MakeWorkloadPrefix(next);

    public sealed record Evidence(int Completions, int Windows, int CurrentSamples, int LowerSamples,
        bool Measuring, bool StorageAvailable, string? StorageError, bool Eligible);

    public Evidence Describe(PowerSample sample, LoadTier tier, bool eligible)
    {
        lock (_gate)
        {
            TrimEvidence();
            string prefix = sample.Activity.AppId + "|";
            int completions = _completions.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(entry => entry.Value.Samples);
            int windows = _frameEnergy.Count(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal));
            int Samples(LoadTier t) => _completions.GetValueOrDefault(MakeKey(sample, t, UserTask))?.Samples ?? 0;
            return new Evidence(completions, windows, Samples(tier), tier > LoadTier.Idle ? Samples(StepDown(tier)) : 0,
                Measuring, StorageAvailable, StorageError, eligible && IsEligibleTaskSample(sample));
        }
    }

    public void Forget(string appId)
    {
        if (appId.Length != 32 || appId.Any(c => !char.IsAsciiHexDigit(c))) throw new ArgumentException(nameof(appId));
        lock (_gate)
        {
            string prefix = appId + "|";
            if (!Persist(() =>
            {
                foreach (string key in _completions.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    _completions.Remove(key);
                foreach (string key in _frameEnergy.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                    _frameEnergy.Remove(key);
            })) throw new IOException("学习记录未能删除");
            if (_task?.Sample.Activity.AppId == appId) _task = null;
            if (_activeFrameKey.StartsWith(prefix, StringComparison.Ordinal)) ResetFrames();
            if (!Measuring) TaskStatus = "学习记录已清除";
        }
    }

    public void Mark(string command, PowerSample sample, LoadTier tier, bool learn)
    {
        if (command == "cancel")
        {
            _task = null;
            TaskStatus = "已取消";
            return;
        }
        if (!learn || !StorageAvailable || sample is null || !IsEligibleTaskSample(sample) || sample.Activity!.AppId.Length != 32 ||
            sample.Activity.ProcessId <= 0 || tier == LoadTier.Fixed || sample.NowMs - EnergyTimestamp(sample) is < 0 or > 2000)
            throw new InvalidOperationException();
        if (command == "start" && _task == null)
        {
            _task = (sample, tier);
            TaskStatus = "计量中 · " + tier;
            return;
        }
        if (command != "complete" || _task is not { } start || start.Tier != tier ||
            !SameTarget(start.Sample, sample) ||
            sample.NowMs <= start.Sample.NowMs || EnergyTimestamp(sample) <= EnergyTimestamp(start.Sample))
            throw new InvalidOperationException();
        double seconds = (EnergyTimestamp(sample) - EnergyTimestamp(start.Sample)) / 1000.0;
        if (start.Sample.RemainingWh is not double initialWh) throw new InvalidOperationException();
        double wh = initialWh - sample.RemainingWh.GetValueOrDefault();
        if (seconds is < 30 or > 3600 || wh <= 0 || wh * 3600 / seconds > 150) throw new InvalidOperationException();
        RecordTaskCompletion(start.Sample, tier, UserTask, 1, seconds, wh, true);
        _task = null;
        TaskStatus = $"上次任务 {tier} · {wh:F3} Wh · {seconds:F1} 秒";
    }

    public void CheckTask(PowerSample sample, LoadTier tier, bool learn)
    {
        if (_task is not { } start) return;
        if (!learn || !IsEligibleTaskSample(sample) || tier != start.Tier ||
            !SameTarget(start.Sample, sample) || sample.NowMs < start.Sample.NowMs ||
            sample.NowMs - EnergyTimestamp(sample) is < 0 or > 18000 ||
            sample.NowMs - start.Sample.NowMs > 3600000)
        {
            _task = null;
            TaskStatus = "条件已改变，样本作废";
        }
    }

    public bool PreferLower(PowerSample s, LoadTier tier)
    {
        var lower = StepDown(tier);
        if (!StorageAvailable || !IsEligibleTaskSample(s) || tier == lower || !_completions.TryGetValue(MakeKey(s, tier, UserTask), out var a) ||
            !_completions.TryGetValue(MakeKey(s, lower, UserTask), out var b)) return false;
        return IsRecent(a.UpdatedUtcTicks) && IsRecent(b.UpdatedUtcTicks) && a.Samples >= MinimumCompletionSamples &&
            b.Samples >= MinimumCompletionSamples && a.Seconds > 0 && b.Seconds > 0 &&
            b.Seconds / b.Units <= a.Seconds / a.Units * 1.05 && b.WattHours / b.Units < a.WattHours / a.Units * 0.92;
    }

    private void Load()
    {
        if (!File.Exists(_dataPath)) return;
        try
        {
            if (new FileInfo(_dataPath).Length > 4 * 1024 * 1024) throw new InvalidDataException();
            var data = JsonSerializer.Deserialize<PersistedData>(File.ReadAllText(_dataPath));
            if (data?.Version is not (1 or 2) || data.Completions is null || (data.Version == 2 && data.FrameEnergy is null))
                throw new InvalidDataException();
            foreach (var (key, item) in data.Completions)
                if (item is not null && double.IsFinite(item.Seconds) && item.Seconds > 0 &&
                    IsValid(item.Samples, item.Units, item.WattHours, item.UpdatedUtcTicks) && item.WattHours * 3600 / item.Seconds <= 150)
                    _completions[key] = item;
            if (data.Version == 2 && data.FrameEnergy is not null)
                foreach (var (key, item) in data.FrameEnergy)
                    if (item is not null && item.TargetFps is >= 15 and <= 360 && item.StartEnergySampleMs > 0 &&
                        item.EndEnergySampleMs > item.StartEnergySampleMs && item.WattHours * 3600000 / (item.EndEnergySampleMs - item.StartEnergySampleMs) <= 150 &&
                        IsValid(item.Samples, item.Frames, item.WattHours, item.UpdatedUtcTicks)) _frameEnergy[key] = item;
            TrimEvidence();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            StorageAvailable = false;
            StorageError = "学习文件无法读取，已暂停写入";
        }
    }

    private bool Persist(Action change)
    {
        if (!StorageAvailable) return false;
        var oldTasks = _completions;
        var oldFrames = _frameEnergy;
        _completions = new(oldTasks, StringComparer.Ordinal);
        _frameEnergy = new(oldFrames, StringComparer.Ordinal);
        try
        {
            change();
            TrimEvidence();
            Save();
            StorageError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _completions = oldTasks;
            _frameEnergy = oldFrames;
            StorageError = "学习记录保存失败，已恢复上次数据";
            return false;
        }
    }
    private void Save()
    {
        string temporaryPath = _dataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var data = new PersistedData(2, _completions, _frameEnergy);
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(data));
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temporaryPath, _dataPath, true); break; }
                catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(15 << attempt);
                }
            }
        }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }

    private static bool IsValid(int samples, double units, double wattHours, long updatedUtcTicks) =>
        samples is > 0 and <= MaximumSamplesPerEntry && double.IsFinite(units) && units is > 0 and <= MaximumMeasuredUnits &&
        double.IsFinite(wattHours) && wattHours is > 0 and <= MaximumMeasuredWh && IsRecent(updatedUtcTicks);

    private static bool IsRecent(long ticks) => ticks > 0 && DateTime.UtcNow.Ticks - ticks is >= 0 and <= EvidenceLifetimeMs * TimeSpan.TicksPerMillisecond;

    private void TrimEvidence()
    {
        long now = DateTime.UtcNow.Ticks;
        long cutoff = now - TimeSpan.FromMilliseconds(EvidenceLifetimeMs).Ticks;
        if (_completions.Count == 0 && _frameEnergy.Count == 0) return;
        foreach (string key in _completions.Where(pair => pair.Value.UpdatedUtcTicks < cutoff || pair.Value.UpdatedUtcTicks > now)
            .Select(pair => pair.Key).ToArray()) _completions.Remove(key);
        foreach (string key in _frameEnergy.Where(pair => pair.Value.UpdatedUtcTicks < cutoff || pair.Value.UpdatedUtcTicks > now)
            .Select(pair => pair.Key).ToArray()) _frameEnergy.Remove(key);
        while (_completions.Count + _frameEnergy.Count > MaximumPersistedEntries)
        {
            long oldestCompletion = _completions.Count == 0 ? long.MaxValue : _completions.Min(pair => pair.Value.UpdatedUtcTicks);
            long oldestFrame = _frameEnergy.Count == 0 ? long.MaxValue : _frameEnergy.Min(pair => pair.Value.UpdatedUtcTicks);
            if (oldestCompletion <= oldestFrame)
                _completions.Remove(_completions.MinBy(pair => pair.Value.UpdatedUtcTicks).Key);
            else
                _frameEnergy.Remove(_frameEnergy.MinBy(pair => pair.Value.UpdatedUtcTicks).Key);
        }
    }
}
