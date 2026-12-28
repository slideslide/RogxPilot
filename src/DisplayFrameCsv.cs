using System.Globalization;
using System.Text;

namespace RogxPowerDaemon;

internal enum DisplayFrameDisposition
{
    Displayed,
    Dropped,
    NotDisplayed,
    Invalid,
    TooLong
}

internal sealed record DisplayFrameRow(
    int ProcessId,
    long ProcessStartTimeUtcTicks,
    string SwapChain,
    string UniqueId,
    double? DisplayIntervalMs,
    double? PresentIntervalMs,
    bool? Dropped,
    DisplayFrameDisposition Disposition,
    string DispositionReason)
{
    public long? PresentQpc { get; init; }
    public double? DisplayDelayMs { get; init; }
    public bool IsLongFrame => Disposition == DisplayFrameDisposition.Displayed && DisplayIntervalMs > 1000;
}

internal sealed class DisplayFrameCsvSession
{
    private const int MaximumSeenKeys = 8192;
    private const double MaximumDisplayIntervalMs = 120_000;
    private readonly int _processId;
    private readonly long _processStartTimeUtcTicks;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private CsvColumns? _columns;
    private bool _headerAttempted;

    public string? Error { get; private set; }
    public bool HasDroppedColumn => _columns?.Dropped >= 0;
    public long DuplicateRows { get; private set; }
    public long InvalidDropFlags { get; private set; }
    public long MissingSwapChainRows { get; private set; }

