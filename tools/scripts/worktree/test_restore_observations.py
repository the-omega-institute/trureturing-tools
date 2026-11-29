"""Opt-in recovery diagnostics preserve receipts and hide remote credentials."""
import contextlib
import io
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
import lean_module_cache as cache


class Observations(unittest.TestCase):
    def test_selection_and_install_branches(self):
        for kind in ('compiler', 'report'):
            for scenario, reason in [('index', 'publication-unavailable'), ('target', 'published-target-unavailable'),
                                     ('key', 'missing-key'), ('mismatch', kind + '-key-mismatch'),
                                     ('installed', 'installed'), ('conflict', 'conflict'), ('seed', 'seeded')]:
                if kind == 'compiler' and scenario == 'key' or kind == 'report' and scenario == 'seed':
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
