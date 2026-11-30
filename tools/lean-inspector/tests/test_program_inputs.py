"""Verify native report programs using real Lake traces and a separate workspace."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import build_inputs
import program_inputs
from report_trace import ReportTraces


class SparseProgramInputsTest(unittest.TestCase):
    def test_sparse_release_resolves_all_report_programs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for path in ('Reg', 'tools/lean-inspector-reg', 'tools/lean-inspector-interface'):
                package = root / path
                package.mkdir(parents=True)
                (package / 'lakefile.toml').write_text(f'name = "{package.name}"\ndefaultTargets = []\n')
            with patch.object(build_inputs, 'ROOT', root), patch.dict(os.environ, STRATALINT_LEAN_BUILD_TARGETS='[]'):
                programs = build_inputs.sparse_programs()
                self.assertEqual(programs['leanInspector/reportWorkspace'], 'ReportWorkspace')
                self.assertEqual(set(programs), set(build_inputs.TOOLS))
                with patch.dict(os.environ, STRATALINT_LEAN_BUILD_TARGETS='["leanInspector/unknown"]'):
                    with self.assertRaisesRegex(build_inputs.SparseFallback, 'leanInspector/unknown'):
                        build_inputs.sparse_programs()


class ProgramInputsTest(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix='lean-report-programs.')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.reg = self.root / 'tools/lean-inspector-reg'
        self.reg.mkdir(parents=True)
        self.sources = self.root / program_inputs.SOURCES
        self.sources.mkdir()
        self.bin = self.root / program_inputs.BUILD / 'bin'
        self.memo = self.root / program_inputs.MEMO
        inspector = Path(program_inputs.__file__).parent
        shutil.copyfile(inspector.parents[1] / 'lean-toolchain', self.root / 'lean-toolchain')
        shutil.copyfile(inspector / 'ReportWorkspace.lean', self.sources / 'ReportWorkspace.lean')
        config = (inspector / 'lakefile.lean').read_text()
        config = config[:config.index('-- Resolve Lake')]
        config = config.replace('require trureturing from "../.."\n', '')
        config = config.replace('require leanInspectorInterface from "../lean-inspector-interface"\n', '')
        self.config = self.sources / 'lakefile.lean'
        self.config.write_text(config)
        self.inspector = self.sources / 'Inspector.lean'
        self.inspector.write_text('module\nimport LeanInformationAudit.Leaf\npublic def main : IO Unit := IO.println value\n')
        self.leaf = self.sources / 'LeanInformationAudit/Leaf.lean'
        self.leaf.parent.mkdir()
        self.leaf.write_text('module\npublic def value := 7\n')
        discovery = self.sources / 'LeanInformationAudit/Contract/InputDiscovery.lean'
        discovery.parent.mkdir()
        discovery.write_text('module\nimport LeanInformationAudit.Leaf\npublic def main : IO Unit := pure ()\n')
        (self.reg / 'lakefile.toml').write_text(
            'name = "regInspector"\n[[require]]\nname = "leanInspector"\npath = "../lean-inspector"\n')
        self.lake = os.environ.get('STRATALINT_NATIVE_LAKE_BIN') or shutil.which('lake')
        self.build()

    def build(self, *args):
        result = subprocess.run([self.lake, '--log-level=error', '-d', str(self.reg),
                                 *(args or ('build', *(f'leanInspector/{name}' for name in program_inputs.PROGRAMS)))],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def workspace(self):
        return program_inputs.checked_workspace(self.root)

    def test_receiptless_programs_and_verification_after_copy(self):
        # A restored frame needs the executable and linker trace, compiler
        # exports, and the object traces connecting the two. C and object
        # payloads are build inputs and are unnecessary for a report read.
        ir = self.root / program_inputs.BUILD / 'ir'
        for path in ir.rglob('*'):
            if path.suffix in {'.c', '.export'}:
                path.unlink()
        for name in program_inputs.PROGRAMS:
            binary = self.bin / name
            copied = binary.with_suffix('.copy')
            shutil.copy2(binary, copied)
            copied.replace(binary)
        self.assertFalse(self.memo.exists())
        with self.workspace() as ws:
            self.assertEqual(ws.executable, self.bin / 'reportInspector')
            ws.verify_programs()
        self.assertFalse(self.memo.exists())
        for name in program_inputs.PROGRAMS:
            with self.subTest(name=name):
                binary = self.bin / name
                data = binary.read_bytes()
                st = binary.stat()
                with binary.open('r+b') as stream:
                    stream.seek(-1, os.SEEK_END)
                    stream.write(bytes([data[-1] ^ 1]))
                os.utime(binary, ns=(st.st_atime_ns, st.st_mtime_ns))
                with self.assertRaisesRegex(ValueError, 'program bytes differ.*make lean-report-prepare'):
                    with self.workspace():
                        self.fail('accepted altered program bytes')
                binary.write_bytes(data)

    def test_memo_does_not_hide_edited_sources_or_binaries(self):
        program_inputs.record_prepared(self.root)
        self.assertTrue(self.memo.is_file())
        with patch.object(ReportTraces, 'file_hash', side_effect=AssertionError('warm binary rehash')):
            with self.workspace():
                pass
            before = self.inspector.read_bytes()
            self.inspector.write_bytes(before + b'-- compatible producer change\n')
            with self.assertRaisesRegex(ValueError, 'stale compiler source: Inspector.*make lean-report-prepare'):
                with self.workspace():
                    self.fail('accepted stale Inspector')
        self.build()
        with self.workspace():
            pass

        executable = self.bin / 'reportInspector'
        program_inputs.record_prepared(self.root)
        timestamp = executable.stat()
        with executable.open('r+b') as stream:
            stream.seek(-1, os.SEEK_END)
            previous = stream.read(1)
            stream.seek(-1, os.SEEK_END)
            stream.write(bytes([previous[0] ^ 1]))
        os.utime(executable, ns=(timestamp.st_atime_ns, timestamp.st_mtime_ns))
        with self.assertRaisesRegex(ValueError, 'program bytes differ.*make lean-report-prepare'):
            with self.workspace():
                self.fail('accepted a changed executable with restored mtime')

    def test_changed_configuration_and_native_link_flags(self):
        marker = self.root / 'config-elaborated'
        with self.config.open('a') as config:
            config.write(f'\nrun_cmd IO.FS.writeFile "{marker}" "yes"\n')
        with self.assertRaisesRegex(ValueError, 'make lean-report-prepare'):
            with self.workspace():
                self.fail('accepted stale configuration')
        self.assertFalse(marker.exists())

        self.config.write_text(self.config.read_text().replace(
            'root := `Inspector\n', 'root := `Inspector\n  moreLinkArgs := #["-lm"]\n'))
        self.build('script', 'list')
        self.assertTrue(marker.exists())
        with self.assertRaisesRegex(ValueError, 'stale native link trace for Inspector.*make lean-report-prepare'):
            with self.workspace():
                self.fail('accepted stale link flags')
        self.build()
        with self.workspace():
            pass


if __name__ == '__main__':
    unittest.main()
