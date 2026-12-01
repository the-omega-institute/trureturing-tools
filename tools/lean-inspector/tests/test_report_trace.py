"""Compare report inputs with Lean 4.35 exports from actual compiled modules."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import report_trace
from projection_cache import prepare_projections
import report_workspace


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
        inspector = Path(report_workspace.__file__).parent
        shutil.copyfile(inspector / 'ReportWorkspace.lean', self.root / 'ReportWorkspace.lean')
        production = (inspector / 'lakefile.lean').read_text()
        with (self.root / 'lakefile.lean').open('a') as config:
            config.write(production[production.index('lean_exe reportWorkspace where'):
                                    production.index('lean_exe inputDiscovery where')])
        subprocess.run([self.lake, 'build', 'reportWorkspace'], cwd=self.root, check=True, stdout=subprocess.PIPE)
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
        return report_workspace.open_workspace(self.root, workspace_dir=self.root,
                                               reader=self.root / '.lake/build/bin/reportWorkspace')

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

    def test_projection_receipts_bind_classifier_compiler_and_output(self):
        runner = self.root / 'classify'
        runner.write_text("""#!/usr/bin/env python3
import json, pathlib, sys
assert sys.argv[1] == '--batch'
for name, _, destination in json.loads(pathlib.Path(sys.argv[2]).read_bytes()):
    record = dict(type='LeanInformationAudit.Contract.Registration', owner=name, name='field')
    pathlib.Path(destination).write_text(json.dumps(dict(module=name,
        schema='stratalint-judge-input-projection-v1', inputs=[record] if name == 'P.Consumer' else [])))
""")
        runner.chmod(0o755)
        with self.workspace() as ws:
            ws.discovery = runner
            traces = report_trace.ReportTraces(self.root, ws)
            names = ['P.Leaf', 'P.Consumer']
            modules = [SimpleNamespace(name=n, judged=False) for n in names]
            traces.prepare(names)
            def run():
                with tempfile.TemporaryDirectory(dir=self.root) as scratch:
                    return prepare_projections(self.root, ws, modules, traces, Path(scratch), os.environ)
            self.assertEqual(run(), names)
            self.assertEqual([m.judged for m in modules], [False, True])
            self.assertEqual(run(), [])
            live = self.root / '.lake/build/lean-inspector/judge-inputs/P.Consumer.json'
            projection = json.loads(live.read_bytes())
            live.write_text(json.dumps(dict(projection, inputs=[])))
            self.assertEqual(run(), ['P.Consumer'])
            self.assertTrue(modules[1].judged)
            # Clearing all live classifications leaves only the evidence
            # delivered by a SHA-verified report shard.
            auth = live.parent.parent / 'report-candidates'
            auth.mkdir()
            for module in modules:
                row = live.with_name(module.name + '.json')
                receipt_path = row.with_suffix('.projection-receipt.json')
                receipt = json.loads(receipt_path.read_text())
                receipt.pop('projection_sha256')
                receipt['projection'] = json.loads(row.read_bytes())
                (auth / (module.name + '.classification.json')).write_text(json.dumps(receipt))
                receipt_path.unlink()
                row.unlink()
            self.assertEqual(run(), [])
            self.assertTrue(modules[1].judged)
            with runner.open('a') as source:
                source.write('\n# rebuilt\n')
            self.assertEqual(run(), names)
            self.assertEqual(run(), [])

    def test_synthetic_compiler_source_and_output_verification(self):
        with self.workspace() as ws:
            for i, name in enumerate(self.names):
                path = ws.olean_for(name).with_suffix('.trace')
                doc = report_trace.read_metadata(path)
                if i < 2:
                    doc = {field: doc[field] for field in ('depHash', 'outputs', 'schemaVersion')}
                    if i == 1:
                        doc['log'] = [dict(level='warning', message='unused variable')]
                else:
                    doc = dict(doc, inputs=[], synthetic=True)
                path.write_text(json.dumps(doc))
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
