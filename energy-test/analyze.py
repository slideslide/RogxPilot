"""Audit independent battery runs from EnergyTest --record. Offline, no device access."""
import argparse
from collections import Counter, defaultdict
from datetime import datetime
from hashlib import sha256
import json
from math import isfinite, sqrt
from pathlib import Path
import re
import statistics as stats


def numeric(value):
    return type(value) in (float, int) and isfinite(value)


def unix_time(value):
    # Python 3.9 accepts only three or six fractional digits. Windows can send seven.
    value = re.sub(r'\.(\d{1,7})(?=Z|[+-])', lambda m: '.' + m.group(1)[:6].ljust(6, '0'), value)
    stamp = datetime.fromisoformat(value.replace('Z', '+00:00'))
    if stamp.tzinfo is None:
        raise ValueError('missing UTC offset')
    return stamp.timestamp()


def battery_issue(sample):
    if (sample.get('systemPowerStatusOk') is not True or sample.get('batteryApiStatus') != 0
            or sample.get('batteryPresent') is not True):
        return 'battery_unavailable'
    if (sample.get('acLineStatus') != 0 or sample.get('batteryOnline') is not False
            or sample.get('charging') is not False or sample.get('discharging') is not True):
        return 'not_discharging_on_battery'
    full = sample.get('maximumCapacityMWh')
    capacity = sample.get('remainingCapacityMWh')
    if not (type(full) is int and 1000 <= full <= 150000 and type(capacity) is int and 0 <= capacity <= full):
        return 'invalid_capacity'
    signed, raw = sample.get('rawRateI32'), sample.get('rawRateU32')
    if type(signed) is not int or type(raw) is not int or not -250000 <= signed < -1 or raw != signed + 2**32:
        return 'invalid_signed_rate'
    return None


def state_issues(sample):
    state = sample.get('state')
    if not state:
        return ['missing_state']
    issues = []
    if state.get('PowerSource') != 'BAT' or state.get('LidKnown') is not True or state.get('LidOpen') is not True:
        issues.append('unconfirmed_battery_or_lid')
    if state.get('ProfileAccepted') is not True or state.get('OwnerMode') != 'DaemonOwned':
        issues.append('no_control')
    if state.get('Diagnostics.ThermalHold') is not False:
        issues.append('thermal_hold_or_unknown')
    if state.get('Diagnostics.PptMatched') is not True:
        issues.append('ppt_unconfirmed')
    if not state.get('InstanceId') or not state.get('Diagnostics.ServiceBuild'):
        issues.append('unknown_build_or_instance')
    now = sample['uptimeMs']
    age = unix_time(sample['utc']) - unix_time(state['UpdatedAt'])
    if not -0.25 <= age <= 18:
        issues.append('stale_snapshot')
    display_tick = state.get('Diagnostics.DisplaySampleMs')
    if not (numeric(display_tick) and -250 <= now - display_tick <= 15000 and numeric(state.get('Diagnostics.DisplayHz'))):
        issues.append('display_unconfirmed')
    sensor_tick = state.get('Sensors.SampleMs')
    if not (numeric(sensor_tick) and -250 <= now - sensor_tick <= 18000 and numeric(state.get('Sensors.Temp'))):
        issues.append('temperature_unconfirmed')
    return issues


def audit_static(header, samples, reasons):
    # The first 120 s establish the conditions. They must never enter the power estimate.
    warmup = header.get('warmupSeconds')
    interval = header['intervalSeconds']
    if warmup != 120 or interval not in (1, 2, 3, 4, 5) or not 480 <= header['durationSeconds'] <= 900:
        raise ValueError('static_protocol')
    skip = warmup // interval
    if len(samples) <= skip:
        raise ValueError('incomplete_warmup')
    initial = samples[0]
    hz = header['monotonicFrequency']
    keys = ('InstanceId', 'ConfigRevision', 'ActiveScenario', 'Diagnostics.ServiceBuild',
            'Diagnostics.ProbeBuild', 'Diagnostics.DisplayHz')
    expected = initial.get('state') or {}
    first_time = unix_time(initial['utc'])
    for index, sample in enumerate(samples):
        state = sample.get('state') or {}
        if sample.get('displayOn') is not True:
            reasons['screen_interrupted'] += 1
        if not numeric(sample.get('batteryLifePercent')) or not 40 < sample['batteryLifePercent'] <= 80:
            reasons['reserve'] += 1
        idle = state.get('IdleMs')
        if not numeric(idle) or idle < max(3000, (index * interval - 20) * 1000):
            reasons['input_detected'] += 1
        if state.get('Diagnostics.Blocked') is not False:
            reasons['controller_blocked'] += 1
        if any(state.get(key) is None or state.get(key) != expected.get(key) for key in keys):
            reasons['environment_changed'] += 1
        if index <= skip:
            seconds = (sample['monotonicTicks'] - initial['monotonicTicks']) / hz
            if (sample['sampleId'] != index + 1 or sample['monotonicFrequency'] != hz
                    or abs(seconds - interval * index) > 0.5 or abs(unix_time(sample['utc']) - first_time - seconds) > 1):
                reasons['warmup_interrupted'] += 1
        if index < skip:
            problem = battery_issue(sample)
            if problem:
                reasons[problem] += 1
            reasons.update(state_issues(sample))
    return skip


