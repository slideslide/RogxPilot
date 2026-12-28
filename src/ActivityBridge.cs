#nullable enable
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RogxPowerDaemon;

internal sealed class ActivityBridge : IDisposable
{
    private const string PipeName = "RogxPower.Activity.v1";
    private static readonly ActivitySignal Unknown = new(0, "unknown", "", "unknown", 0, false, false, false);
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private ActivitySignal _latest = Unknown;
    private long _receivedAt;
    private Action? _wake;

    public ActivitySignal Read()
    {
        lock (_gate)
        {
            if (_receivedAt == 0 || Environment.TickCount64 - _receivedAt > 3000) return Unknown;
            return _latest;
        }
    }

    public void Start(Action wake)
    {
        ArgumentNullException.ThrowIfNull(wake);
        lock (_gate)
        {
            if (_stop is not null) return;
            _wake = wake;
            _stop = new CancellationTokenSource();
            _ = Task.Run(() => ReceiveLoopAsync(_stop.Token));
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.In, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
                await pipe.ConnectAsync(1000, token).ConfigureAwait(false);
                var pending = new byte[2048];
                int used = 0;
                var chunk = new byte[512];
                while (!token.IsCancellationRequested && pipe.IsConnected)
                {
                    int count = await pipe.ReadAsync(chunk, token).ConfigureAwait(false);
                    if (count == 0) break;
                    for (int i = 0; i < count; i++)
                    {
                        byte value = chunk[i];
                        if (value == 10)
                        {
                            var message = JsonSerializer.Deserialize<ProbeMessage>(pending.AsSpan(0, used));
                            used = 0;
                            if (message is null || !IsValid(message)) continue;
                            ActivitySignal next = new(message.IdleMs, message.Kind, message.AppId, message.Category,
                                message.ProcessId, message.Launched, message.Fullscreen, message.BackgroundCritical)
                            {
                                TaskProcessId = message.TaskProcessId, TaskProcessStartedUtc = message.TaskProcessStartedUtc,
                                AppBuild = message.AppBuild, ProbeVersion = VerifiedVersion(message.ProbeVersion), ProbeBuild = message.ProbeBuild,
                                ProbeRuntime = VerifiedVersion(message.ProbeRuntime), DisplayHz = message.DisplayHz,
                                DisplaySampleMs = message.DisplaySampleMs, DisplayStatus = message.DisplayStatus switch
                                {
                                    "pending" or "verified" or "inactive" or "topology" or "changed-externally" or
                                    "rejected" or "unavailable" or "unsupported" => message.DisplayStatus,
                                    _ => null
                                }
                            };
                            Action? wake = null;
                            lock (_gate)
                            {
                                bool changed = next.AppId != _latest.AppId || next.Kind != _latest.Kind ||
                                    next.ProcessId != _latest.ProcessId || next.TaskProcessStartedUtc != _latest.TaskProcessStartedUtc ||
                                    next.Launched || next.BackgroundCritical != _latest.BackgroundCritical ||
                                    next.Fullscreen != _latest.Fullscreen || next.DisplayHz != _latest.DisplayHz ||
                                    next.DisplayStatus != _latest.DisplayStatus || next.ProbeBuild != _latest.ProbeBuild;
                                _latest = next;
                                _receivedAt = Environment.TickCount64;
                                if (changed) wake = _wake;
                            }
                            wake?.Invoke();
                            continue;
                        }
                        if (used == pending.Length) throw new InvalidDataException("Activity probe message exceeded 2048 bytes");
                        pending[used++] = value;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (TimeoutException) { }
            catch (JsonException) { }
            if (!token.IsCancellationRequested)
                try { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
        }
    }

    private static string? VerifiedVersion(string? text) =>
        text is { Length: <= 30 } && Version.TryParse(text, out var version) ? version.ToString() : null;

    private static bool IsValid(ProbeMessage message) =>
        message.SentAtMs >= Environment.TickCount64 - 3000 && message.SentAtMs <= Environment.TickCount64 + 3000 &&
        message.IdleMs is >= 0 and <= 604800000 && message.ProcessId is >= 0 and <= 4194304 &&
        message.TaskProcessId is >= 0 and <= 4194304 && message.TaskProcessStartedUtc >= 0 && message.AppBuild >= 0 &&
        message.AppId is { Length: <= 64 } && Regex.IsMatch(message.AppId, "^(|[0-9a-f]{32})$") &&
        message.Category is "unknown" or "game" or "video" or "browser" or "development" or "remote" or "office" or "other" &&
        message.Kind is "unknown" or "idle" or "input" or "foreground";

    public void Dispose()
    {
        CancellationTokenSource? stop;
        lock (_gate) { stop = _stop; _stop = null; _wake = null; }
        if (stop is null) return;
        stop.Cancel();
        stop.Dispose();
    }

    private sealed class ProbeMessage
    {
        public long SentAtMs { get; set; }
        public long IdleMs { get; set; }
        public string Kind { get; set; } = "unknown";
        public string AppId { get; set; } = "";
        public string Category { get; set; } = "unknown";
        public int ProcessId { get; set; }
        public int TaskProcessId { get; set; }
        public long TaskProcessStartedUtc { get; set; }
        public long AppBuild { get; set; }
        public bool Launched { get; set; }
        public bool Fullscreen { get; set; }
        public bool BackgroundCritical { get; set; }
        public string? ProbeVersion { get; set; }
        public Guid? ProbeBuild { get; set; }
        public string? ProbeRuntime { get; set; }
        public int? DisplayHz { get; set; }
        public long? DisplaySampleMs { get; set; }
        public string? DisplayStatus { get; set; }
    }
}
