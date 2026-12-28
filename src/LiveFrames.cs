using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace RogxPowerDaemon;

internal sealed class LiveFrames : IDisposable
{
    private const string Hash = "809C339627136CB618B1C702A330045614D90BED42A9A4C74F0D817D8142845A";
    private const int MaximumQueuedRows = 1200;
    private const int MaximumSwapChains = 16;
    private const int MaximumWindowRows = 600;
    private const long WindowDurationMs = 10_000;
    private const long FreshnessMs = 2000;
    private readonly string _exe;
    private readonly object _gate = new();
    private readonly Queue<(long At, DisplayFrameRow Row)> _waiting = new();
    private readonly Dictionary<string, ChainWindow> _chains = new(StringComparer.Ordinal);
    private readonly Action? _wake;
    private long _nextWake;
    private long _lastTransportDelay;
    private long _maxTransportDelay;
    private long _unmappedRows;
    private long _lateRows;
    private long _outOfOrder;
    private long _previousCaptureEnd;
    private long _dropCheckpoint;
    private bool _fresh;
    private readonly string _session = $"RogxPilot{Environment.ProcessId}";
    private Process? _child;
    private DisplayFrameCsvSession? _csv;
    private int _targetPid;
    private long _targetStartTimeUtcTicks;
    private long _retry;
    private long _lastDisplayAt;
    private long _lastRestartGapMs;
    private long _maximumRestartGapMs;
    private long _restartGapCount;
    private long _queueOverflowRows;
    private long _ignoredSwapChainRows;
    private long _frameSequence;
    private int _captureGeneration;
    private int _captureRestarts;
    private int _swapChainChanges;
    private bool _restartGapPending;
    private string _selectedSwapChain = string.Empty;
    private string _message = "On-demand frame capture is disabled.";

    public readonly record struct DisplayedSample(long AtMs, double DurationMs);
    public List<DisplayedSample> NewSamples { get; } = new();
    public bool CanControl { get; private set; }
    public long Continuity { get; private set; }
    public object Status { get; private set; } = new { Available = false, Reason = "On-demand frame capture is disabled." };
    public int TargetFps { get; set; }

    public LiveFrames(string directory, Action? wake = null)
    {
        _exe = ImagePath(directory);
        _wake = wake;
    }

    private static string ImagePath(string directory) => Path.Combine(directory, "PilotApps", "Frames", "PresentMon-2.6.1-x64.exe");

    internal static bool Installed(string directory)
    {
        string path = ImagePath(directory);
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == Hash;
    }

    private ProcessStartInfo Command(string arguments) => new(_exe, arguments)
    {
        CreateNoWindow = true,
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(_exe),
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private void Start(int pid, long processStartTimeUtcTicks)
    {
        using var file = File.OpenRead(_exe);
        if (Convert.ToHexString(SHA256.HashData(file)) != Hash) throw new InvalidDataException("Invalid PresentMon image");
        string arguments = $"--process_id {pid} --output_stdout --session_name {_session} --timed 120 " +
                           "--terminate_after_timed --terminate_on_proc_exit --no_console_stats --v1_metrics --qpc_time --no_track_input --no_track_gpu";
        var child = new Process { StartInfo = Command(arguments) };
        var csv = new DisplayFrameCsvSession(pid, processStartTimeUtcTicks);
        var clock = new DisplayClock(Stopwatch.GetTimestamp(), Environment.TickCount64, Stopwatch.Frequency);
        child.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            lock (_gate)
            {
                if (_child != child || _csv != csv || !csv.TryRead(e.Data, out DisplayFrameRow? row) || row is null) return;
                long received = Environment.TickCount64;
                long? displayedAt = clock.At(row);
                if (row.Disposition == DisplayFrameDisposition.Displayed && displayedAt is null)
                {
                    _unmappedRows++;
                    return;
                }
                if (row.Disposition == DisplayFrameDisposition.Displayed && displayedAt.HasValue)
                {
                    _lastTransportDelay = received - displayedAt.Value;
                    _maxTransportDelay = Math.Max(_maxTransportDelay, _lastTransportDelay);
                }
                if (_waiting.Count == MaximumQueuedRows)
                {
                    _waiting.Dequeue();
                    _queueOverflowRows++;
                }
                _waiting.Enqueue((displayedAt ?? received, row));
                // ETW delivers frames in bursts. Signal once while this batch is still recent.
                if (_wake is not null && received >= _nextWake && row.Disposition == DisplayFrameDisposition.Displayed &&
                    _lastTransportDelay is >= 0 and <= 1400)
                {
                    _nextWake = received + 750;
                    _wake();
                }
            }
        };
        child.Start();
        try
        {
            if (GetProcessStartTimeUtcTicks(pid) != processStartTimeUtcTicks)
                throw new InvalidOperationException("Target PID was reused while frame capture was starting.");
            lock (_gate)
            {
                _child = child;
                _csv = csv;
            }
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            _targetPid = pid;
            _targetStartTimeUtcTicks = processStartTimeUtcTicks;
            _captureGeneration++;
            Continuity++;
            _message = "Waiting for displayed frames from the target process.";
        }
        catch
        {
            try
            {
                if (!child.HasExited) child.Kill();
            }
            catch (InvalidOperationException) { }
            lock (_gate)
            {
                _child = null;
                _csv = null;
            }
            child.Dispose();
            throw;
        }
    }