def analyze(rows, metadata=None):
    if len(rows) < 4 or rows[0].get('event') != 'run_start' or rows[-1].get('event') != 'run_stop':
        raise ValueError('incomplete_run')
    header, samples, stop = rows[0], rows[1:-1], rows[-1]
    run = header['runId']
    if (header.get('schema') != 'rogx-battery-run/v2' or not run or not header.get('pairId')
            or header['arm'] not in ('A', 'B') or any(row['runId'] != run for row in rows)
            or any(s.get('event') != 'sample' for s in samples)):
        raise ValueError('run_identity')
    interval = header['intervalSeconds']
    hz = header['monotonicFrequency']
    duration = header['durationSeconds']
    if min(hz, duration, interval) <= 0 or duration % interval:
        raise ValueError('bad_clock')
    reasons = Counter()
    skip = audit_static(header, samples, reasons) if header.get('mode') == 'static' else 0
    if header.get('mode', 'record') not in ('record', 'static') or (not skip and header.get('warmupSeconds', 0)):
        raise ValueError('unsupported_protocol')
    if (stop.get('stopReason') != 'completed' or stop['sampleCount'] != len(samples)
            or interval * (len(samples) - 1 - skip) != duration):
        reasons['incomplete_run'] += 1
    samples = samples[skip:]
    percent = samples[0].get('batteryLifePercent')
    if not numeric(percent) or not 40 <= percent <= 80:
        reasons['start_capacity_outside_plan'] += 1
    start = unix_time(samples[0]['utc'])
    ticks = samples[0]['monotonicTicks']
    joules = seconds = 0.0
    changes, steps, rates = [], [], []
    temperatures, sensors, energy = {}, set(), set()
    context = defaultdict(set)
    previous = None
    previous_ok = False
    changed_at = 0
    repeated = 0
    for index, sample in enumerate(samples, 1):
        tick = sample['monotonicTicks']
        if type(tick) is not int or sample['monotonicFrequency'] != hz or sample['sampleId'] != index + skip:
            raise ValueError('sample_sequence')
        elapsed = (tick - ticks) / hz
        if abs(unix_time(sample['utc']) - start - elapsed) > 1:
            reasons['clock_jump'] += 1
        issue = battery_issue(sample)
        if issue:
            reasons[issue] += 1
        else:
            rates.append(-sample['rawRateI32'] / 1000)
        reasons.update(state_issues(sample))
        state = sample.get('state') or {}
        for name in ('InstanceId', 'ConfigRevision', 'ActiveScenario', 'Diagnostics.ServiceBuild',
                     'Diagnostics.ProbeBuild', 'Diagnostics.DisplayHz'):
            context[name].add(state.get(name))
        stamp = state.get('Sensors.SampleMs')
        if numeric(stamp) and numeric(state.get('Sensors.Temp')):
            sensors.add(stamp)
            temperatures[stamp] = state['Sensors.Temp']
        if numeric(state.get('Energy.SampleMs')):
            energy.add(state['Energy.SampleMs'])
        if previous is not None:
            dt = (tick - previous['monotonicTicks']) / hz
            # Never connect two good points through a missing or rejected point.
            if dt <= 0 or dt > 1.5 * interval:
                reasons['clock_gap'] += 1
            elif previous_ok and not issue:
                joules += -previous['rawRateI32'] * dt / 1000
                seconds += dt
                step = previous['remainingCapacityMWh'] - sample['remainingCapacityMWh']
                if step < 0:
                    reasons['capacity_increased'] += 1
                if step > 0:
                    steps.append(step)
                if sample['rawRateI32'] == previous['rawRateI32'] and step == 0:
                    repeated += 1
                else:
                    changes.append(elapsed - changed_at)
                    changed_at = elapsed
        previous, previous_ok = sample, issue is None
    if abs(seconds - duration) > max(0.5, 0.01 * duration):
        reasons['coverage'] += 1
    if any(len(values) != 1 for values in context.values()):
        reasons['environment_changed'] += 1
    if len({s.get('maximumCapacityMWh') for s in samples}) > 1:
        reasons['battery_changed'] += 1
    integral = joules / 3600 if seconds else None
    cap = None
    if len(rates) == len(samples):
        cap = (samples[0]['remainingCapacityMWh'] - samples[-1]['remainingCapacityMWh']) / 1000
    if cap is None or cap <= 0 or len(steps) < 2:
        reasons['no_capacity_confirmation'] += 1
    metadata = metadata or {}
    # The smallest actual drop is not necessarily the meter resolution. Calibrate separately.
    resolution = metadata.get('resolutionMWh')
    edge = metadata.get('edgeSeconds')
    tolerance = None
    if numeric(resolution) and resolution > 0 and numeric(edge) and 0 <= edge < duration / 2 and rates:
        tolerance = 2 * (resolution / 1000 + max(rates) * (edge + interval) / 3600)
        if cap is not None and integral is not None and abs(cap - integral) > tolerance:
            reasons['capacity_rate_disagree'] += 1
    else:
        reasons['uncalibrated_edges'] += 1
    brightness = metadata.get('brightness')
    if not (numeric(brightness) and 0 <= brightness <= 100 and metadata.get('brightnessAfter') == brightness
            and metadata.get('displayStable') is True and metadata.get('workloadMatched') is True
            and metadata.get('stableBeforeSeconds', 0) >= 120 and metadata.get('conditionKey')
            and metadata.get('healthVerified') is True):
        reasons['unverified_conditions'] += 1
    # The pre-specified static protocol is stricter than exploratory short runs.
    if duration < 480:
        reasons['short_for_static'] += 1
    values = list(temperatures.values())
    if len(values) < 2 or abs(values[-1] - values[0]) > 3:
        reasons['thermal_drift_or_missing'] += 1
    return dict(run=run, pair=header['pairId'], arm=header['arm'], start=unix_time(rows[1]['utc']),
                measuredStart=start, warmupSeconds=skip * interval, end=unix_time(samples[-1]['utc']),
                usable=not reasons, exclusions=dict(reasons), duration=duration, samples=len(samples), validRates=len(rates),
                seconds=seconds, integralJ=joules if seconds else None, integralWh=integral,
                meanW=joules / seconds if seconds else None, capacityWh=cap, edgeAllowanceWh=tolerance,
                minObservedDropMWh=min(steps, default=None), repeatCount=repeated,
                medianUpdateSeconds=stats.median(changes[1:]) if len(changes) > 1 else None,
                maxSeenGapSeconds=max(changes + [elapsed - changed_at]), uniqueEnergy=len(energy), uniqueSensors=len(sensors),
                temperatureC=stats.mean(values) if values else None, startPercent=samples[0].get('batteryLifePercent'),
                context={k: list(v)[0] for k, v in context.items() if len(v) == 1}, condition=metadata.get('conditionKey'),
                brightness=brightness, cpuMs=stop.get('cpuMs'), interval=interval, recorder=header.get('recorderBuild'))


