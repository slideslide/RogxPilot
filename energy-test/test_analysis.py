"""Synthetic regressions for the battery protocol. No files or hardware required."""
from datetime import datetime, timezone
import unittest

from analyze import analyze, paired


def utc(seconds):
    return datetime.fromtimestamp(1700000000 + seconds, tz=timezone.utc).strftime('%Y-%m-%dT%H:%M:%S.0000000Z')


def fixture(pair=1, arm='A', offset=0, watts=9):
    run = f'run{pair}{arm}'
    rows = [dict(event='run_start', schema='rogx-battery-run/v2', pairId=f'pair{pair}', arm=arm, runId=run,
                 durationSeconds=600, intervalSeconds=5, monotonicFrequency=1000, recorderBuild='test')]
    for seconds in range(0, 601, 5):
        stamp = (offset + seconds) * 1000
        date = utc(offset + seconds)
        state = {'PowerSource': 'BAT', 'LidKnown': True, 'LidOpen': True, 'ProfileAccepted': True,
                 'OwnerMode': 'DaemonOwned', 'Diagnostics.ThermalHold': False, 'Diagnostics.PptMatched': True,
                 'Diagnostics.ServiceBuild': 'test', 'InstanceId': 'test', 'UpdatedAt': date,
                 'Diagnostics.DisplaySampleMs': stamp, 'Diagnostics.DisplayHz': 60,
                 'Sensors.SampleMs': stamp, 'Energy.SampleMs': stamp, 'Sensors.Temp': 43.0}
        rate = -round(watts * 1000)
        rows.append(dict(event='sample', runId=run, sampleId=seconds // 5 + 1, monotonicTicks=stamp,
                         uptimeMs=stamp, monotonicFrequency=1000, utc=date, systemPowerStatusOk=True,
                         batteryApiStatus=0, batteryPresent=True, batteryOnline=False, charging=False, discharging=True,
                         acLineStatus=0, maximumCapacityMWh=60000, batteryLifePercent=70, rawRateI32=rate,
                         rawRateU32=rate + 2**32, remainingCapacityMWh=42000 + round(rate * seconds / 3600), state=state))
    rows.append(dict(event='run_stop', runId=run, sampleCount=121, stopReason='completed'))
    meta = dict(resolutionMWh=1, edgeSeconds=1, brightness=45, brightnessAfter=45, displayStable=True,
                workloadMatched=True, stableBeforeSeconds=120, conditionKey='fixture', healthVerified=True)
    return rows, meta


