namespace RogxPowerDaemon;

// A DEVS response applies to one request on one supply. It is not a firmware readback.
internal sealed class ChargeLimitPolicy
{
    private string _source;
    private int _failures;
    private long _nextAttempt;
    private long? _idleSince, _lastIdleSample;
    private bool _retriedIdle;
    public int? Target { get; private set; }
    public int? Accepted { get; private set; }
    public string Status { get; private set; } = "pending";

    public static int? Resolve(DaemonConfig config, int manual, bool away)
    {
        if (manual != 0) return manual;
        if (config.AwayAcBatteryLimit == null) return null;
        return away ? config.AwayAcBatteryLimit : config.HomeBatteryLimit;
    }

    public void Reset()
    {
        Target = Accepted = null;
        _source = null;
        _failures = 0;
        _nextAttempt = 0;
        _idleSince = _lastIdleSample = null;
        _retriedIdle = false;
        Status = "pending";
    }

    public void Update(int? target, string source, long now, BatteryMeter meter, Func<int, int> write)
    {
        if (Target != target || _source != source)
        {
            Reset();
            Target = target;
            _source = source;
        }
        if (target is not (>= 60 and <= 100) || source is not ("AC" or "PD"))
        {
            Status = target == null ? "unmanaged" : "pending";
            return;
        }
        if (Accepted.HasValue)
        {
            bool idle = SustainedIdle(now, meter, target.Value);
            Status = idle ? "idle" : "accepted";
            if (!idle || _retriedIdle) return;
            _retriedIdle = true;
        }
        if (_failures >= 3 || now < _nextAttempt) return;
        int response = write(target.Value);
        if (response == 1)
        {
            Accepted = target;
            Status = _retriedIdle && _idleSince.HasValue ? "idle" : "accepted";
            _failures = 0;
            return;
        }
        Accepted = null;
        _idleSince = _lastIdleSample = null;
        _failures++;
        _nextAttempt = now + (_failures == 1 ? 10000 : 30000);
        Status = _failures < 3 ? "retry" : "rejected";
    }

    // Only fresh, consecutive battery-terminal readings count. Allow for recharge hysteresis.
    private bool SustainedIdle(long now, BatteryMeter meter, int target)
    {
        if (meter is not { Online: true, Direction: "idle", FullWh: > 0 } ||
            meter.SampleMs > now || now - meter.SampleMs > meter.ValidMs ||
            meter.RemainingWh * 100 > (target - 3) * meter.FullWh)
        {
            _idleSince = _lastIdleSample = null;
            return false;
        }
        if (!_lastIdleSample.HasValue || meter.SampleMs < _lastIdleSample || meter.SampleMs - _lastIdleSample > meter.ValidMs)
            _idleSince = meter.SampleMs;
        _lastIdleSample = meter.SampleMs;
        return meter.SampleMs - _idleSince >= 60000;
    }
}