    public void Read(int pid, bool enabled) => Read(pid, enabled, TargetFps);

    public void Read(int pid, bool enabled, int targetFps)
    {
        NewSamples.Clear();
        CanControl = false;
        TargetFps = Math.Max(0, targetFps);
        long now = Environment.TickCount64;
        if (!enabled || pid <= 0)
        {
            Stop(resetTarget: true);
            _message = "On-demand frame capture is disabled.";
            Status = new { Available = false, Reason = _message };
            return;
        }

        try
        {
            long processStartTimeUtcTicks = GetProcessStartTimeUtcTicks(pid);
            if (_targetPid != 0 && (_targetPid != pid || _targetStartTimeUtcTicks != processStartTimeUtcTicks))
                Stop(resetTarget: true);
            if (_targetPid == 0)
            {
                _targetPid = pid;
                _targetStartTimeUtcTicks = processStartTimeUtcTicks;
            }

            if (_child is not null && _child.HasExited)
            {
                if (_lastDisplayAt > 0) _previousCaptureEnd = _lastDisplayAt;
                Stop(resetTarget: false);
                _captureRestarts++;
                _restartGapPending = _previousCaptureEnd > 0;
            }
            if (_child is null && now >= _retry)
            {
                _retry = now + 15000;
                Start(pid, processStartTimeUtcTicks);
            }

            now = Environment.TickCount64;
            var newlyReceived = DrainWaiting(now);
            PruneWindows(now);
            List<(long At, DisplayFrameRow Row)> candidateRows = _chains.Values
                .SelectMany(chain => chain.Rows)
                .ToList();
            string? primary = DisplayFrameAnalysis.SelectPrimarySwapChain(candidateRows.Select(item => item.Row));
            if (!string.Equals(primary ?? string.Empty, _selectedSwapChain, StringComparison.Ordinal))
            {
                if (_selectedSwapChain.Length > 0 || primary is not null) _swapChainChanges++;
                _selectedSwapChain = primary ?? string.Empty;
                _lastDisplayAt = 0;
                Continuity++;
            }

            Queue<(long At, DisplayFrameRow Row)> selectedRows = _selectedSwapChain.Length > 0 && _chains.TryGetValue(_selectedSwapChain, out ChainWindow? selected)
                ? selected.Rows
                : new Queue<(long At, DisplayFrameRow Row)>();
            foreach ((long at, DisplayFrameRow row) in newlyReceived)
            {
                if (row.SwapChain != _selectedSwapChain || row.Disposition != DisplayFrameDisposition.Displayed || !row.DisplayIntervalMs.HasValue)
                    continue;
                if (at <= _lastDisplayAt)
                {
                    _outOfOrder++;
                    continue;
                }
                if (_lastDisplayAt > 0 && at - _lastDisplayAt > FreshnessMs) Continuity++;
                if (_restartGapPending)
                {
                    long gap = Math.Max(0, at - _previousCaptureEnd);
                    _lastRestartGapMs = gap;
                    _maximumRestartGapMs = Math.Max(_maximumRestartGapMs, gap);
                    _restartGapCount++;
                    _restartGapPending = false;
                }
                _lastDisplayAt = at;
                _frameSequence++;
                NewSamples.Add(new DisplayedSample(at, row.DisplayIntervalMs.Value));
            }

            DisplayFrameRow[] rows = selectedRows.Select(item => item.Row).ToArray();
            DisplayFrameStatistics statistics = DisplayFrameAnalysis.Calculate(
                rows,
                _csv?.HasDroppedColumn == true && _csv.InvalidDropFlags == 0,
                TargetFps,
                _queueOverflowRows,
                _ignoredSwapChainRows + (_csv?.MissingSwapChainRows ?? 0));
            bool available = statistics.Samples > 0 && _lastDisplayAt > 0 && now - _lastDisplayAt is >= 0 and <= FreshnessMs;
            long dropped = _queueOverflowRows + _unmappedRows + _lateRows + _outOfOrder;
            bool broken = dropped != _dropCheckpoint || statistics.LongFramesOverOneSecond > 0 || statistics.DataQualityDegraded;
            if (_fresh && (!available || broken)) Continuity++;
            _dropCheckpoint = dropped;
            _fresh = available && !broken;
            CanControl = _fresh;
            if (!available) NewSamples.Clear();
            _message = available
                ? "Live displayed-frame samples are available."
                : _csv?.Error ?? "No displayed frame arrived within the 2000 ms freshness window.";
            Status = new
            {
                Available = available,
                CanControl,
                Continuity,
                Clock = "QPCTime+msUntilDisplayed",
                LastTransportDelayMs = _lastTransportDelay,
                MaxTransportDelayMs = _maxTransportDelay,
                UnmappedRows = _unmappedRows,
                LateRows = _lateRows,
                OutOfOrderRows = _outOfOrder,
                Reason = available ? null : _message,
                ProcessId = _targetPid,
                ProcessStartTimeUtc = _targetStartTimeUtcTicks > 0
                    ? new DateTime(_targetStartTimeUtcTicks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)
                    : null,
                MainSwapChain = _selectedSwapChain.Length == 0 ? null : _selectedSwapChain,
                MainSwapChainSelection = "Highest displayed-row count in the trailing 10 s, capped at 600 rows per swap chain; ties use ordinal swap-chain address.",
                SwapChainCandidates = _chains.Count,
                SwapChainChanges = _swapChainChanges,
                CaptureGeneration = _captureGeneration,
                CaptureRestarts = _captureRestarts,
                RestartGapCount = _restartGapCount,
                LastRestartGapMs = _lastRestartGapMs,
                MaximumRestartGapMs = _maximumRestartGapMs,
                LastDisplayedFrameAtMs = _lastDisplayAt,
                FrameSequence = _frameSequence,
                Samples = statistics.Samples,
                AverageFps = statistics.AverageFps,
                FrameTimeMs = statistics.FrameTimeMs,
                P50DisplayIntervalMs = statistics.FrameTimeMs,
                P95DisplayIntervalMs = statistics.P95DisplayIntervalMs,
                P99DisplayIntervalMs = statistics.P99DisplayIntervalMs,
                OnePercentLowFps = statistics.OnePercentLowFps,
                Stutters = statistics.MedianMultiplierStutters,
                StutterDefinition = "Displayed interval greater than 1.5 times the current-window P50; separate from target-budget overruns.",
                TargetFps = TargetFps > 0 ? (int?)TargetFps : null,
                TargetFrameBudgetMs = statistics.TargetFrameBudgetMs,
                TargetBudgetOverruns = statistics.TargetBudgetOverruns,
                TargetBudgetOverrunsPerMinute = statistics.TargetBudgetOverrunsPerMinute,
                DroppedRows = statistics.DroppedRows,
                NotDisplayedRows = statistics.NotDisplayedRows,
                InvalidDisplayRows = statistics.InvalidRows,
                Over120SecondRows = statistics.TooLongRows,
                LongFramesOverOneSecond = statistics.LongFramesOverOneSecond,
                SubmitIntervalP50Ms = statistics.SubmitIntervalP50Ms,
                DroppedFieldAvailable = _csv?.HasDroppedColumn == true,
                InvalidDropFlags = _csv?.InvalidDropFlags ?? 0,
                DuplicateRows = _csv?.DuplicateRows ?? 0,
                QueueOverflowRows = _queueOverflowRows,
                IgnoredSwapChainRows = _ignoredSwapChainRows,
                MissingSwapChainRows = _csv?.MissingSwapChainRows ?? 0,
                ShortSample = statistics.ShortSample,
                DataQualityDegraded = broken,
                DataQuality = broken ? "degraded" : statistics.DataQuality
            };
        }
        catch (Exception ex)
        {
            Stop(resetTarget: true);
            _retry = now + 15000;
            _message = "Frame source unavailable: " + ex.GetType().Name;
            Status = new { Available = false, Reason = _message };
        }
    }

