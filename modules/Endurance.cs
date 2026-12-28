using System;
using System.Collections.Generic;
using System.Linq;

namespace RogxPowerDaemon;

internal sealed record EnduranceResult(
    double? MinutesLeft, int? ChargeLimit, bool Save, bool ThermalGuard, string Reason,
    double? DischargeWatts = null, double? TemperatureTrendCPerMinute = null,
    double? NoiseProxy = null, double? PdRatedWatts = null,
    double? BatteryChargeWatts = null, double? PdHeadroomWatts = null,
    int EnergySamples = 0, int TemperatureSamples = 0);

/// <summary>Read-only endurance, charge-target and thermal policy.</summary>
internal sealed class Endurance
{
    private const int WindowCapacity = 24;
    private const long WindowAgeMs = 15 * 60 * 1000;
    private readonly Queue<(long At, double Value)> _discharge = new();
    private readonly Queue<(long At, double Value)> _temperatures = new();
    private long _lastNowMs = long.MinValue;
    private long? _energyAt, _temperatureAt;
    private (bool Online, bool Pd)? _source;

    public void Reset()
    {
        _discharge.Clear();
        _temperatures.Clear();
        _energyAt = _temperatureAt = null;
        _source = null;
    }

    public EnduranceResult Update(PowerSample s, int targetMinutes, int? manualChargeLimit,
        bool home, bool tablet, double? chargeWatts, double? adapterWatts)
    {
        if (s.NowMs < _lastNowMs || _source != (s.Online, s.Pd)) Reset();
        _lastNowMs = s.NowMs;
        _source = (s.Online, s.Pd);
        long energyAt = s.EnergySampleMs ?? s.NowMs;
        long tempAt = s.SensorSampleMs ?? s.NowMs;
        bool freshEnergy = Current(energyAt, s.NowMs, _energyAt) && !s.Online && IsFinitePositive(s.Watts);
        bool freshTemp = Current(tempAt, s.NowMs, _temperatureAt) && IsFinite(s.Temp) && s.Temp is >= 0 and <= 125;
        Add(_discharge, ref _energyAt, s.NowMs, energyAt, freshEnergy ? s.Watts : null, s.EnergySampleMs.HasValue);
        Add(_temperatures, ref _temperatureAt, s.NowMs, tempAt, freshTemp ? s.Temp : null, s.SensorSampleMs.HasValue);
        bool established = freshEnergy && _discharge.Count >= 3 && _energyAt - _discharge.Peek().At >= 15000;
        double? dischargeWatts = established ? Median(_discharge.Select(point => point.Value)) : null;
        double? minutesLeft = IsFinitePositive(s.RemainingWh) && IsFinitePositive(dischargeWatts)
            ? 60 * s.RemainingWh!.Value / dischargeWatts!.Value : null;
        if (minutesLeft.HasValue && (minutesLeft.Value <= 0 || minutesLeft.Value >= 100000)) minutesLeft = null;

        double? trend = freshTemp ? TemperatureTrendPerMinute() : null;
        double hotThreshold = tablet ? 84 : 88;
        bool thermalGuard = freshTemp && (s.Temp >= 95 || s.Temp >= hotThreshold && trend >= 1.5 ||
            s.Temp >= 80 && trend >= 4.0);

        int? chargeLimit = !s.Owned ? null
            : manualChargeLimit is int requested
                ? Math.Clamp(requested, 50, 100)
                : s.Online ? (home ? 80 : 100) : null;
        double? noiseProxy = freshTemp ? NoiseProxy(s, tablet, dischargeWatts) : null;
        double? pdRated = IsFinitePositive(adapterWatts) ? adapterWatts : null;
        double? batteryCharge = IsFinitePositive(chargeWatts) && s.Online ? chargeWatts : null;
        double? targetWatts = !s.Online && targetMinutes > 0 && IsFinitePositive(s.RemainingWh)
            ? 60 * s.RemainingWh!.Value / targetMinutes : null;
        bool save = !s.Online && IsFinitePositive(dischargeWatts) && IsFinitePositive(targetWatts)
            && dischargeWatts > targetWatts * 1.15;

        string reason = BuildReason(s, dischargeWatts, minutesLeft, targetWatts,
            thermalGuard, chargeLimit, pdRated, batteryCharge);
        return new EnduranceResult(minutesLeft, chargeLimit, save, thermalGuard, reason,
            dischargeWatts, trend, noiseProxy, pdRated, batteryCharge, null, _discharge.Count, _temperatures.Count);
    }

