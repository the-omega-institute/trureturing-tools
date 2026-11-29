"""Real olean equivalence test; set INPUT_DISCOVERY_COMMAND and INPUT_DISCOVERY_INPUTS."""
import json
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import unittest


class BatchTests(unittest.TestCase):
    def test_real_modules(self):
        command = shlex.split(os.environ['INPUT_DISCOVERY_COMMAND'])
        root = Path(os.environ['INPUT_DISCOVERY_INPUTS'])
        paths = sorted(root.rglob('*.olean'))
        self.assertTrue(paths)
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            rows = [[str(p.relative_to(root).with_suffix('')).replace('/', '.'), str(p),
                     str(work / f'{i}.json')] for i, p in enumerate(paths)]
            def run(args, success=True):
                result = subprocess.run(command + args, capture_output=True, text=True)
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
