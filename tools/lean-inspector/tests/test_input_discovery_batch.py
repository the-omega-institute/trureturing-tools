"""Compare batch and per-module classifications on real, compiled input records."""
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from test_native_support import NativeDependencyTestSupport


class InputDiscoveryBatchContract:
    def test_native_real_batch_classifies_private_registration(self):
        self.write('D5/Typed.lean', 'module\npublic section\n'
                   'namespace LeanInformationAudit.Contract\nstructure Registration where\n'
                   '  value : Nat\nend LeanInformationAudit.Contract\n'
                   'private def witness : LeanInformationAudit.Contract.Registration := ⟨7⟩\n')
        self.prepare_report_modules('D5.A', 'D5.Typed')
        command = [str(self.root / '.lake/build/lean-inspector/producer/bin/inputDiscovery')]
        root = self.root / '.lake/build/lib/lean'
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            rows = [[name, str(root / (name.replace('.', '/') + '.olean')), str(work / (name + '.json'))]
                    for name in ('D5.A', 'D5.B', 'D5.Typed')]
            ledger = work / 'ledger'
            def run(args, success=True):
                result = subprocess.run(command + args, capture_output=True, text=True,
                                        env=dict(self.env, STRATALINT_INSPECTOR_MODULE_WORK=str(ledger)))
                self.assertEqual(result.returncode == 0, success, result.stderr)
            request = work / 'request.json'
            request.write_text(json.dumps(rows))
            run(['--batch', str(request)])
            self.assertEqual(len(ledger.read_text().splitlines()), len(rows))
            for module, olean, destination in rows:
                expected = Path(destination).read_bytes()
                projection = json.loads(expected)
                self.assertEqual(projection['schema'], 'stratalint-judge-input-projection-v1')
                self.assertEqual(projection['module'], module)
                if module == 'D5.Typed':
                    [row] = projection['inputs']
                    self.assertEqual((row['owner'], row['type']), (module, 'LeanInformationAudit.Contract.Registration'))
                    self.assertTrue(row['name'].startswith('_private.D5.Typed.'))
                    self.assertTrue(row['name'].endswith('.witness'))
                else:
                    self.assertEqual(projection['inputs'], [])
                run([module, olean, destination])
                self.assertEqual(Path(destination).read_bytes(), expected)
            request.write_text(json.dumps([rows[0], ['missing', str(work / 'absent.olean'), str(work / 'bad.json')]]))
            run(['--batch', str(request)], False)
            self.assertFalse((work / 'bad.json').exists())
            request.write_text(json.dumps(rows))
            run(['--batch', str(request)])
            self.assertFalse(list(work.glob('*.tmp')))


class BatchTests(InputDiscoveryBatchContract, NativeDependencyTestSupport, unittest.TestCase):
    pass


if __name__ == '__main__':
    unittest.main()
