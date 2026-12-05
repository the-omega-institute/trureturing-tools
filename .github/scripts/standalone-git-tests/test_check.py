"""Exercise contribution scope and Scribe reader selection."""
import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

ENTRY = Path(__file__).resolve().parents[3] / "tools/scripts/lean-fork-contribute/scripts/check.py"
SPEC = importlib.util.spec_from_file_location("fork_check", ENTRY)
fork_check = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fork_check)


class ScopeTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="fork scope ")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.git("init", "--quiet")
        self.write("D5/Old.lean", "theorem historical : True := .intro\n")
        self.write("Blueprint/D5/Old.scribe.cs", "fixture")
        self.git("add", ".")
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                 "commit", "--quiet", "-m", "baseline")
        self.base = self.git("rev-parse", "HEAD").strip()

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, text=True)

    def write(self, path, text):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)

    def test_committed_and_untracked_contributions_share_protected_base(self):
        self.write("D5/Old.lean", "theorem historical : True := .intro\ndef added := 1\n")
        self.git("add", "D5/Old.lean")
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                 "commit", "--quiet", "-m", "contribution")
        self.write("D5/New.lean", "def fresh := 2\n")
        self.write("Blueprint/D5/New.scribe.cs", "fixture")
        self.write("Reg/D5/New.lean", "import D5.New\n")
        self.write("scratch.txt", "unrelated")
        roots, paths = fork_check.select(self.root, self.base, [])
        self.assertEqual(roots, ["D5/New.lean", "D5/Old.lean", "Reg/D5/New.lean"])
        self.assertIn("Blueprint/D5/Old.scribe.cs", paths)
        self.assertNotIn("scratch.txt", paths)

    def test_explicit_unchanged_module_includes_its_registration(self):
        self.write("Reg/D5/Old.lean", "import D5.Old\n")
        roots, _ = fork_check.select(self.root, self.base, ["D5.Old"])
        self.assertEqual(roots, ["D5/Old.lean", "Reg/D5/Old.lean"])

    def test_registration_only_change_includes_mathematical_owner_and_scribe(self):
        self.write("Reg/D5/Old.lean", "import D5.Old\n")
        for modules in ([], ["Reg.D5.Old"]):
            roots, paths = fork_check.select(self.root, self.base, modules)
            self.assertEqual(roots, ["D5/Old.lean", "Reg/D5/Old.lean"])
            self.assertIn("Blueprint/D5/Old.scribe.cs", paths)

    def test_missing_scribe_and_deleted_lean_fail_before_build(self):
        self.write("D5/New.lean", "def fresh := 2\n")
        with self.assertRaisesRegex(ValueError, "missing Blueprint"):
            fork_check.select(self.root, self.base, [])
        (self.root / "D5/New.lean").unlink()
        (self.root / "D5/Old.lean").unlink()
        with self.assertRaisesRegex(ValueError, "missing/deleted"):
            fork_check.select(self.root, self.base, [])

    def test_empty_and_wildcard_targets_cannot_become_full_build(self):
        with self.assertRaisesRegex(ValueError, "no Lean targets"):
            fork_check.select(self.root, self.base, [])
        for invalid in ("", "D5", "Reg", "D5.*", "D5.Foo;other", "../D5.Foo"):
            with self.assertRaises(ValueError):
                fork_check.lean_path(invalid)


class ScribeReaderTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="fork scribe ")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.artifacts = self.root / "reader artifacts"
        self.manifest = self.root / "paths.nul"
        self.manifest.write_bytes(b"Blueprint/D5/Old.scribe.cs\0")
        self.dotnet = "dotnet"
        self.environment = {"SCRIBE_DOTNET": "/test/dotnet"}

    def read_inputs(self):
        return fork_check.read_scribe_inputs(self.root, self.dotnet, self.environment,
                                            self.manifest, self.artifacts)

    def test_unpinned_reader_builds_from_source_before_reading(self):
        dll = self.artifacts / "bin/StrataLint.Scribe/release/StrataLint.Scribe.dll"
        with mock.patch.object(fork_check, "run") as run:
            run.side_effect = [
                subprocess.CompletedProcess([], 0),
                subprocess.CompletedProcess([], 0, stdout="D5.Old\n"),
            ]
            self.assertEqual(self.read_inputs(), ["D5.Old"])
        self.assertEqual(run.call_args_list, [
            mock.call([self.dotnet, "build", "tools/StrataLint.Scribe/StrataLint.Scribe.csproj",
                       "--configuration", "Release", "--nologo", "--verbosity", "quiet",
                       "--artifacts-path", str(self.artifacts)], self.root, env=self.environment),
            mock.call([self.dotnet, str(dll), "lean-inputs", "--paths-from", str(self.manifest)],
                      self.root, env=self.environment, capture=True),
        ])

    def test_unpinned_reader_stops_on_build_failure(self):
        error = subprocess.CalledProcessError(1, [self.dotnet, "build"])
        with mock.patch.object(fork_check, "run", side_effect=error) as run:
            with self.assertRaises(subprocess.CalledProcessError):
                self.read_inputs()
        self.assertEqual(run.call_count, 1)
        self.assertEqual(run.call_args.args[0][:2], [self.dotnet, "build"])

    def test_pinned_reader_runs_without_a_local_build(self):
        component = self.root / "Meta/fork-scribe-inputs"
        component.mkdir(parents=True)
        (component / "mise.toml").touch()
        with mock.patch.object(fork_check, "run",
                               return_value=subprocess.CompletedProcess([], 0, stdout="D5.Old\n")) as run:
            self.assertEqual(self.read_inputs(), ["D5.Old"])
        run.assert_called_once_with(
            ["mise", "-C", str(component), "exec", "http:trureturing-scribe-lean-inputs",
             "--", "trureturing-scribe", "lean-inputs", "--paths-from", str(self.manifest)],
            self.root, env=self.environment, capture=True,
        )


class ForkAuditSelectionTests(ScribeReaderTests):
    def audit_pin(self):
        component = self.root / "Meta/fork-audit"
        component.mkdir(parents=True)
        pin = component / "mise.toml"
        pin.touch()
        self.addCleanup(pin.unlink, missing_ok=True)
        return pin

    def installed(self):
        return ["mise", "-C", str(self.root / "Meta/fork-audit"), "exec",
                "http:trureturing-scribe-fork-audit", "--", "trureturing-scribe-fork-audit"]

    def test_terminal_pin_owns_only_the_terminal_dispatch(self):
        pin = self.audit_pin()
        request = self.root / "request.json"
        self.artifacts.mkdir()
        with mock.patch.object(fork_check, "build_scribe") as build, mock.patch.object(fork_check, "run") as run:
            fork_check.run_fork_audit(self.root, self.dotnet, self.environment, self.artifacts, request)
            run.assert_called_once_with([*self.installed(), "fork-audit", str(request)],
                                        self.root, env=self.environment)
            build.assert_not_called()
            pin.unlink()
            run.reset_mock()
            dll = self.artifacts / "StrataLint.Scribe.dll"
            build.return_value = dll
            fork_check.run_fork_audit(self.root, self.dotnet, self.environment, self.artifacts, request)
            self.assertEqual((self.artifacts / "ScopedHost.cs").read_bytes(),
                             (ENTRY.parents[1] / "assets/ScopedHost.cs.template").read_bytes())
            self.assertIn("-p:ForkScopedHostSource=" + str(self.artifacts / "ScopedHost.cs"), build.call_args.args)
            run.assert_called_once_with([self.dotnet, str(dll), str(request)], self.root, env=self.environment)

    def test_terminal_failure_propagates_without_a_legacy_rebuild(self):
        self.audit_pin()
        error = subprocess.CalledProcessError(2, self.installed())
        with mock.patch.object(fork_check, "run", side_effect=error) as run, mock.patch.object(fork_check, "build_scribe") as build:
            with self.assertRaises(subprocess.CalledProcessError) as raised:
                fork_check.run_fork_audit(self.root, self.dotnet, self.environment, self.artifacts, self.root / "request.json")
            self.assertIs(raised.exception, error)
            run.assert_called_once()
            build.assert_not_called()

    def test_audit_package_can_read_inputs_when_its_dedicated_pin_is_absent(self):
        self.audit_pin()
        with mock.patch.object(fork_check, "run", return_value=subprocess.CompletedProcess([], 0, stdout="D5.Old\n")) as run:
            self.assertEqual(self.read_inputs(), ["D5.Old"])
            run.assert_called_once_with([*self.installed(), "lean-inputs", "--paths-from", str(self.manifest)],
                                        self.root, env=self.environment, capture=True)

    def test_separately_pinned_reader_takes_precedence(self):
        self.audit_pin()
        super().test_pinned_reader_runs_without_a_local_build()


if __name__ == "__main__":
    unittest.main()
