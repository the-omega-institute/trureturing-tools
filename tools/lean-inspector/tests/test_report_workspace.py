"""Compare read-only report lookups with a prepared Lean 4.35 workspace."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import report_workspace


class PreparedWorkspaceTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix='report-layout.')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        toolchain = Path(__file__).resolve().parents[3] / 'lean-toolchain'
        shutil.copyfile(toolchain, self.root / 'lean-toolchain')
        self.lean = shutil.which('lean')
        self.lake = os.environ.get('STRATALINT_NATIVE_LAKE_BIN') or shutil.which('lake')
        self.write('dep/lakefile.toml', """
name = "dep"
buildDir = "products"
[[lean_lib]]
name = "Dep"
srcDir = "sources"
""")
        self.write('dep/sources/Dep.lean', 'module\npublic def dep := 1\n')
        self.write('lakefile.lean', """import Lake
open Lake DSL
package fixture where
  buildDir := "compiled"
require dep from "dep"
lean_lib D5
lean_exe reportInspector where
  root := `Main
lean_exe inputDiscovery where
  root := `Discover
""")
        inspector = Path(__file__).resolve().parents[1]
        shutil.copyfile(inspector / 'ReportWorkspace.lean', self.root / 'ReportWorkspace.lean')
        production = (inspector / 'lakefile.lean').read_text()
        with (self.root / 'lakefile.lean').open('a') as config:
            config.write(production[production.index('lean_exe reportWorkspace where'):
                                    production.index('lean_exe inputDiscovery where')])
        self.reader = self.root / 'compiled/bin/reportWorkspace'
        self.write('D5.lean', 'module\npublic import Dep\npublic def x := dep\n')
        self.write('Main.lean', 'def main := IO.println "report"\n')
        self.write('Discover.lean', 'def main := IO.println "discover"\n')
        subprocess.run([self.lake, 'build', 'D5', 'reportWorkspace'], cwd=self.root, check=True,
                       stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        # Point the report runtime's PATH at a trap to catch accidental Lake invocations.
        tripwire = self.write('trap/lake', '#!/bin/sh\ntouch "$REPORT_LAKE_TRAP"\nexit 93\n')
        tripwire.chmod(0o755)
        self.env = dict(os.environ, PATH=str(tripwire.parent) + os.pathsep + os.environ['PATH'],
                        REPORT_LAKE_TRAP=str(self.root / 'lake-called'), LEAN=self.lean)

    def write(self, relative, text):
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding='utf-8')
        return path

    def open(self):
        return report_workspace.open_workspace(self.root, environment=self.env, workspace_dir=self.root, reader=self.reader)

    def test_prepared_layout_and_compiled_headers(self):
        reference = subprocess.check_output([self.lake, 'env', 'printenv', 'LEAN_PATH'],
                                            cwd=self.root, text=True).strip()
        expected_path = tuple(Path(p).resolve() for p in reference.split(os.pathsep))
        with self.open() as ws:
            self.assertEqual(ws.search_path, expected_path)
            self.assertEqual(ws.discovery, self.root / 'compiled/bin/inputDiscovery')
            self.assertEqual(ws.executable, self.root / 'compiled/bin/reportInspector')
            self.assertTrue(ws.module_sources.has_target('Main'))
            self.assertNotIn('Main', ws.module_sources)
            self.assertEqual(ws.module_sources['Main'], self.root / 'Main.lean')
            self.assertNotIn('Init', ws.module_sources)
            self.assertTrue(ws.source_for('Init').is_file())
            self.assertTrue(ws.olean_for('Init').is_file())
            self.assertEqual(ws.module_sources['Dep'], self.root / 'dep/sources/Dep.lean')
            self.assertEqual(ws.olean_for('Dep'), self.root / 'dep/products/lib/lean/Dep.olean')
            modern, ordered = ws.header_for('D5')
            self.assertTrue(modern)
            self.assertEqual(ordered[-1], ('Dep', True, False, False))
            self.assertEqual(ws.read_imports('D5', ws.source_for('D5')),
                             [row[0] for row in ordered])
            # A target-only module can be excluded as an import and required later.
            self.assertEqual(dict(ws.module_sources.scoped([('ReportWorkspace', False), ('Init', False)])),
                             {'ReportWorkspace': None, 'Init': None})
            requested = [('ReportWorkspace', True), ('D5', True), ('Dep', False)]
            scoped = dict(ws.module_sources.scoped(requested))
            self.assertEqual(scoped['ReportWorkspace'][0], self.root / 'ReportWorkspace.lean')
            self.assertEqual(scoped['D5'], (ws.source_for('D5'), [row[0] for row in ordered]))
            self.assertEqual(scoped['Dep'][0], self.root / 'dep/sources/Dep.lean')
            binary, text = ws.file_hashes([ws.olean_for('D5')], [ws.source_for('D5')])
            binary_paths = [ws.olean_for('D5'), ws.olean_for('Dep'), ws.olean_for('D5')]
            text_paths = [ws.source_for('Dep'), ws.source_for('D5'), ws.source_for('D5')]
            expected = ws.file_hashes(binary_paths, text_paths)
            parallel = ws.file_hashes(binary_paths * 23, text_paths * 23)
            self.assertEqual(parallel, (expected[0] * 23, expected[1] * 23))
            trace = json.loads(ws.olean_for('D5').with_suffix('.trace').read_text())
            platform, config = ws.compiler_config_for('D5', modern)
            self.assertIsNone(platform)
            self.assertEqual(config, [value for _, value in [trace['inputs'][2], *trace['inputs'][4:]]])
            self.assertEqual(binary, [trace['outputs']['o'][0].split('.')[0]])
            self.assertEqual(text, [dict(trace['inputs'])[str(ws.source_for('D5'))]])
            self.write('D5.lean', 'module\nimport Dep\npublic def x := 0\n')
            with self.assertRaisesRegex(ValueError, 'stale compiled imports: D5'):
                ws.read_imports('D5', ws.source_for('D5'))
            with self.assertRaisesRegex(ValueError, 'stale compiled imports: D5'):
                list(ws.module_sources.scoped(requested))
        self.assertFalse((self.root / 'lake-called').exists())

    def test_toml_root_with_options(self):
        self.write('toml/lakefile.toml', 'name = "configured"\n[leanOptions]\npp.unicode.fun = true\n')
        self.write('toml/lake-manifest.json', '{"version":"1.3.0","packages":[]}\n')
        with report_workspace.open_workspace(self.root, environment=self.env,
                                            workspace_dir=self.root / 'toml', reader=self.reader) as ws:
            self.assertTrue(ws.olean_for('Init').is_file())

    def test_changed_or_absent_configuration_cannot_rebuild(self):
        config = self.root / '.lake/config/0/lakefile.olean'
        old = config.read_bytes()
        with (self.root / 'lakefile.lean').open('a') as source:
            source.write('\n-- changed\n')
        with self.assertRaises(ValueError), self.open():
            self.fail('stale compiled configuration accepted')
        self.assertEqual(old, config.read_bytes())
        self.assertEqual((self.root / 'lakefile.lean').read_text().splitlines()[-1], '-- changed')
        source = self.root / 'lakefile.lean'
        source.write_text(source.read_text().removesuffix('\n-- changed\n'))
        config.unlink()
        with self.assertRaises(ValueError), self.open():
            self.fail('missing compiled configuration regenerated')
        self.assertFalse(config.exists())
        self.assertFalse((self.root / 'lake-called').exists())


if __name__ == '__main__':
    unittest.main()
