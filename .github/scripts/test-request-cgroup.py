"""Prospective swap qualification and comparison cohort contracts."""
from contextlib import redirect_stdout
from copy import deepcopy
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tools/benchmarks'))
import request_cgroup as cg
import scoped_report as bench


def sample():
    fresh = dict(populated=0, memory_peak=0, swap_peak=0, paging=dict.fromkeys(cg.PAGING, 0),
                 optional={'zswpin': 0}, pressure_us=dict.fromkeys(cg.PRESSURE, 0), oom=dict.fromkeys(cg.OOM, 0))
    after = deepcopy(fresh)
    after['memory_peak'] = 6000
    after['pressure_us']['some'] = 10
    data = dict(schema=1, before=fresh, after=after, pid=8, uid=1001, inode=10, status=0,
                kernel='test', boot='00000000-0000-0000-0000-000000000001', parent='job', observer='observer',
                name='report-' + uuid.uuid4().hex, controls={'cgroup.type':'domain', 'memory.max':'max'},
                ancestors={'.': {}, 'job': {}}, start_monotonic=1., command_seconds=1., lifetime_seconds=1.5,
                vm_before={'pswpin':10, 'pswpout':10}, vm_command_end={'pswpin':12, 'pswpout':10},
                vm_end={'pswpin':12, 'pswpout':10})
    return dict(scope=218, round=0, run='1', integration='candidate', seconds=1.,
                swap_pages={'pswpin':2, 'pswpout':0}, request_cgroup=data)


class RequestCgroup(unittest.TestCase):
    def test_charged_swap_and_oom(self):
        self.assertTrue(cg.attributed(sample()))
        for section, key in [('paging','pswpin'), ('paging','pswpout'), ('optional','zswpin'), ('oom','oom')]:
            with self.subTest(section=section, key=key):
                row = sample()
                row['request_cgroup']['after'][section][key] = 1
                self.assertFalse(cg.attributed(row))
        row = sample()
        row['request_cgroup']['after']['swap_peak'] = 4096
        self.assertFalse(cg.attributed(row))

    def test_observe_descendants_after_root_exit(self):
        row = sample()
        row['request_cgroup']['vm_end']['pswpout'] += 1
        self.assertFalse(cg.attributed(row))
        row = sample()
        row['request_cgroup']['after']['populated'] = 1
        with self.assertRaisesRegex(ValueError, 'lifetime'):
            cg.attributed(row)

    def test_empty_vm_window_still_requires_complete_evidence(self):
        row = sample()
        row['request_cgroup']['vm_before']['pswpin'] = 12
        row['swap_pages']['pswpin'] = 0
        self.assertTrue(cg.attributed(row))
        for field in ('paging','pressure_us','oom','optional','swap_peak','memory_peak'):
            with self.subTest(field=field):
                corrupt = deepcopy(row)
                del corrupt['request_cgroup']['after'][field]
                with self.assertRaises((KeyError, ValueError)):
                    cg.attributed(corrupt)
        for key in ('populated', 'memory_peak', 'swap_peak'):
            corrupt = deepcopy(row)
            corrupt['request_cgroup']['before'][key] = 1
            with self.assertRaises(ValueError):
                cg.attributed(corrupt)

    def test_reject_stale_or_mixed_cohort(self):
        row = sample()
        for field, value in [('status',23), ('uid',0), ('lifetime_seconds',.01)]:
            corrupt = deepcopy(row)
            corrupt['request_cgroup'][field] = value
            with self.assertRaises(ValueError):
                cg.validate_set([corrupt])
        for field in ('run','integration'):
            other = sample()
            other[field] += '-other'
            with self.assertRaisesRegex(ValueError, 'mixed ARM'):
                cg.validate_set([row, other])
        with self.assertRaisesRegex(ValueError, 'reused'):
            cg.validate_set([row, row])
        other = sample()
        other['request_cgroup']['controls']['memory.max'] = '2048'
        with self.assertRaisesRegex(ValueError, 'inconsistent request accounting'):
            cg.validate_set([row, other])

    def test_summary_keeps_both_selections_and_refuses_missing_request(self):
        with tempfile.TemporaryDirectory() as tmp:
            evidence = Path(tmp) / 'evidence'
            part = evidence / 'samples'
            part.mkdir(parents=True)
            output = Path(tmp) / 'summary.json'
            for repeat in range(5):
                for driver, workers in [('historical',1), *bench.CONFIGS]:
                    row = sample()
                    row.update(driver=driver, workers=workers, round=repeat, scenario='partial', extracted=list(range(11)),
                               charged_seconds=1 if workers==2 else 1.04, peak_tree_rss_bytes=6000,
                               memory_limit_bytes=10000, pin={'source_sha':bench.HISTORICAL_SHA if driver=='historical' else 'abc'},
                               outputs=dict.fromkeys(('', '.sha256', '.materials.zip', '.input.attestation'), 'same'))
                    for key in ('consumers','verdicts','snapshot','image','input_scope_hash','compiled_sha256',
                                'semantic_origins_sha256','source_inputs_sha256','added_report_preparation','production_origin'):
                        row[key] = 'same'
                    path = part / f'{driver}-{workers}-{repeat}.json'
                    path.write_text(json.dumps(row))
            with patch.object(bench,'CASES',{218:None}), patch.object(bench,'SCENARIOS',['partial']), \
                 patch.object(bench,'BUDGETS',{218:[2]}), redirect_stdout(io.StringIO()):
                with self.assertRaisesRegex(ValueError,'acceptance budget'):
                    bench.summarize(evidence,output)
                old, = bench.read(output)
                self.assertNotIn('request_cgroup', old)
                bench.summarize(evidence,output,True)
                result, = bench.read(output)
                self.assertEqual(1, result.pop('request_cgroup')['selected']['workers'])
                self.assertEqual(old,result)
                del row['request_cgroup']
                path.write_text(json.dumps(row))
                with self.assertRaisesRegex(ValueError, 'incomplete request cgroup'):
                    bench.summarize(evidence,output,True)


if __name__ == '__main__':
    unittest.main()
