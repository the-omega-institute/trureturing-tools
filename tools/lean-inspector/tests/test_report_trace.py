"""Compare report inputs with Lean 4.35 exports from actual compiled modules."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import report_trace
from report_workspace import open_workspace


class ReportTracesTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        shutil.copyfile(Path(__file__).resolve().parents[3] / 'lean-toolchain', self.root / 'lean-toolchain')
        self.lake = os.environ.get('STRATALINT_NATIVE_LAKE_BIN') or shutil.which('lake')
        (self.root / 'lakefile.lean').write_text("""
import Lake
open Lake DSL
package fixture
lean_lib P
lean_lib LeanInformationAudit
script exports args do
  let result ← runBuild (cfg := {outLv := .error, verbosity := .quiet}) do
    let mut rows := #[]
    for name in args do
      let some mod := (← getWorkspace).findModule? name.toName | error name
      let exp ← (← mod.exportInfo.fetch).await
      rows := rows.push (name, #[exp.artsTrace.hash.hex, exp.metaArtsTrace.hash.hex,
        exp.allArtsTrace.hash.hex, exp.transTrace.hash.hex, exp.metaTransTrace.hash.hex,
        exp.allTransTrace.hash.hex, exp.legacyTransTrace.hash.hex])
    return Job.pure rows
  IO.println (Lean.toJson result).compress
  return 0
""")
        (self.root / 'P').mkdir()
        self.registry = report_trace.REGISTRY
        paths = {'P.Leaf': 'module\npublic section\nprivate def secret := 1\ndef value := secret\n',
                 'P.Middle': 'module\npublic import P.Leaf\npublic def claim := value\n',
                 'P.Consumer': 'module\nimport P.Middle\npublic def result := claim\n',
                 'P.Legacy': 'import P.Consumer\n',
                 self.registry: 'def registryVersion := 1\n'}
        for name, text in paths.items():
            source = self.root / (name.replace('.', '/') + '.lean')
            source.parent.mkdir(exist_ok=True)
            source.write_text(text)
        self.names = list(paths)
        self.utility = self.root / 'utility.json'
        self.utility.write_text('{"claims":[]}\n')
        self.format = self.root / 'format'
        self.format.write_text('format\n')
        self.archive = self.root / 'P.Consumer.zip'
        self.archive.write_bytes(b'report output')
        self.reference = self.reference_exports()

    def reference_exports(self):
        result = subprocess.check_output([self.lake, 'script', 'run', 'exports', *self.names],
                                         cwd=self.root, text=True)
        return dict(json.loads(result))

    def workspace(self):
        return open_workspace(self.root, workspace_dir=self.root)

    def test_legacy_and_modern_exports_and_report_inputs(self):
        with self.workspace() as ws:
            traces = report_trace.ReportTraces(self.root, ws)
            traces.prepare(self.names, files=[self.utility, self.format, self.archive])
            for name, expected in self.reference.items():
                exports = traces.exports[name]
                self.assertEqual([exports.arts['public'], exports.arts['meta'], exports.arts['all'],
                                  exports.trans['public'], exports.trans['meta'], exports.trans['all'],
                                  exports.trans['legacy']], expected)
            def document(claims=(), judged=False):
                return traces.document('P.Consumer', 'P/Consumer.lean', self.utility, self.format,
                                       claims, judged, traces.file_hash(self.archive))
            direct = document()
            self.assertNotEqual(direct['depHash'], document(['P.Middle'])['depHash'])
            checked = document(judged=True)
            self.assertNotEqual(direct['depHash'], checked['depHash'])
            Path(str(self.archive) + '.hash').write_text(checked['outputs'][:16])
            trace = Path(str(self.archive) + '.trace')
            trace.write_text(json.dumps(checked))
            self.assertTrue(traces.matches(self.archive, checked))
            self.assertFalse(traces.matches(self.archive, direct))
            trace.write_text(json.dumps(dict(checked, inputs=[], synthetic=True)))
            self.assertTrue(traces.matches(self.archive, checked))
            self.format.write_text('another format\n')
            self.assertFalse(traces.matches(self.archive, document(judged=True)))
            self.archive.write_bytes(b'truncated')
            self.assertFalse(traces.matches(self.archive, checked))
            traces.verify_current()
            self.source().write_text(self.source().read_text().replace('1', '2'))
            with self.assertRaisesRegex(ValueError, 'changed during report'):
                traces.verify_current()
        self.assertNotEqual(self.reference_exports()['P.Consumer'][-1], self.reference['P.Consumer'][-1])

    def source(self):
        return self.root / 'P/Leaf.lean'

    def test_synthetic_compiler_source_and_output_verification(self):
        with self.workspace() as ws:
            for name in self.names:
                path = ws.olean_for(name).with_suffix('.trace')
                doc = report_trace.read_metadata(path)
                path.write_text(json.dumps(dict(doc, inputs=[], log=[], synthetic=True)))
            report_trace.ReportTraces(self.root, ws).prepare(self.names)
            old = self.source().read_bytes()
            self.source().write_bytes(old + b'-- stale\n')
            with self.assertRaisesRegex(ValueError, 'compiler input hash.*P.Leaf'):
                report_trace.ReportTraces(self.root, ws).prepare(['P.Consumer'])
            self.source().write_bytes(old)
            private = ws.olean_for('P.Leaf').with_suffix('.olean.private')
            with private.open('ab') as out:
                out.write(b'tampered')
            with self.assertRaisesRegex(ValueError, 'compiler artifact differs'):
                report_trace.ReportTraces(self.root, ws).prepare(['P.Consumer'])


if __name__ == '__main__':
    unittest.main()
