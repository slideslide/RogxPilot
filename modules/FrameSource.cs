using System.Globalization;
using System.Text;

namespace RogxPowerDaemon;

/// <summary>Reads only newly appended displayed-frame rows from a local PresentMon CSV.</summary>
internal sealed class FrameSource : IDisposable
{
    private const string CsvPathVariable = "ROGX_PRESENTMON_CSV";
    private const string DefaultCsvPath = @"C:\ProgramData\RogxPowerDaemon\PilotData\frames.csv";
    private const int WindowSize = 600;
    private const int MaxBytesPerRead = 64 * 1024;
    private const int MaxRowsPerRead = 512;
    private const int MaxLineBytes = 16 * 1024;
    private const long FreshnessLimitMs = 2_000;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromMilliseconds(50);
    private readonly string _path;
    private readonly Queue<double> _frameTimes = new();
    private FileStream? _stream;
    private byte[] _pending = Array.Empty<byte>();
    private string[]? _header;
    private int _processId;
    private long _frameSequence;
    private long _lastSampleAtMs;
    private long _sampleCount;
    private long _stutterCount;
    private string? _error;
    private bool _disposed;

    public FrameSource()
    {
        string? configuredPath = Environment.GetEnvironmentVariable(CsvPathVariable);
        _path = string.IsNullOrWhiteSpace(configuredPath) ? DefaultCsvPath : configuredPath;
    }

    public object Status
    {
        get
        {
            bool fresh = _lastSampleAtMs != 0 && Environment.TickCount64 - _lastSampleAtMs <= FreshnessLimitMs;
            double? slowestOnePercent = SlowestOnePercentMean();
            return new
            {
                Source = "PresentMon CSV displayed-frame interval",
                Path = _path,
                ProcessId = _processId,
                Available = fresh && _sampleCount > 0,
                Reason = _error ?? (!fresh ? "Waiting for fresh displayed-frame samples." : null),
                Samples = _sampleCount,
                FrameSequence = _frameSequence,
                LastSampleAtMs = _lastSampleAtMs == 0 ? (long?)null : _lastSampleAtMs,
                FrameTimeMs = fresh ? Median(_frameTimes) : (double?)null,
                OnePercentLowFps = fresh && slowestOnePercent is > 0 ? 1000.0 / slowestOnePercent.Value : (double?)null,
                Stutters = _stutterCount,
                StutterDefinition = "display interval > 1.5x the preceding rolling median"
            };
        }
    }

    /// <summary>Returns a window median only when this call consumed at least one new valid row for processId.</summary>
    public double? Read(int processId, bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!enabled) { _error = "Frame sampling is disabled."; return null; }
        if (processId <= 0) { _error = "No valid foreground process ID was supplied."; return null; }
        if (!Path.IsPathFullyQualified(_path) || _path.StartsWith(@"\\", StringComparison.Ordinal))
        { _error = "PresentMon CSV path must be a fully qualified local path."; return null; }