    private static long GetProcessStartTimeUtcTicks(int pid)
    {
        using Process process = Process.GetProcessById(pid);
        if (process.HasExited) throw new InvalidOperationException("Target process exited before frame capture.");
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private List<(long At, DisplayFrameRow Row)> DrainWaiting(long now)
    {
        var received = new List<(long At, DisplayFrameRow Row)>();
        lock (_gate)
        {
            while (_waiting.TryPeek(out var item))
            {
                if (item.At > now && item.At - now <= 32) break;
                _waiting.Dequeue();
                if (now - item.At is < 0 or > WindowDurationMs)
                {
                    _lateRows++;
                    continue;
                }
                if (!_chains.TryGetValue(item.Row.SwapChain, out ChainWindow? chain))
                {
                    if (_chains.Count >= MaximumSwapChains)
                    {
                        _ignoredSwapChainRows++;
                        continue;
                    }
                    chain = new ChainWindow();
                    _chains.Add(item.Row.SwapChain, chain);
                }
                chain.Rows.Enqueue(item);
                while (chain.Rows.Count > MaximumWindowRows) chain.Rows.Dequeue();
                received.Add(item);
            }
        }
        return received;
    }

    private void PruneWindows(long now)
    {
        foreach ((string address, ChainWindow chain) in _chains.ToArray())
        {
            while (chain.Rows.TryPeek(out var item) && now - item.At > WindowDurationMs) chain.Rows.Dequeue();
            if (chain.Rows.Count == 0) _chains.Remove(address);
        }
    }

    private void Stop(bool resetTarget)
    {
        Process? child;
        lock (_gate)
        {
            child = _child;
            _child = null;
            _csv = null;
            _waiting.Clear();
        }
        if (child is not null || _fresh) Continuity++;
        _chains.Clear();
        _nextWake = 0;
        _lastDisplayAt = 0;
        _selectedSwapChain = string.Empty;
        _fresh = false;
        if (resetTarget)
        {
            if (_targetPid != 0) _retry = 0;
            _targetPid = 0;
            _targetStartTimeUtcTicks = 0;
            _previousCaptureEnd = 0;
            _lastTransportDelay = _maxTransportDelay = 0;
            _unmappedRows = _lateRows = _outOfOrder = _dropCheckpoint = 0;
            _lastRestartGapMs = 0;
            _maximumRestartGapMs = 0;
            _restartGapCount = 0;
            _queueOverflowRows = 0;
            _ignoredSwapChainRows = 0;
            _frameSequence = 0;
            _captureGeneration = 0;
            _captureRestarts = 0;
            _swapChainChanges = 0;
            _restartGapPending = false;
        }
        if (child is null) return;
        try
        {
            if (!child.HasExited)
            {
                using var stop = Process.Start(Command($"--session_name {_session} --terminate_existing_session"));
                if (stop is not null && !stop.WaitForExit(1000)) stop.Kill();
                if (!child.WaitForExit(1000)) child.Kill();
            }
        }
        catch (Exception e)
        {
            Logger.Warn($"Timed frame capture cleanup: {e.Message}");
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception stopError) { Logger.Warn($"Frame capture exit: {stopError.Message}"); }
        }
        finally
        {
            child.Dispose();
        }
    }

    public void Dispose() => Stop(resetTarget: true);

    private sealed class ChainWindow
    {
        public Queue<(long At, DisplayFrameRow Row)> Rows { get; } = new();
    }
}