def paired(runs, ceiling, planned_pairs):
    blocks = defaultdict(list)
    seen = Counter()
    for run in runs:
        blocks[run['pair']].append(run)
        seen[run['run']] += 1
    overlap = set()
    ordered = sorted(runs, key=lambda r: r['start'])
    for i, run in enumerate(ordered):
        for later in ordered[i + 1:]:
            if later['start'] >= run['end']:
                break
            overlap.update((run['run'], later['run']))
    excluded = {}
    deltas, orders, bounds = {}, [], []
    protocol = set()
    for name, block in blocks.items():
        if sorted(r['arm'] for r in block) != ['A', 'B']:
            excluded[name] = 'incomplete_or_duplicate_arm'
            continue
        a, b = sorted(block, key=lambda r: r['arm'])
        if any(seen[r['run']] > 1 or r['run'] in overlap for r in block):
            excluded[name] = 'reused_or_overlapping_run'
        elif not a['usable'] or not b['usable']:
            excluded[name] = 'unusable_run'
        elif any(a[k] != b[k] for k in ('context', 'duration', 'condition', 'brightness', 'interval', 'recorder', 'warmupSeconds')):
            excluded[name] = 'different_conditions'
        elif (abs(a['temperatureC'] - b['temperatureC']) > 3 or abs(a['startPercent'] - b['startPercent']) > 10
              or max(a['start'], b['start']) - min(a['end'], b['end']) > 900):
            excluded[name] = 'unmatched_temperature_capacity_or_time'
        else:
            protocol.add((a['condition'], a['interval'], a['duration'], a['recorder'], a['brightness'],
                          a['context'].get('Diagnostics.ServiceBuild'), a['context'].get('Diagnostics.DisplayHz'),
                          a['warmupSeconds'], a['context'].get('Diagnostics.ProbeBuild')))
            orders.append('AB' if a['start'] < b['start'] else 'BA')
            deltas[name] = b['meanW'] - a['meanW']
            bounds.append(sum(r['edgeAllowanceWh'] * 3600 / r['seconds'] for r in block))
    n = len(deltas)
    summary = dict(completePairs=n, excluded=excluded, orders=orders, differenceW=deltas, plannedPairs=planned_pairs,
                   budgetW=ceiling, verdict='insufficient_evidence')
    if n == 0 or len(protocol) > 1:
        summary['mixedProtocol'] = len(protocol) > 1
        return summary
    differences = list(deltas.values())
    mean = stats.mean(differences)
    summary.update(meanW=mean, medianW=stats.median(differences), worstEdgeAllowanceW=max(bounds))
    if n < 3:
        return summary
    from scipy.optimize import brentq
    from scipy.stats import nct, t
    sd = stats.stdev(differences)
    critical = t.ppf(0.975, n - 1)
    err = critical * sd / sqrt(n)
    low, high = mean - err, mean + err
    # Two-sided paired t-test, power 0.8. Do not count individual polls as replications.
    def power(effect):
        return nct.cdf(-critical, n - 1, effect) + nct.sf(critical, n - 1, effect)
    mde = brentq(lambda effect: power(effect) - 0.8, 0, 50) * sd / sqrt(n) if sd else None
    summary.update(sdW=sd, ci95W=[low, high], mde80W=mde)
    if (n == planned_pairs and n >= 6 and abs(orders.count('AB') - orders.count('BA')) <= 1
            and sd > 0 and ceiling is not None and not excluded):
        if high + max(bounds) < ceiling:
            summary['verdict'] = 'within_increment_budget'
        elif low - max(bounds) > ceiling:
            summary['verdict'] = 'over_increment_budget'
    return summary