        if (_processId != processId) ResetWindow(processId);
        try
        {
            EnsureStreamAtLiveEnd();
            int accepted = ReadAppendedRows(processId);
            _error = accepted == 0 ? "No new valid displayed-frame rows for the foreground process." : null;
            return accepted > 0 ? Median(_frameTimes) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or OperationCanceledException)
        {
            _error = ex is OperationCanceledException
                ? $"PresentMon CSV read exceeded the {IoTimeout.TotalMilliseconds:0} ms IO budget."
                : $"PresentMon CSV unavailable: {ex.Message}";
            return null;
        }
    }

    private void EnsureStreamAtLiveEnd()
    {
        if (_stream is null)
        {
            _stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                MaxBytesPerRead, FileOptions.SequentialScan | FileOptions.Asynchronous);
            ReadHeaderAndSeekToEnd();
            return;
        }
        if (_stream.Length < _stream.Position)
        {
            ResetStream();
            EnsureStreamAtLiveEnd();
        }
    }

    private void ReadHeaderAndSeekToEnd()
    {
        byte[] headerBytes = new byte[MaxLineBytes];
        int count = 0;
        while (count < headerBytes.Length)
        {
            int read = ReadWithTimeout(headerBytes, count, Math.Min(1024, headerBytes.Length - count));
            if (read == 0) throw new FormatException("CSV header is missing or too long.");
            int newline = Array.IndexOf(headerBytes, (byte)'\n', count, read);
            if (newline >= 0)
            {
                int length = newline - count;
                count = newline;
                if (count > 0 && headerBytes[count - 1] == (byte)'\r') count--;
                _header = ParseCsvLine(Encoding.UTF8.GetString(headerBytes, 0, count));
                ValidateHeader(_header);
                _stream!.Position = newline + 1;
                _stream.Position = _stream.Length;
                _pending = Array.Empty<byte>();
                return;
            }
            count += read;
        }
        throw new FormatException("CSV header is too long.");
    }

    private int ReadAppendedRows(int processId)
    {
        byte[] buffer = new byte[MaxBytesPerRead];
        int read = ReadWithTimeout(buffer, 0, buffer.Length);
        byte[] combined = new byte[_pending.Length + read];
        Buffer.BlockCopy(_pending, 0, combined, 0, _pending.Length);
        if (read > 0) Buffer.BlockCopy(buffer, 0, combined, _pending.Length, read);
        int lineStart = 0;
        int accepted = 0;
        int rows = 0;
        for (int i = 0; i < combined.Length && rows < MaxRowsPerRead; i++)
        {
            if (combined[i] != (byte)'\n') continue;
            int length = i - lineStart;
            if (length > 0 && combined[i - 1] == (byte)'\r') length--;
            if (length > MaxLineBytes) throw new FormatException("CSV row exceeds the maximum permitted length.");
            if (ProcessLine(Encoding.UTF8.GetString(combined, lineStart, length), processId)) accepted++;
            rows++;
            lineStart = i + 1;
        }
        _pending = combined.AsSpan(lineStart).ToArray();
        if (Array.IndexOf(_pending, (byte)'\n') < 0 && _pending.Length > MaxLineBytes)
            throw new FormatException("Incomplete CSV row exceeds the maximum permitted length.");
        return accepted;
    }

    private int ReadWithTimeout(byte[] buffer, int offset, int count)
    {
        using var cancellation = new CancellationTokenSource(IoTimeout);
        return _stream!.ReadAsync(buffer.AsMemory(offset, count), cancellation.Token)
            .AsTask().GetAwaiter().GetResult();
    }

    private bool ProcessLine(string line, int processId)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        string[] cells = ParseCsvLine(line);
        int pidColumn = FindColumn(_header!, "ProcessID", "ProcessId", "Process Id");
        int intervalColumn = FindColumn(_header!, "MsBetweenDisplayChange", "MsBetweenPresents", "MsBetweenDisplayChanges");
        if (cells.Length <= Math.Max(pidColumn, intervalColumn)) return false;
        if (!int.TryParse(cells[pidColumn], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rowPid) || rowPid != processId) return false;
        if (!double.TryParse(cells[intervalColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out double frameMs) ||
            !double.IsFinite(frameMs) || frameMs <= 0 || frameMs > 1_000) return false;

        if (_frameTimes.Count > 0 && frameMs > Median(_frameTimes) * 1.5) _stutterCount++;
        _frameTimes.Enqueue(frameMs);
        if (_frameTimes.Count > WindowSize) _frameTimes.Dequeue();
        _sampleCount++;
        _frameSequence++;
        _lastSampleAtMs = Environment.TickCount64;
        return true;
    }

    private static void ValidateHeader(string[] header)
    {
        if (FindColumn(header, "ProcessID", "ProcessId", "Process Id") < 0 ||
            FindColumn(header, "MsBetweenDisplayChange", "MsBetweenPresents", "MsBetweenDisplayChanges") < 0)
            throw new FormatException("CSV needs a ProcessID and a displayed-frame interval column.");
    }

    private static string[] ParseCsvLine(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == ',' && !quoted) { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString());
        return cells.ToArray();
    }

    private static int FindColumn(string[] columns, params string[] names)
    {
        for (int i = 0; i < columns.Length; i++)
            if (names.Any(name => string.Equals(columns[i].Trim(), name, StringComparison.OrdinalIgnoreCase))) return i;
        return -1;
    }

    private void ResetWindow(int processId)
    {
        _processId = processId;
        _frameTimes.Clear();
        _frameSequence = 0;
        _lastSampleAtMs = 0;
        _sampleCount = 0;
        _stutterCount = 0;
        ResetStream();
    }

    private void ResetStream()
    {
        _stream?.Dispose();
        _stream = null;
        _pending = Array.Empty<byte>();
        _header = null;
    }

    private static double Median(IEnumerable<double> values) => Quantile(values, 0.50);
    private double? SlowestOnePercentMean()
    {
        if (_frameTimes.Count == 0) return null;
        double[] sorted = _frameTimes.OrderByDescending(value => value).ToArray();
        int count = Math.Max(1, (int)Math.Ceiling(sorted.Length * 0.01));
        return sorted.Take(count).Average();
    }
    private static double Quantile(IEnumerable<double> values, double percentile)
    {
        double[] sorted = values.OrderBy(value => value).ToArray();
        int index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    public void Dispose()
    {
        if (_disposed) return;
        ResetStream();
        _disposed = true;
    }
}
