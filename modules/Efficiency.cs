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
    private readonly Dictionary<string, CompletionAggregate> _completions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameEnergyAggregate> _frameEnergy = new(StringComparer.Ordinal);
    private string _activeFrameKey = string.Empty;
    private long _lastFrameAt = long.MinValue;
    private LoadTier _lastTier = LoadTier.Fixed;
    private int _goodSamples;
    private int _badSamples;
    private int _stutters;
    private int _activeFrameSamples;
    private int _energyWindowFrames;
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
        public int Samples { get; set; }
        public double Frames { get; set; }
        public double WattHours { get; set; }
        public long UpdatedUtcTicks { get; set; }
    }

    private sealed record PersistedData(int Version, Dictionary<string, CompletionAggregate> Completions,
        Dictionary<string, FrameEnergyAggregate> FrameEnergy);

    public Efficiency(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        Directory.CreateDirectory(dataDirectory);
        _dataPath = Path.Combine(dataDirectory, "efficiency-v1.json");
        Load();
    }

    public EfficiencyResult Update(PowerSample s, LoadTier tier, double targetFps, bool learn)
    {
        ArgumentNullException.ThrowIfNull(s);
        lock (_gate)
        {
            if ((int)tier < (int)LoadTier.Fixed || (int)tier > (int)LoadTier.Graphics)
                return Result(tier, "未知负载档位，保持当前档位");

            string frameKey = s.Activity is null ? string.Empty : MakeWorkloadPrefix(s) + (int)tier + "|" + targetFps + "|" + learn;
            bool interrupted = _lastFrameAt != long.MinValue && s.NowMs - _lastFrameAt > 2000;
            if (interrupted || !string.Equals(_activeFrameKey, frameKey, StringComparison.Ordinal))
            {
                _frames.Clear();
                _goodSamples = 0;
                _badSamples = 0;
                _stutters = 0;
                _activeFrameSamples = 0;
                _lastFrameAt = long.MinValue;
                ResetEnergyWindow();
                _activeFrameKey = frameKey;
                _lastTier = tier;
            }

            ActivitySignal? activity = s.Activity;
            bool canControl = activity is not null && s.Owned && !s.Online && s.Open &&
                !activity.BackgroundCritical && s.Battery > 20 &&
                IsInteractive(activity) && targetFps is >= 15 and <= 360;
            if (!canControl)
            {
                _activeFrameKey = string.Empty;
                ResetEnergyWindow();
                return Result(tier, "控制条件未满足，保持当前档位");
            }

            if (s.FrameMs is > 0 and <= 1000 && s.NowMs > _lastFrameAt)
            {
                _lastFrameAt = s.NowMs;
                if (_frames.Count == FrameWindow) _frames.Dequeue();
                _frames.Enqueue(s.FrameMs.Value);
                if (learn) _activeFrameSamples++;
                if (learn) AccumulateFrameEnergy(s, tier, targetFps);

                double targetMs = 1000.0 / targetFps;
                if (s.FrameMs.Value > targetMs * 1.5)
                {
                    _stutters++;
                    _badSamples++;
                    _goodSamples = 0;
                }
                else if (s.FrameMs.Value > targetMs * 1.1)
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

            double? p99 = Percentile(_frames, 0.99);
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
                    HasMeasuredLowerTier(s, tier, out int comparedSamples,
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
                OnePercentLowFps = p99 is > 0 ? 1000.0 / p99.Value : null,
                Stutters = _stutters,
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
        if (!double.IsFinite(completedUnits) || completedUnits <= 0 ||
            !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0 ||
            energyWh is not > 0 || !double.IsFinite(energyWh.Value) || energyWh > MaximumMeasuredWh ||
            completedUnits > MaximumMeasuredUnits || elapsedSeconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(completedUnits), "完成量、耗时和实际任务能耗必须是正的有限数值");
        if (string.IsNullOrWhiteSpace(sample.Activity.AppId))
            throw new ArgumentException("任务样本缺少本地 AppId", nameof(sample));
        if (!learn) return;

        string key = MakeKey(sample, tier, taskId);
        lock (_gate)
        {
            if (!_completions.TryGetValue(key, out CompletionAggregate? aggregate))
                _completions[key] = aggregate = new CompletionAggregate();
            if (aggregate.Samples >= MaximumSamplesPerEntry) return;
            aggregate.Samples++;
            aggregate.Units += completedUnits;
            aggregate.WattHours += energyWh.Value;
            aggregate.Seconds += elapsedSeconds;
            aggregate.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
            TrimEvidence();
            Save();
        }
    }

    public bool RecordFrameEnergyWindow(PowerSample sample, LoadTier tier, string windowId,
        int renderedFrames, double durationSeconds, double? energyWh, double targetFps, bool learn)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(windowId)) throw new ArgumentException("窗口标识不能为空", nameof(windowId));
        if (renderedFrames is < MinimumFrameSamples or > 1000000 ||
            !double.IsFinite(durationSeconds) || durationSeconds is < 1 or > 600 ||
            !double.IsFinite(targetFps) || targetFps is < 15 or > 360 ||
            energyWh is not > 0 || !double.IsFinite(energyWh.Value) || energyWh > MaximumMeasuredWh ||
            (int)tier < (int)LoadTier.Fixed || (int)tier > (int)LoadTier.Graphics) return false;
        if (!learn || sample.Activity is null || string.IsNullOrWhiteSpace(sample.Activity.AppId) ||
            sample.Online || !sample.Owned || !sample.Open || sample.Battery <= 20 ||
            sample.Activity.BackgroundCritical || !IsInteractive(sample.Activity)) return false;

        lock (_gate)
        {
            string key = MakeFrameEnergyKey(sample, tier, windowId);
            if (_frameEnergy.ContainsKey(key) || !IsStableFrameWindow(sample, tier, targetFps, renderedFrames, durationSeconds)) return false;
            TrimEvidence();
            if (_frameEnergy.Count >= MaximumPersistedEntries) return false;
            _frameEnergy[key] = new FrameEnergyAggregate
            {
                Samples = 1,
                Frames = renderedFrames,
                WattHours = energyWh.Value,
                UpdatedUtcTicks = DateTime.UtcNow.Ticks
            };
            TrimEvidence();
            Save();
            return true;
        }
    }

    private bool IsStableFrameWindow(PowerSample sample, LoadTier tier, double targetFps,
        int renderedFrames, double durationSeconds)
    {
        if (!string.Equals(_activeFrameKey, MakeWorkloadPrefix(sample) + (int)tier + "|" + targetFps + "|True", StringComparison.Ordinal) ||
            _frames.Count < MinimumFrameSamples || _frames.Count < Math.Min(renderedFrames, FrameWindow) ||
            renderedFrames / durationSeconds < targetFps * 0.90) return false;
        return _frames.All(frameMs => frameMs <= 1000.0 / targetFps * 1.5);
    }

    private void AccumulateFrameEnergy(PowerSample sample, LoadTier tier, double targetFps)
    {
        if (sample.Watts is not > 0 || !double.IsFinite(sample.Watts.Value) || sample.Watts > 1000)
        {
            ResetEnergyWindow();
            return;
        }
        if (_energyLastAt > 0)
        {
            long elapsedMs = sample.NowMs - _energyLastAt;
            if (elapsedMs is <= 0 or > 2000)
            {
                ResetEnergyWindow();
            }
            else
            {
                _energyWindowWh += (_energyLastWatts + sample.Watts.Value) * 0.5 * elapsedMs / 3600000.0;
                _energyWindowFrames++;
            }
        }
        if (_energyLastAt == 0) _energyWindowStartedAt = sample.NowMs;
        _energyLastAt = sample.NowMs;
        _energyLastWatts = sample.Watts.Value;

        if (_energyWindowFrames < MinimumFrameSamples || sample.NowMs - _energyWindowStartedAt < 20000) return;
        string windowId = $"auto-{_energyWindowStartedAt}-{++_energyWindowNumber}";
        RecordFrameEnergyWindow(sample, tier, windowId, _energyWindowFrames,
            (sample.NowMs - _energyWindowStartedAt) / 1000.0, _energyWindowWh, targetFps, true);
        ResetEnergyWindow();
    }

    private void ResetEnergyWindow()
    {
        _energyWindowFrames = 0;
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

    private bool HasMeasuredLowerTier(PowerSample sample, LoadTier tier, out int comparedSamples,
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
            if (!entry.Key.StartsWith(framePrefix, StringComparison.Ordinal)) continue;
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

    private static bool IsInteractive(ActivitySignal activity) =>
        activity.Category is "game" or "video" or "browser" or "development" or "office" or "other";

    private static LoadTier StepUp(LoadTier tier) => (int)tier < (int)LoadTier.Graphics ? (LoadTier)((int)tier + 1) : tier;
    private static LoadTier StepDown(LoadTier tier) => (int)tier > (int)LoadTier.Idle ? (LoadTier)((int)tier - 1) : tier;

    private EfficiencyResult Result(LoadTier tier, string reason) => new(tier, reason)
    {
        FrameP99Ms = Percentile(_frames, 0.99),
        OnePercentLowFps = Percentile(_frames, 0.99) is double p99 && p99 > 0 ? 1000.0 / p99 : null,
        Stutters = _stutters,
        FrameSamples = _frames.Count
    };

    private static double? Percentile(IEnumerable<double> values, double percentile)
    {
        double[] sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return null;
        int index = Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static string MakeWorkloadPrefix(PowerSample sample) =>
        $"{sample.Activity.AppId}|{sample.Online}|{sample.Pd}|{sample.Activity.Category}|{sample.Activity.Kind}|";

    private static string MakeKey(PowerSample sample, LoadTier tier, string taskId) =>
        $"{MakeWorkloadPrefix(sample)}{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(taskId))}|{(int)tier}";

    private static string MakeFrameEnergyPrefix(PowerSample sample) => MakeWorkloadPrefix(sample) + "frame|";

    private static string MakeFrameEnergyKey(PowerSample sample, LoadTier tier, string windowId) =>
        $"{MakeFrameEnergyPrefix(sample)}{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(windowId))}|{(int)tier}";

    private const string UserTask = "marked-task-v1";
    private (PowerSample Sample, LoadTier Tier)? _task;
    public string TaskStatus { get; private set; } = "未标记任务";

    public void Mark(string command, PowerSample sample, LoadTier tier, bool learn)
    {
        if (command == "cancel")
        {
            _task = null;
            TaskStatus = "已取消";
            return;
        }
        if (!learn || sample == null || sample.Online || !sample.Open || !sample.Owned || sample.Battery <= 20 ||
            sample.Activity.AppId.Length != 32 || sample.Activity.BackgroundCritical || sample.RemainingWh is not > 0 || tier == LoadTier.Fixed)
            throw new InvalidOperationException();
        if (command == "start" && _task == null)
        {
            _task = (sample, tier);
            TaskStatus = "计量中 · " + tier;
            return;
        }
        if (command != "complete" || _task is not { } start || start.Tier != tier || start.Sample.Activity.AppId != sample.Activity.AppId)
            throw new InvalidOperationException();
        double seconds = (sample.NowMs - start.Sample.NowMs) / 1000.0;
        if (start.Sample.RemainingWh is not double initialWh) throw new InvalidOperationException();
        double wh = initialWh - sample.RemainingWh.Value;
        if (seconds < 30 || wh <= 0 || wh * 3600 / seconds > 150) throw new InvalidOperationException();
        _task = null;
        RecordTaskCompletion(start.Sample, tier, UserTask, 1, seconds, wh, true);
        TaskStatus = $"上次任务 {tier} · {wh:F3} Wh · {seconds:F1} 秒";
    }

    public void CheckTask(PowerSample sample, LoadTier tier, bool learn)
    {
        if (_task is not { } start) return;
        if (!learn || !sample.Owned || sample.Online || !sample.Open || sample.Battery <= 20 || sample.Activity.BackgroundCritical ||
            tier != start.Tier || sample.Activity.AppId != start.Sample.Activity.AppId || sample.NowMs - start.Sample.NowMs > 3600000)
        {
            _task = null;
            TaskStatus = "条件已改变，样本作废";
        }
    }

    public bool PreferLower(PowerSample s, LoadTier tier)
    {
        var lower = StepDown(tier);
        if (tier == lower || !_completions.TryGetValue(MakeKey(s, tier, UserTask), out var a) ||
            !_completions.TryGetValue(MakeKey(s, lower, UserTask), out var b)) return false;
        return a.Samples >= 3 && b.Samples >= 3 && a.Seconds > 0 && b.Seconds > 0 &&
            b.Seconds / b.Units <= a.Seconds / a.Units * 1.05 && b.WattHours / b.Units < a.WattHours / a.Units * 0.92;
    }

    private void Load()
    {
        if (!File.Exists(_dataPath)) return;
        try
        {
            PersistedData? data = JsonSerializer.Deserialize<PersistedData>(File.ReadAllText(_dataPath));
            if (data?.Version == 2 && data.Completions is not null && data.FrameEnergy is not null)
            {
                foreach (var item in data.Completions)
                    if (IsValid(item.Value.Samples, item.Value.Units, item.Value.WattHours, item.Value.UpdatedUtcTicks))
                        _completions[item.Key] = item.Value;
                foreach (var item in data.FrameEnergy)
                    if (IsValid(item.Value.Samples, item.Value.Frames, item.Value.WattHours, item.Value.UpdatedUtcTicks))
                        _frameEnergy[item.Key] = item.Value;
                TrimEvidence();
            }
        }
        catch (IOException) { }
        catch (JsonException) { }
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
        finally { File.Delete(temporaryPath); }
    }

    private static bool IsValid(int samples, double units, double wattHours, long updatedUtcTicks) =>
        samples is > 0 and <= MaximumSamplesPerEntry && double.IsFinite(units) && units is > 0 and <= MaximumMeasuredUnits &&
        double.IsFinite(wattHours) && wattHours is > 0 and <= MaximumMeasuredWh && updatedUtcTicks > 0 &&
        DateTime.UtcNow.Ticks - updatedUtcTicks <= TimeSpan.FromMilliseconds(EvidenceLifetimeMs).Ticks;

    private void TrimEvidence()
    {
        long cutoff = DateTime.UtcNow.Ticks - TimeSpan.FromMilliseconds(EvidenceLifetimeMs).Ticks;
        foreach (string key in _completions.Where(pair => pair.Value.UpdatedUtcTicks < cutoff)
            .Select(pair => pair.Key).ToArray()) _completions.Remove(key);
        foreach (string key in _frameEnergy.Where(pair => pair.Value.UpdatedUtcTicks < cutoff)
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
