"""Import edge validation across Lake artifact versions and import modes."""

import copy
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from lean_artifact_inventory import Module, PROJECT_BUILD
from lean_module_imports import archive_imports, mismatched_imports
from lean_module_shards import pack_shard


class ImportEvidence(unittest.TestCase):
    def test_native_legacy_and_module_facets_across_archives(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            pin = Path(__file__).resolve().parents[3] / 'lean-toolchain'
            shutil.copyfile(pin, root / 'lean-toolchain')
            (root / 'lakefile.toml').write_text('name = "test"\n[[lean_lib]]\nname = "Demo"\n')
            (root / 'Demo').mkdir()
            sources = {'Legacy': 'def x := 1',
                       'A': 'module\npublic def a := 1',
                       'Public': 'module\npublic import Demo.A',
                       'Meta': 'module\nmeta import Demo.A',
                       'All': 'module\nimport all Demo.A',
                       'LegacyClient': 'import Demo.Legacy\nimport Demo.A'}
            modules = {}
            graph = {}
            for suffix, code in sources.items():
                name = 'Demo.' + suffix
                path = Path('Demo', suffix + '.lean')
                (root / path).write_text(code + '\n')
                modules[name] = Module('test', path, Path('.'))
                graph[name] = set()
            for name in ('Demo.Public', 'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'):
                graph[name].add('Demo.A')
            graph['Demo.LegacyClient'].add('Demo.Legacy')
            subprocess.run(['lake', 'build', *('+' + n + ':leanArts' for n in modules)],
                           cwd=root, check=True, stdout=subprocess.DEVNULL)
            def evidence(members, label):
                path = root / (label + '.tar.gz')
                row = pack_shard(root, modules, members, path, 'a' * 64, kind='compiler')
                return archive_imports(path, dict(row, asset=path.name), modules, members, root=root)
            producers = {'Demo.Legacy', 'Demo.A'}
            records = evidence(modules.keys() - producers, 'clients') | evidence(producers, 'producers')
            self.assertEqual(mismatched_imports(records, graph), (set(), set()))
            self.assertEqual(len(records['Demo.A']['parts']), 5)
            edited = copy.deepcopy(records)
            # A private facet is used by import all and by a legacy consumer of a modern module.
            edited['Demo.A']['parts'][2] = '0' * 16
            self.assertEqual(mismatched_imports(edited, graph), ({'Demo.All', 'Demo.LegacyClient'}, set()))
            # Replace A's real bytes with a different compiled version, retaining all four consumers.
            (root / 'Demo/A.lean').write_text('module\npublic def a := 2\n')
            subprocess.run(['lake', 'build', '+Demo.A:leanArts'], cwd=root, check=True, stdout=subprocess.DEVNULL)
            records.update(evidence({'Demo.A'}, 'changed'))
            self.assertEqual(mismatched_imports(records, graph),
                             ({'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'}, set()))
            # The body changed; the public-only client still sees the same interface.
            self.assertEqual(records['Demo.A']['parts'][0], edited['Demo.A']['parts'][0])
            # Old archives with no trace need a native check, even for consumers in another shard.
            records['Demo.A'] = None
            self.assertEqual(mismatched_imports(records, graph),
                             (set(), {'Demo.A', 'Demo.Public', 'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'}))
            # Do not let a matching trace conceal changed bytes in a historical compiler archive.
            (root / PROJECT_BUILD / 'lib/lean/Demo/A.olean').write_bytes(b'other version')
            partial = evidence(producers, 'broken')
            self.assertIsNone(partial['Demo.A'])
            self.assertIsNotNone(partial['Demo.Legacy'])