class BatteryAnalysis(unittest.TestCase):
    def test_energy_and_direction(self):
        rows, meta = fixture()
        result = analyze(rows, meta)
        self.assertTrue(result['usable'])
        self.assertEqual((result['seconds'], result['integralJ'], result['capacityWh']), (600, 5400, 1.5))
        for field, bad in [('rawRateI32', 9000), ('rawRateU32', 9000), ('rawRateI32', -1), ('charging', True),
                           ('batteryOnline', None), ('acLineStatus', 1), ('remainingCapacityMWh', 0xffffffff)]:
            with self.subTest(field=field):
                rows, meta = fixture()
                rows[2][field] = bad
                result = analyze(rows, meta)
                self.assertFalse(result['usable'])
                self.assertEqual(result['seconds'], 590)  # both adjacent intervals removed

    def test_stability_and_clock(self):
        for key, bad in [('LidKnown', False), ('LidOpen', False), ('OwnerMode', 'AcActive'),
                         ('Diagnostics.DisplayHz', 180), ('Diagnostics.PptMatched', False), ('InstanceId', 'changed'),
                         ('Diagnostics.ThermalHold', True), ('Sensors.SampleMs', 0), ('UpdatedAt', utc(0))]:
            with self.subTest(key=key):
                rows, meta = fixture()
                rows[80]['state'][key] = bad
                self.assertFalse(analyze(rows, meta)['usable'])
        rows, meta = fixture()
        self.assertFalse(analyze(rows)['usable'])
        self.assertFalse(analyze(rows, dict(meta, brightnessAfter=50))['usable'])
        rows[50]['monotonicTicks'] = rows[49]['monotonicTicks']
        self.assertIn('clock_gap', analyze(rows, meta)['exclusions'])
        rows, meta = fixture()
        rows[-2]['remainingCapacityMWh'] -= 1000
        self.assertIn('capacity_rate_disagree', analyze(rows, meta)['exclusions'])
        with self.assertRaises(ValueError):
            analyze(rows[:-1], meta)

    def test_timed_static_window(self):
        rows, meta = fixture()
        rows[0].update(warmupSeconds=120, durationSeconds=480, mode='static')
        for i, sample in enumerate(rows[1:-1]):
            sample['displayOn'] = True
            sample['state'].update({'IdleMs': 90000 + i * 5000, 'Diagnostics.Blocked': False,
                                    'ActiveScenario': 'Home_BAT_Open', 'Diagnostics.ProbeBuild': 'probe',
                                    'ConfigRevision': 2})
        result = analyze(rows, meta)
        self.assertTrue(result['usable'], result['exclusions'])
        self.assertEqual((result['seconds'], result['integralJ'], result['capacityWh']), (480, 4320, 1.2))
        self.assertEqual(result['samples'], 97)
        rows[4]['displayOn'] = False
        self.assertIn('screen_interrupted', analyze(rows, meta)['exclusions'])
        rows[4]['displayOn'] = True
        rows[70]['state']['IdleMs'] = 2000
        self.assertIn('input_detected', analyze(rows, meta)['exclusions'])
        rows[70]['state']['IdleMs'] = 435000
        rows[50]['state']['ConfigRevision'] = 3
        self.assertIn('environment_changed', analyze(rows, meta)['exclusions'])
        rows[50]['state']['ConfigRevision'] = 2
        rows[8]['state']['PowerSource'] = 'PD'
        self.assertIn('unconfirmed_battery_or_lid', analyze(rows, meta)['exclusions'])
        rows[8]['state']['PowerSource'] = 'BAT'
        rows[-2]['batteryLifePercent'] = 39
        self.assertIn('reserve', analyze(rows, meta)['exclusions'])
        rows[-2]['batteryLifePercent'] = 70
        rows[5]['monotonicTicks'] += 1800
        self.assertIn('warmup_interrupted', analyze(rows, meta)['exclusions'])
        rows[5]['monotonicTicks'] -= 1800
        rows[0]['warmupSeconds'] = 0
        with self.assertRaises(ValueError):
            analyze(rows, meta)

    def test_independent_pairs(self):
        runs = []
        for pair in range(6):
            for index, arm in enumerate('AB' if pair % 2 else 'BA'):
                watts = 9 if arm == 'A' else 8 + 0.02 * pair
                runs.append(analyze(*fixture(pair, arm, pair * 1800 + index * 750, watts)))
        result = paired(runs, 0.1, 6)
        self.assertEqual(result['completePairs'], 6)
        self.assertAlmostEqual(result['meanW'], -0.95)
        self.assertLess(result['ci95W'][1], 0)
        self.assertEqual(result['verdict'], 'within_increment_budget')
        self.assertEqual(paired(runs, None, 6)['verdict'], 'insufficient_evidence')
        self.assertEqual(paired(runs, -0.95, 6)['verdict'], 'insufficient_evidence')
        self.assertEqual(paired(runs[:4], 0.1, 6)['completePairs'], 2)
        self.assertNotIn('ci95W', paired(runs[:4], 0.1, 6))
        self.assertEqual(paired(runs[:-1], 0.1, 6)['completePairs'], 5)
        self.assertEqual(paired(runs + runs[:1], 0.1, 6)['completePairs'], 5)
        runs[1]['brightness'] = 50
        self.assertEqual(paired(runs, 0.1, 6)['completePairs'], 5)


if __name__ == '__main__':
    unittest.main()