    private double? TemperatureTrendPerMinute()
    {
        if (_temperatures.Count < 2) return null;
        var points = _temperatures.ToArray();
        if (points[^1].At - points[0].At < 30_000) return null;
        double meanX = points.Average(point => (point.At - points[0].At) / 60000.0);
        double meanY = points.Average(point => point.Value);
        double numerator = 0;
        double denominator = 0;
        foreach (var point in points)
        {
            double x = (point.At - points[0].At) / 60000.0 - meanX;
            numerator += x * (point.Value - meanY);
            denominator += x * x;
        }
        return denominator > 0 ? numerator / denominator : null;
    }

    private static double? NoiseProxy(PowerSample s, bool tablet, double? dischargeWatts)
    {
        if (!IsFinite(s.Temp) || !IsFinitePositive(dischargeWatts)) return null;
        double thermal = Math.Clamp((s.Temp!.Value - 45) / 45, 0, 1);
        double load = Math.Clamp(dischargeWatts!.Value / 45, 0, 1);
        double formFactor = tablet ? 1.15 : 1.0;
        return Math.Round(100 * Math.Clamp((0.65 * thermal + 0.35 * load) * formFactor, 0, 1), 1);
    }

    private static string BuildReason(PowerSample s, double? watts, double? minutes,
        double? targetWatts, bool thermalGuard, int? chargeLimit, double? pdRated, double? chargeWatts)
    {
        var reasons = new List<string>();
        if (minutes is not null) reasons.Add($"放电窗口中位数 {watts:F1} W，估算续航 {minutes:F0} 分钟");
        else reasons.Add("放电样本或剩余能量不足，续航未知");
        if (targetWatts is not null) reasons.Add($"目标时长功率预算 {targetWatts:F1} W");
        if (thermalGuard) reasons.Add("温度或升温趋势触发热保护建议");
        if (chargeLimit is not null) reasons.Add($"充电上限建议 {chargeLimit}%");
        else if (!s.Owned) reasons.Add("本服务未持有控制权，不给出充电限制");
        if (s.Pd && pdRated is not null)
            reasons.Add(chargeWatts is null
                ? $"PD 额定 {pdRated:F0} W，电池充电功率未知，余量未知"
                : $"PD 额定 {pdRated:F0} W，电池充电 {chargeWatts:F1} W，适配器可用余量未知");
        return string.Join("；", reasons);
    }

    private static bool Current(long stamp, long now, long? previous) =>
        stamp >= 0 && stamp <= now && now - stamp <= 18000 && (!previous.HasValue || stamp >= previous.Value);

    private static void Add(Queue<(long At, double Value)> queue, ref long? last, long now,
        long stamp, double? value, bool hasSourceTime)
    {
        // Legacy callers without a source clock explicitly supply one new sample per call.
        if (hasSourceTime && now - last > 25000) queue.Clear();
        if (value.HasValue && (last == null || stamp > last))
        {
            queue.Enqueue((stamp, value.Value));
            last = stamp;
        }
        while (queue.Count > WindowCapacity || (queue.Count > 0 && now - queue.Peek().At > WindowAgeMs))
            queue.Dequeue();
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return null;
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static bool IsFinite(double? value) => value.HasValue && double.IsFinite(value.Value);
    private static bool IsFinitePositive(double? value) => IsFinite(value) && value > 0;
}
