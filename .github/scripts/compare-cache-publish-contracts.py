"""Compare the cases executed before and after the fixture drivers leave the tools distribution."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile


def executed(command, root):
    completed = subprocess.run(command, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    print(completed.stdout, end="", flush=True)
    completed.check_returncode()
    names = sorted(re.findall(r"^(test_\w+) \(.*?\) \.\.\. ", completed.stdout, re.MULTILINE))
    if not names:
        raise ValueError("the suite did not report any test cases")
    return names


def transport_cases(command, root, *, original=False):
    listed = subprocess.check_output([*command, "--list"], cwd=root, text=True).splitlines()
    environment = os.environ.copy()
    with tempfile.TemporaryDirectory() as directory:
        if original:
            # The old cases invoke the installed Makefile without its new runtime selections.
            # Scope those variables to the two Make targets so direct shell tests keep their environment.
            selections = Path(directory) / "release-fixture.mk"
            selections.write_text("ifneq ($(filter lean-cache-to-github-without-mathlib lean-cache-from-github-without-mathlib,$(MAKECMDGOALS)),)\n"
                                  "LEAN_CACHE_PUBLISHER := bundle\nLEAN_COMPILER_CACHE := bundle\n"
                                  "TRURETURING_REG_CONFIG_DIR := $(RELEASE_FIXTURE_REG)\nendif\n")
            environment.update(MAKEFILES=str(selections), RELEASE_FIXTURE_REG=str(root / ".config/mise/conf.d"))
        run = subprocess.run([*command, "-v", "TransportTests"], cwd=root, capture_output=True, text=True, env=environment)
    output = run.stdout + run.stderr
    print(output, end="", flush=True)
    run.check_returncode()
    rows = re.findall(r"^(test_\w+) \(.*?\) \.\.\. (ok|skipped [^\n]+)$", output, re.MULTILINE)
    if sorted(listed) != sorted(name for name, _ in rows) or len(set(listed)) != len(listed):
        raise ValueError("release transport discovery differs from its executed and platform-skipped cases")
    return dict(rows)


def report_fixture(command, target):
    (target / "D5").mkdir(parents=True)
    (target / "D5/Child.lean").touch()
    (target / "Trureturing.lean").touch()
    (target / "lean-toolchain").touch()
    subprocess.run([*command, target], check=True, cwd=target.parent)
    return {path.relative_to(target): path.read_bytes() for path in target.rglob("*") if path.is_file()}


def compare(program, root):
    fixtures = root / "tools/tests/StrataLint.ScriptTests/Fixtures"
    workflow_fixtures = root / "tools/tests/StrataLint.WorkflowScript.Tests/Fixtures"
    suites = {
        "build-work": (fixtures / "build_work_contract.py", "BuildWorkContracts"),
        "material": (workflow_fixtures / "cache_material_contract.py", "CacheMaterialContracts"),
        "judge-producer": (fixtures / "judge_producer_contract.py", "JudgeProducerContracts"),
        "partition": (fixtures / "lean_input_contract.py", "PartitionTests"),
        "pr": (fixtures / "pr_cache_contract.py", "PrCacheContracts"),
        "snapshot": (fixtures / "cache_snapshot_contract.py", "SnapshotContracts"),
    }
    inline_suites = {
        "runner-diagnostics": (root / "tools/tests/StrataLint.ReportSupervisor.Tests/Fixtures/runner_diagnostics_contract.py", "RunnerDiagnosticsTests"),
        "build-lock": (root / "tools/tests/StrataLint.LeanCacheScript.Tests/Fixtures/lean_build_lock_contract.py", "LeanBuildLockTests"),
    }
    def run_inline(command, environment):
        result = subprocess.run(command, cwd=root, env=environment, capture_output=True, text=True)
        report = result.stdout + result.stderr
        print(report, flush=True)
        result.check_returncode()
        rows = re.findall(r"^(test_\w+) \(.*?\) \.\.\. (ok|skipped [^\n]+)$", report, re.MULTILINE)
        if not rows or len(dict(rows)) != len(rows):
            raise ValueError("expected unique native outcomes for every inline case")
        return dict(rows)
    before_inline = {}
    for name, (driver, group) in inline_suites.items():
        env = os.environ.copy()
        with tempfile.TemporaryDirectory() as directory:
            if name == "build-lock":
                profile = Path(directory)
                shutil.copy2(root / ".config/mise/conf.d/reg-interface.toml", profile)
                trusted = os.pathsep.join(filter(None, (env.get("MISE_TRUSTED_CONFIG_PATHS"), directory)))
                env.update(TRURETURING_REG_CONFIG_DIR=directory, MISE_TRUSTED_CONFIG_PATHS=trusted,
                           MISE_QUIET="1", MISE_LOG_LEVEL="error")
            before_inline[name] = run_inline([sys.executable, "-B", driver, "-v", group], env)
    release = fixtures / "lean_seed_contract.py"
    baseline = transport_cases([sys.executable, "-B", release], root, original=True)
    original = {}
    for name, (driver, group) in suites.items():
        original[name] = executed([sys.executable, "-B", driver, "-v", group], root)
    moved = [fixtures / "cache_fixture.py", fixtures / "cache_publication_contract.py", *(driver for driver, _ in suites.values())]
    moved.extend(driver for driver, _ in inline_suites.values())
    moved.extend(fixtures / path for path in (
        "lean_seed_contract.py", "lean_seed_transport.py", "lean_seed_transport_fake.py",
        "lean_release_legacy.py", "lean_release_verification.py", "lean_seed_support.py",
    ))
    with tempfile.TemporaryDirectory(dir=root) as directory:
        legacy = fixtures / "lean_seed_support.py"
        expected_inputs = report_fixture(
            [sys.executable, "-B", legacy, "prepare-release-report"], Path(directory) / "prior-inputs")
        parked = []
        try:
            for installed in moved:
                copy = Path(directory) / installed.name
                installed.rename(copy)
                parked.append((copy, installed))
            actual_inputs = report_fixture(
                [sys.executable, "-I", "-B", program, "prepare-release-report", "--repository", root, "--fixture"],
                Path(directory) / "packaged-inputs")
            if actual_inputs != expected_inputs:
                raise ValueError("multipart fixture report inputs differ from the original driver's files")
            for name in inline_suites:
                actual = run_inline([sys.executable, "-I", "-B", program, name, "--repository", root], os.environ.copy())
                if actual != before_inline[name]:
                    raise ValueError(f"{name} changed its native outcomes after installation")
                print(f"{name} verified {len(actual)} original case names with {sum(v != 'ok' for v in actual.values())} platform skips", flush=True)
            selected = transport_cases([sys.executable, "-I", "-B", program, "release", "--repository", root], root)
            if selected != baseline:
                raise ValueError("release transport outcomes differ after installing the independent contract")
            print(f"release verified {len(selected)} original case names with {sum(v != 'ok' for v in selected.values())} platform skips", flush=True)
            for name in suites:
                actual = executed([sys.executable, "-I", "-B", program, name, "--repository", root], root)
                if actual != original[name]:
                    raise ValueError(f"{name} executed different cases after packaging")
                print(f"{name} verified {len(actual)} original case names", flush=True)
        finally:
            for copy, installed in parked:
                copy.rename(installed)


if __name__ == "__main__":
    compare(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
