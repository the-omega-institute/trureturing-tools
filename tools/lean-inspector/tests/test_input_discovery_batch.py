"""Real olean equivalence test; set INPUT_DISCOVERY_COMMAND and INPUT_DISCOVERY_INPUTS."""
import json
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import unittest
from test_native_support import NativeDependencyTestSupport


class BatchTests(NativeDependencyTestSupport, unittest.TestCase):
    def test_real_modules(self):
        self.prepare_report_modules('D5.A', 'D5.B')
        command = [str(self.root / '.lake/build/lean-inspector/producer/bin/inputDiscovery')]
        root = self.root / '.lake/build/lib/lean'
        paths = sorted(root.rglob('*.olean'))
        self.assertTrue(paths)
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            rows = [[str(p.relative_to(root).with_suffix('')).replace('/', '.'), str(p),
                     str(work / f'{i}.json')] for i, p in enumerate(paths)]
            def run(args, success=True):
                result = subprocess.run(command + args, capture_output=True, text=True, env=dict(self.env, STRATALINT_INSPECTOR_MODULE_WORK=str(ledger)))
                self.assertEqual(result.returncode == 0, success, result.stderr)
            request = work / 'request.json'
            request.write_text(json.dumps(rows))
            ledger = work / 'ledger'
            os.environ['STRATALINT_INSPECTOR_MODULE_WORK'] = str(ledger)
            try:
                run(['--batch', str(request)])
                self.assertEqual(len(ledger.read_text().splitlines()), len(rows))
                for module, olean, destination in rows:
                    expected = Path(destination).read_bytes()
                    projection = json.loads(expected)
                    self.assertEqual(projection['schema'], 'stratalint-judge-input-projection-v1')
                    self.assertEqual(projection['module'], module)
                    self.assertIsInstance(projection['inputs'], list)
                    run([module, olean, destination])
                    self.assertEqual(Path(destination).read_bytes(), expected)
                bad = [rows[0], ['missing', str(work / 'absent.olean'), str(work / 'bad.json')]]
                request.write_text(json.dumps(bad))
                run(['--batch', str(request)], False)
                self.assertFalse((work / 'bad.json').exists())
                request.write_text(json.dumps(rows))
                run(['--batch', str(request)])
                self.assertFalse(list(work.glob('*.tmp')))
            finally:
                os.environ.pop('STRATALINT_INSPECTOR_MODULE_WORK', None)


if __name__ == '__main__':
    unittest.main()
