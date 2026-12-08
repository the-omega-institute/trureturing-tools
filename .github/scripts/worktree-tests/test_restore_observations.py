"""Opt-in recovery diagnostics preserve receipts and hide remote credentials."""
import contextlib
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
sys.path.append(str(Path("tools/scripts/worktree").resolve()))
import lean_module_cache as cache


class Observations(unittest.TestCase):
    def test_selection_and_install_branches(self):
        for kind in ('compiler', 'report'):
            for scenario, reason in [('index', 'publication-unavailable'), ('target', 'published-target-unavailable'),
                                     ('key', 'missing-key'), ('mismatch', kind + '-key-mismatch'),
                                     ('installed', 'installed'), ('conflict', 'conflict'), ('seed', 'seeded')]:
                if kind == 'report' and scenario == 'seed':
                    continue
                with self.subTest(kind=kind, scenario=scenario), tempfile.TemporaryDirectory() as temporary:
                    row = dict(key='a', shard='s', report_inputs={})
                    index = dict(schema=cache.SCHEMA, kind=kind, targets={'M': row},
                                 shards={'s': dict(members=['M'], artifact_kind=kind)})
                    expected = dict(key='b' if scenario in ('mismatch', 'seed') else 'a')
                    if scenario == 'key': expected = {}
                    if scenario == 'index': index = None
                    if scenario == 'target': index['targets'] = {}
                    err, out = io.StringIO(), io.StringIO()
                    remote = Mock()
                    remote.download.side_effect = lambda row, archive: archive.write_bytes(b'fixture')
                    with patch.dict(os.environ, LEAN_CACHE_OBSERVE='1'), contextlib.redirect_stderr(err), contextlib.redirect_stdout(out), patch.object(cache, 'lake_seed_module', return_value=True), patch.object(cache, 'materialize_shared'), patch.object(cache, 'restore_shard', return_value=set() if scenario == 'conflict' else {'M'}):
                        cache.restore_artifacts(Path(temporary), {'M': Mock()}, {'M': expected}, index,
                                                {'M'}, remote, Path(temporary) / 'dest', kind,
                                                seeded=set() if scenario == 'seed' else None)
                    self.assertIn(reason, err.getvalue())
                    self.assertEqual(out.getvalue(), '')
                    if scenario in ('installed', 'conflict', 'seed'):
                        self.assertIn('fetched', err.getvalue())

    def test_disabled(self):
        with patch.dict(os.environ, LEAN_CACHE_OBSERVE='0'), contextlib.redirect_stderr(io.StringIO()) as err:
            cache.observe_restore('compiler', 'M', 'installed')
        self.assertEqual(err.getvalue(), '')

    def test_current_ci_counts_each_download_once_and_keeps_the_restore_error(self):
        with tempfile.TemporaryDirectory() as temporary:
            remote = Mock()
            def download(row, path):
                path.write_bytes(b'shard')
                return 'github-release'
            remote.download.side_effect = download
            targets = {n: dict(key='a', shard='s') for n in ('A', 'B')}
            index = dict(schema=cache.SCHEMA, kind='report', targets=targets,
                         shards={'s': dict(artifact_kind='report', members=['A', 'B'])})
            with patch.dict(os.environ, GITHUB_ACTIONS='true', GITHUB_JOB='current'), \
                    contextlib.redirect_stderr(io.StringIO()) as err, \
                    patch.object(cache, 'restore_shard', side_effect=ValueError('corrupt fixture')):
                os.environ.pop('LEAN_CACHE_OBSERVE', None)
                with self.assertRaisesRegex(ValueError, 'corrupt fixture'):
                    cache.restore_artifacts(Path(temporary), {}, targets, index, set(targets), remote,
                                            Path(temporary) / 'build', 'report')
            data = [line.split(' ', 1) for line in err.getvalue().splitlines()]
            transfers = [json.loads(raw) for tag, raw in data if tag == 'LEAN_CACHE_TRANSFER']
            self.assertEqual(len(transfers), 1)
            transfer = transfers[0]
            self.assertEqual((transfer['selected'], transfer['archive_bytes'], transfer['transport'], transfer['status']),
                             (2, 5, 'github-release', 'failed'))
            self.assertGreaterEqual(transfer['download_ns'], 0)
            self.assertGreaterEqual(transfer['restore_ns'], 0)
            events = [json.loads(raw) for tag, raw in data if tag == 'LEAN_CACHE_OBSERVATION']
            self.assertEqual({(row['module'], row['reason']) for row in events},
                             {(name, why) for name in targets for why in ('fetched', 'restore-failed')})
