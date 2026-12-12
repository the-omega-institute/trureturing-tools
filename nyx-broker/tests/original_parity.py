#!/usr/bin/env python3
"""Run the original broker contracts against the native entry point and a fake transport."""

import argparse
import hashlib
import importlib.util
import os
from pathlib import Path
import subprocess
import sys
import unittest
from types import SimpleNamespace
from unittest.mock import patch

SOURCE_SHA256 = {
    "nyx.py": "2202d49aabf4df58dfb3149d700207a780c73eaa590d2b69b3ea9826a98e2258",
    "test_nyx.py": "ba9d5097e48eaa41dde3c005b2929d6a5b8aaad400be7bc3f23ad848e0e84929",
}
SUFFIXES = ("", ".request.json", ".stream", ".stderr", ".status.json")


def load_original(root):
    for name, expected in SOURCE_SHA256.items():
        if hashlib.sha256((root / name).read_bytes()).hexdigest() != expected:
            raise ValueError(f"{name} differs from the pinned Tools #226 release")
    spec = importlib.util.spec_from_file_location("original_nyx_contracts", root / "test_nyx.py")
    original = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(original)
    return original


def native_run(binary, source, command, **kwargs):
    if command[:2] != [sys.executable, str(source)]:
        raise AssertionError("unexpected subprocess entry in the pinned contract")
    # Every original case installs its own fake NYX_CLI (or an intentionally absent one).
    return subprocess.run([str(binary), *command[2:]], **kwargs)


def differential_suite(original, redirect):
    class Differential(original.NyxContracts):
        def compare(self, *arguments, env=None):
            def capture(native):
                binding = SimpleNamespace(run=redirect if native else subprocess.run)
                with patch.object(original, "subprocess", binding):
                    completed = self.run_nyx(*arguments, env=env, cwd=self.work)
                artifacts = {
                    suffix: Path(str(self.out) + suffix).read_bytes()
                    for suffix in SUFFIXES
                    if Path(str(self.out) + suffix).exists()
                }
                observed = (completed.returncode, completed.stdout, completed.stderr, artifacts, self.calls())
                for name in ("calls.jsonl", "request.seen"):
                    (self.fake / name).unlink(missing_ok=True)
                for suffix in SUFFIXES:
                    Path(str(self.out) + suffix).unlink(missing_ok=True)
                return observed

            self.assertEqual(capture(False), capture(True))

        def test_relative_ask_artifacts_and_carrier_invocation(self):
            self.set_attempt(1, original.sse(original.chunk("partial")), rc=1, stderr="disconnected\n")
            self.set_attempt(2, original.GOOD_STREAM, stderr="kept on final attempt\n")
            self.compare("ask", "./brief.md", "./answer.txt", env={"NYX_RECONNECT_ATTEMPTS": "+٠_١"})

        def test_pools_output_and_tie(self):
            self.set_listing(original.listing(("one", True, 2**70), ("two", True, 2**70), ("idle", False, 0)))
            self.compare("pools")

        def test_failed_ask_artifacts_and_footer(self):
            error = {"message": "worker busy", "code": {"type": "queue", "fallback": [None, False]}}
            self.set_stream(original.sse({"error": error}), stderr="carrier stderr\n")
            self.compare("ask", self.brief, self.out)

        def test_empty_complete_answer_has_a_file(self):
            self.set_stream(original.sse(original.chunk(finish="stop", oracle=original.ORACLE), "[DONE]"))
            self.compare("ask", self.brief, self.out)

    suite = unittest.TestSuite()
    for name in unittest.defaultTestLoader.getTestCaseNames(Differential):
        if name not in unittest.defaultTestLoader.getTestCaseNames(original.NyxContracts):
            suite.addTest(Differential(name))
    return suite


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--original-dir", type=Path, default=(
        Path(__file__).resolve().parents[2] / "tools/scripts/agent/nyx"
    ))
    args = parser.parse_args()
    original = load_original(args.original_dir.resolve())
    binary = args.binary.resolve(strict=True)

    def redirect(command, **kwargs):
        return native_run(binary, original.NYX, command, **kwargs)

    suite = unittest.defaultTestLoader.loadTestsFromTestCase(original.NyxContracts)
    if suite.countTestCases() != 26:
        raise AssertionError("expected 26 pinned executable contracts")
    runner = unittest.TextTestRunner(verbosity=2)
    test_environment = {"PATH": os.defpath}
    if "TMPDIR" in os.environ:
        test_environment["TMPDIR"] = os.environ["TMPDIR"]
    test_environment["PATH"] = os.pathsep.join((str(Path(sys.executable).parent), os.defpath))
    with patch.dict(os.environ, test_environment, clear=True):
        with patch.object(original, "subprocess", SimpleNamespace(run=redirect)):
            native = runner.run(suite)
        differential = runner.run(differential_suite(original, redirect))
    return 0 if native.wasSuccessful() and differential.wasSuccessful() else 1


if __name__ == "__main__":
    raise SystemExit(main())