def load_run(path):
    data = path.read_bytes()
    meta_file = path.with_suffix('.meta.json')
    meta = None
    if meta_file.exists():
        meta = json.loads(meta_file.read_text(encoding='utf-8-sig'))
        if meta['sha256'].lower() != sha256(data).hexdigest():
            raise ValueError('manifest_mismatch')
    rows = [json.loads(line) for line in data.decode('utf-8-sig').splitlines() if line.strip()]
    return analyze(rows, meta)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('logs', type=Path, nargs='+')
    parser.add_argument('--budget-w', type=float, help='upper limit for paired B minus A in watts')
    parser.add_argument('--planned-pairs', type=int, help='independent pairs fixed before testing, minimum 6')
    args = parser.parse_args()
    reports, failures = [], {}
    for index, path in enumerate(args.logs, 1):
        try:
            reports.append(load_run(path))
        except (OSError, ValueError, TypeError, KeyError, AttributeError, OverflowError) as exc:
            failures[index] = type(exc).__name__
    stats_report = paired(reports, args.budget_w, args.planned_pairs)
    if failures:
        stats_report['verdict'] = 'insufficient_evidence'
    print(json.dumps(dict(runs=reports, rejectedInputs=failures, paired=stats_report), indent=2, allow_nan=False))
    return int(bool(failures))


if __name__ == '__main__':
    raise SystemExit(main())
