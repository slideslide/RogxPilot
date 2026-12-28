using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace RogxPowerDaemon;

// Keep only bounded displayed intervals. CSV rows never leave the child stdout pipe.
internal sealed class LiveFrames : IDisposable
{
    private const string Hash = "809C339627136CB618B1C702A330045614D90BED42A9A4C74F0D817D8142845A";
    private readonly string _exe;
    private readonly object _gate = new();
    private readonly Queue<(long At, double Interval)> _waiting = new();
    private readonly Queue<double> _recent = new();
    private readonly string _session = $"RogxPilot{Environment.ProcessId}";
    private Process _child;
    private int _pid;
    private long _retry, _last;
    private string _message = "按需采集关闭";
    public List<double> NewFrames { get; } = new();
    public object Status { get; private set; } = new { Available = false };

    public LiveFrames(string directory) => _exe = Path.Combine(directory, "PilotApps", "Frames", "PresentMon-2.6.1-x64.exe");

    private ProcessStartInfo Command(string arguments) => new(_exe, arguments)
    {
        CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(_exe),
        RedirectStandardOutput = true, RedirectStandardError = true
    };

    private void Start(int pid)
    {
        using var file = File.OpenRead(_exe);
        if (Convert.ToHexString(SHA256.HashData(file)) != Hash) throw new InvalidDataException("Invalid PresentMon image");
        string args = $"--process_id {pid} --output_stdout --session_name {_session} --timed 120 " +
                      "--terminate_after_timed --terminate_on_proc_exit --no_console_stats --v1_metrics";
        var child = new Process { StartInfo = Command(args) };
        int id = -1, interval = -1, dropped = -1, chain = -1;
        string selected = null;
        child.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var fields = e.Data.Split(',');
            if (id < 0)
            {
                id = Array.FindIndex(fields, x => x.Equals("ProcessID", StringComparison.OrdinalIgnoreCase));
                interval = Array.FindIndex(fields, x => x.Equals("msBetweenDisplayChange", StringComparison.OrdinalIgnoreCase));
                dropped = Array.IndexOf(fields, "Dropped");
                chain = Array.IndexOf(fields, "SwapChainAddress");
                return;
            }
            if (interval < 0 || dropped < 0 || chain < 0 || fields.Length <= Math.Max(Math.Max(interval, id), Math.Max(chain, dropped))
                || fields[dropped] != "0" || !int.TryParse(fields[id], out int rowPid) || rowPid != pid
                || !double.TryParse(fields[interval], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)
                || !(ms is > 0 and <= 1000)) return;
            selected ??= fields[chain];
            if (selected != fields[chain]) return;
            lock (_gate)
            {
                if (_child != child) return;
                if (_waiting.Count == 600) _waiting.Dequeue();
                _waiting.Enqueue((Environment.TickCount64, ms));
            }
        };
        child.Start();
        lock (_gate) _child = child;
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        _pid = pid;
        _message = "等待目标进程的显示帧";
    }

    public void Read(int pid, bool enabled)
    {
        NewFrames.Clear();
        long now = Environment.TickCount64;
        try
        {
            if (_child != null && (!enabled || pid != _pid || _child.HasExited)) Stop();
            if (!enabled || pid <= 0)
            {
                Status = new { Available = false, Reason = "按需采集关闭" };
                return;
            }
            if (_child == null && now >= _retry)
            {
                _retry = now + 15000;
                Start(pid);
            }
            lock (_gate)
            {
                while (_waiting.TryDequeue(out var frame))
                {
                    if (now - frame.At > 2000) continue;
                    _last = frame.At;
                    NewFrames.Add(frame.Interval);
                    if (_recent.Count == 600) _recent.Dequeue();
                    _recent.Enqueue(frame.Interval);
                }
            }
            if (now - _last > 2000) _recent.Clear();
            if (_recent.Count == 0) { Status = new { Available = false, Reason = _message }; return; }
            var sorted = _recent.OrderBy(x => x).ToArray();
            var median = sorted[sorted.Length / 2];
            int tail = (int)Math.Ceiling(sorted.Length * .01);
            Status = new { Available = true, Samples = sorted.Length, FrameTimeMs = median,
                OnePercentLowFps = sorted.Length < 100 ? (double?)null : 1000 / sorted.TakeLast(tail).Average(),
                Stutters = sorted.Count(ms => ms > median * 1.5) };
        }
        catch (Exception ex)
        {
            Stop();
            _message = "帧源不可用 " + ex.GetType().Name;
            Status = new { Available = false, Reason = _message };
        }
    }

    private void Stop()
    {
        Process child;
        lock (_gate)
        {
            child = _child;
            _child = null;
            _waiting.Clear();
        }
        _recent.Clear();
        _pid = 0;
        if (child == null) return;
        try
        {
            if (!child.HasExited)
            {
                using var stop = Process.Start(Command($"--session_name {_session} --terminate_existing_session"));
                stop?.WaitForExit(500);
            }
        }
        catch (Exception e) { Logger.Warn($"Timed frame capture cleanup: {e.Message}"); }
        finally { child.Dispose(); }
    }

    public void Dispose() => Stop();
}
