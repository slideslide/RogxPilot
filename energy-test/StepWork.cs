using System.Diagnostics;

// A deliberately single-threaded calibration load. Each completed unit is verified.
internal sealed class StepWork
{
    private readonly byte[]? _source, _copy;
    public string Kind { get; }
    public long Units { get; private set; }
    public long? StartTicks { get; private set; }
    public long? EndTicks { get; private set; }

    public StepWork(string kind)
    {
        Kind = kind;
        if (kind == "memory")
        {
            _source = new byte[64 * 1024 * 1024];
            _copy = new byte[_source.Length];
            new Random(301).NextBytes(_source);
        }
    }

    public static ulong Work(long start, int count)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < count; i++)
        {
            hash ^= unchecked((ulong)(start + i) + 0x9E3779B97F4A7C15UL);
            hash *= 1099511628211UL;
            hash ^= hash >> 29;
        }
        return hash;
    }

    private bool CheckUnit()
    {
        if (_source == null) return Work(0, 1_000_000) == 0x46af2e6c7f5b1894UL;
        _source[Units % _source.Length] ^= 1;
        _source.CopyTo(_copy!, 0);
        return _source.AsSpan().SequenceEqual(_copy);
    }

    // Leave a small margin for the next battery read. No extra worker or periodic timer.
    public bool RunUntil(long deadline)
    {
        StartTicks ??= Stopwatch.GetTimestamp();
        while (Stopwatch.GetTimestamp() < deadline - Stopwatch.Frequency / 50)
        {
            if (!CheckUnit()) return false;
            Units++;
        }
        EndTicks = Stopwatch.GetTimestamp();
        return true;
    }
}
