namespace RogxPowerDaemon;

// File.Replace can announce removal before the replacement handle is available.
// Coalesce the whole burst on the UI thread, including its final revision.
internal sealed class SnapshotSubscription : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly System.Windows.Forms.Timer _pending = new();
    private readonly SynchronizationContext _ui;
    private readonly Func<bool> _refresh;
    private bool _retrying;
    private long _lastRead;
    private int _scheduled;
    private volatile bool _disposed;

    internal SnapshotSubscription(string file, SynchronizationContext ui, Func<bool> refresh)
    {
        _ui = ui;
        _refresh = refresh;
        _pending.Tick += Deliver;
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(file)!, Path.GetFileName(file))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        _watcher.Created += Schedule;
        _watcher.Changed += Schedule;
        _watcher.Renamed += Schedule;
        _watcher.Deleted += Schedule;
        try { _watcher.EnableRaisingEvents = true; }
        catch { Dispose(); throw; }
    }

    private void Schedule(object sender, FileSystemEventArgs args)
    {
        if (_disposed || Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        try
        {
            _ui.Post(_ =>
            {
                if (_disposed) return;
                long elapsed = Environment.TickCount64 - _lastRead;
                _pending.Interval = PilotState.Sending ? 35 : (int)Math.Max(35, 200 - elapsed);
                _pending.Start();
            }, null);
        }
        catch (InvalidOperationException) when (_disposed) { }
    }

    private void Deliver(object? sender, EventArgs args)
    {
        _pending.Stop();
        Interlocked.Exchange(ref _scheduled, 0);
        if (_disposed) return;
        _lastRead = Environment.TickCount64;
        bool retrying = _retrying;
        _retrying = false;
        if (_refresh() || retrying || _disposed) return;
        // A newer file event takes precedence. Keep the retry asynchronous and bounded.
        if (Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        _retrying = true;
        _pending.Interval = 100;
        _pending.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Dispose();
        _pending.Dispose();
    }
}