    public DisplayFrameCsvSession(int processId, long processStartTimeUtcTicks)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        if (processStartTimeUtcTicks <= 0) throw new ArgumentOutOfRangeException(nameof(processStartTimeUtcTicks));
        _processId = processId;
        _processStartTimeUtcTicks = processStartTimeUtcTicks;
    }

    public bool TryRead(string line, out DisplayFrameRow? row)
    {
        row = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        if (_columns is null)
        {
            if (_headerAttempted) return false;
            _headerAttempted = true;
            if (!TrySplitCsv(line.TrimStart('\uFEFF'), out var header))
            {
                Error = "Malformed PresentMon CSV header.";
                return false;
            }

            int processId = FindColumn(header, "ProcessID", "ProcessId");
            int swapChain = FindColumn(header, "SwapChainAddress");
            int displayInterval = FindColumn(header, "MsBetweenDisplayChange", "MsBetweenDisplayChanges");
            if (processId < 0 || swapChain < 0 || displayInterval < 0)
            {
                Error = "PresentMon CSV is missing ProcessID, SwapChainAddress, or MsBetweenDisplayChange.";
                return false;
            }

            _columns = new CsvColumns(
                processId,
                swapChain,
                displayInterval,
                FindColumn(header, "MsBetweenPresents", "MsBetweenPresent"),
                FindColumn(header, "Dropped"),
                FindColumn(header, "CPUStartQPC", "CPUStartTime", "TimeInSeconds"),
                FindColumn(header, "QPCTime"),
                FindColumn(header, "MsUntilDisplayed"));
            Error = null;
            return false;
        }

        if (!TrySplitCsv(line, out var fields))
        {
            Error = "Malformed PresentMon CSV row.";
            return false;
        }

        CsvColumns columns = _columns;
        int maximumRequiredIndex = Math.Max(columns.ProcessId, Math.Max(columns.SwapChain, columns.DisplayInterval));
        if (fields.Count <= maximumRequiredIndex ||
            !int.TryParse(fields[columns.ProcessId], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rowProcessId) ||
            rowProcessId != _processId)
        {
            return false;
        }

        string swapChainAddress = fields[columns.SwapChain].Trim();
        if (swapChainAddress.Length == 0)
        {
            MissingSwapChainRows++;
            return false;
        }

        long? presentQpc = columns.PresentQpc >= 0 && fields.Count > columns.PresentQpc &&
            long.TryParse(fields[columns.PresentQpc], NumberStyles.Integer, CultureInfo.InvariantCulture, out long counter) && counter > 0
            ? counter : null;
        double? displayDelay = columns.DisplayDelay >= 0 && fields.Count > columns.DisplayDelay &&
            double.TryParse(fields[columns.DisplayDelay], NumberStyles.Float, CultureInfo.InvariantCulture, out double delay) &&
            delay is >= 0 and <= MaximumDisplayIntervalMs ? delay : null;
        string timestamp = presentQpc?.ToString(CultureInfo.InvariantCulture) ??
            (columns.Timestamp >= 0 && fields.Count > columns.Timestamp ? fields[columns.Timestamp].Trim() : string.Empty);
        string uniqueId = timestamp.Length == 0 ? line : timestamp;
        string key = $"{_processId}|{swapChainAddress}|{uniqueId}";
        if (!_seen.Add(key))
        {
            DuplicateRows++;
            return false;
        }
        _seenOrder.Enqueue(key);
        if (_seenOrder.Count > MaximumSeenKeys) _seen.Remove(_seenOrder.Dequeue());

        bool? dropped = null;
        if (columns.Dropped >= 0 && fields.Count > columns.Dropped)
        {
            string value = fields[columns.Dropped].Trim();
            if (value.Equals("1", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                dropped = true;
            else if (value.Equals("0", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                dropped = false;
            else InvalidDropFlags++;
        }
        else if (columns.Dropped >= 0) InvalidDropFlags++;

        string displayText = fields.Count > columns.DisplayInterval ? fields[columns.DisplayInterval].Trim() : string.Empty;
        double? displayIntervalMs = ParsePositiveInterval(displayText);
        DisplayFrameDisposition disposition;
        string reason;
        if (dropped == true)
        {
            disposition = DisplayFrameDisposition.Dropped;
            reason = "PresentMon Dropped=1";
        }
        else if (displayText.Length == 0 || displayText == "0" || displayText == "0.0")
        {
            disposition = DisplayFrameDisposition.NotDisplayed;
            reason = "No display interval reported";
        }
        else if (!double.TryParse(displayText, NumberStyles.Float, CultureInfo.InvariantCulture, out double rawDisplay) ||
                 !double.IsFinite(rawDisplay) || rawDisplay < 0)
        {
            disposition = DisplayFrameDisposition.Invalid;
            reason = "Invalid MsBetweenDisplayChange";
        }
        else if (rawDisplay > MaximumDisplayIntervalMs)
        {
            displayIntervalMs = rawDisplay;
            disposition = DisplayFrameDisposition.TooLong;
            reason = "MsBetweenDisplayChange exceeds 120000 ms";
        }
        else if (rawDisplay == 0)
        {
            disposition = DisplayFrameDisposition.NotDisplayed;
            reason = "No display interval reported";
        }
        else
        {
            displayIntervalMs = rawDisplay;
            disposition = DisplayFrameDisposition.Displayed;
            reason = rawDisplay > 1000 ? "Displayed long frame" : "Displayed";
        }

        double? presentIntervalMs = columns.PresentInterval >= 0 && fields.Count > columns.PresentInterval
            ? ParsePositiveInterval(fields[columns.PresentInterval].Trim())
            : null;

        row = new DisplayFrameRow(
            rowProcessId,
            _processStartTimeUtcTicks,
            swapChainAddress,
            uniqueId,
            displayIntervalMs,
            presentIntervalMs,
            dropped,
            disposition,
            reason) { PresentQpc = presentQpc, DisplayDelayMs = displayDelay };
        Error = null;
        return true;
    }

    public void RecordDuplicate() => DuplicateRows++;

    private static double? ParsePositiveInterval(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) || value <= 0 || value > MaximumDisplayIntervalMs)
            return null;
        return value;
    }

    private static int FindColumn(IReadOnlyList<string> fields, params string[] names)
    {
        for (int i = 0; i < fields.Count; i++)
        {
            foreach (string name in names)
                if (fields[i].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    private static bool TrySplitCsv(string line, out List<string> fields)
    {
        fields = new List<string>();
        var value = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char character = line[i];
            if (character == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    value.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ',' && !quoted)
            {
                fields.Add(value.ToString());
                value.Clear();
            }
            else
            {
                value.Append(character);
            }
        }

        if (quoted) return false;
        fields.Add(value.ToString());
        return true;
    }

    private sealed record CsvColumns(int ProcessId, int SwapChain, int DisplayInterval, int PresentInterval, int Dropped,
        int Timestamp, int PresentQpc, int DisplayDelay);
}

// V1 QPCTime is present start. Anchor once per capture so delayed output cannot move old frames into a new energy window.
internal readonly record struct DisplayClock(long OriginQpc, long OriginMs, long Frequency)
{
    public long? At(DisplayFrameRow frame)
    {
        if (frame.PresentQpc is not long qpc || frame.DisplayDelayMs is not double delay ||
            Frequency <= 0 || OriginQpc <= 0 || qpc < OriginQpc || delay is < 0 or > 120000) return null;
        double elapsed = (qpc - OriginQpc) * 1000.0 / Frequency + delay;
        return elapsed is >= 0 and <= 240000 ? OriginMs + (long)Math.Round(elapsed) : null;
    }
}

internal sealed record DisplayFrameStatistics(
    int Samples,
    double? AverageFps,
    double? FrameTimeMs,
    double? P95DisplayIntervalMs,
    double? P99DisplayIntervalMs,
    double? OnePercentLowFps,
    int MedianMultiplierStutters,
    double? TargetFrameBudgetMs,
    int? TargetBudgetOverruns,
    double? TargetBudgetOverrunsPerMinute,
    int DroppedRows,
    int NotDisplayedRows,
    int InvalidRows,
    int TooLongRows,
    int LongFramesOverOneSecond,
    double? SubmitIntervalP50Ms,
    bool ShortSample,
    bool DataQualityDegraded,
    string DataQuality);

internal static class DisplayFrameAnalysis
{
    public static string? SelectPrimarySwapChain(IEnumerable<DisplayFrameRow> rows) => rows
        .Where(row => row.Disposition == DisplayFrameDisposition.Displayed)
        .GroupBy(row => row.SwapChain, StringComparer.Ordinal)
        .OrderByDescending(group => group.Count())
        .ThenBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => group.Key)
        .FirstOrDefault();

    public static DisplayFrameStatistics Calculate(
        IReadOnlyList<DisplayFrameRow> rows,
        bool droppedFlagAvailable,
        int targetFps,
        long queueOverflowRows,
        long ignoredSwapChainRows)
    {
        double[] display = rows
            .Where(row => row.Disposition == DisplayFrameDisposition.Displayed && row.DisplayIntervalMs.HasValue)
            .Select(row => row.DisplayIntervalMs!.Value)
            .OrderBy(value => value)
            .ToArray();
        double[] presents = rows
            .Where(row => row.PresentIntervalMs.HasValue)
            .Select(row => row.PresentIntervalMs!.Value)
            .OrderBy(value => value)
            .ToArray();

        int samples = display.Length;
        double? p50 = samples == 0 ? null : Percentile(display, 0.50);
        double averageInterval = samples == 0 ? 0 : display.Average();
        int tailCount = samples == 0 ? 0 : (int)Math.Ceiling(samples * 0.01);
        double? onePercentLowFps = samples < 100
            ? null
            : 1000.0 / display.Skip(samples - tailCount).Average();
        int stutters = p50.HasValue ? display.Count(value => value > p50.Value * 1.5) : 0;
        double? targetBudgetMs = targetFps > 0 ? 1000.0 / targetFps : null;
        int? budgetOverruns = targetBudgetMs.HasValue
            ? display.Count(value => value > targetBudgetMs.Value * 1.5)
            : null;
        double? budgetOverrunsPerMinute = budgetOverruns.HasValue && averageInterval > 0
            ? budgetOverruns.Value / (display.Sum() / 60_000.0)
            : null;
        int droppedRows = rows.Count(row => row.Disposition == DisplayFrameDisposition.Dropped);
        int notDisplayedRows = rows.Count(row => row.Disposition is DisplayFrameDisposition.Dropped or DisplayFrameDisposition.NotDisplayed);
        int invalidRows = rows.Count(row => row.Disposition is DisplayFrameDisposition.Invalid or DisplayFrameDisposition.TooLong);
        int tooLongRows = rows.Count(row => row.Disposition == DisplayFrameDisposition.TooLong);
        int longFrames = display.Count(value => value > 1000);
        bool shortSample = samples < 100;
        bool degraded = !droppedFlagAvailable || queueOverflowRows > 0 || ignoredSwapChainRows > 0 || invalidRows > 0;
        string quality = degraded ? "degraded" : shortSample ? "short-sample" : "stable";

        return new DisplayFrameStatistics(
            samples,
            samples == 0 ? null : 1000.0 / averageInterval,
            p50,
            samples == 0 ? null : Percentile(display, 0.95),
            samples == 0 ? null : Percentile(display, 0.99),
            onePercentLowFps,
            stutters,
            targetBudgetMs,
            budgetOverruns,
            budgetOverrunsPerMinute,
            droppedRows,
            notDisplayedRows,
            invalidRows,
            tooLongRows,
            longFrames,
            presents.Length == 0 ? null : Percentile(presents, 0.50),
            shortSample,
            degraded,
            quality);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double fraction)
    {
        int index = Math.Clamp((int)Math.Ceiling(sorted.Count * fraction) - 1, 0, sorted.Count - 1);
        return sorted[index];
    }
}
