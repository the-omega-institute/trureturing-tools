"""Install the candidate under test in the pinned consumer fixture."""

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys

candidate = Path(__file__).resolve().parents[2]
fixture = Path(sys.argv[1]).resolve()

subprocess.run([sys.executable, str(candidate / "package_release.py")], check=True)
source = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=candidate, text=True).strip()
archive = candidate / "build/trureturing-tools.tar.gz"
with archive.open("rb") as stream:
    digest = hashlib.file_digest(stream, "sha256").hexdigest()
# The offline CI fixture uses the consumer's paired-preview pin format.
pin = {"version": f"v0.0.0-pr.1.1.g{source[:12]}", "sha256": digest, "source_sha": source}
lock = fixture / "Meta/tools-release.json"
lock.write_text(json.dumps(pin, indent=2) + "\n")
profile = fixture / "Meta/admission-selftest"
shutil.copytree(candidate / ".github/admission-selftest", profile, dirs_exist_ok=True)
# Apply the FILEMAP changes that accompany this archive in the consumer.
filemap = fixture / "Meta/FILEMAP.toml"
lines = filemap.read_text().splitlines(keepends=True)
retired_contracts = {
    "tools/tests/StrataLint.LeanCacheScript.Tests/Fixtures/lean_build_lock_contract.py",
    "tools/tests/StrataLint.ReportSupervisor.Tests/Fixtures/runner_diagnostics_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/build_work_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_fixture.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_publication_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_snapshot_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/judge_producer_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_input_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_release_legacy.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_release_verification.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_transport.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_transport_fake.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/pr_cache_contract.py",
    "tools/tests/StrataLint.WorkflowScript.Tests/Fixtures/cache_material_contract.py",
}
lines = [line for line in lines if not any(f'pattern = "{path}"' in line for path in retired_contracts)]
# The entire Agent subtree is now supplied by its own pinned repository.
lines = [line for line in lines if 'pattern = "tools/scripts/agent/' not in line]
for retired in (
        "tools/ARCHITECTURE.md",
        "tools/StrataLint.Cli/Commands/Worktrees/**/*.cs",
        "tools/scripts/**/*.c",
        "tools/scripts/**/*.metal",
        "tools/scripts/**/*.txt",
        "tools/tests/StrataLint.HeaderScript.Tests/**/*.cs",
        "tools/tests/StrataLint.HeaderScript.Tests/**/*.csproj",
        "tools/tests/StrataLint.HeaderScript.Tests/**/*.json",
        "tools/tests/StrataLint.ScriptTests/Fixtures/contribution_queue_contract.py",
        "tools/Architecture/HARDCODE-LEDGER.md",
        "tools/TOWER.yaml",
        "tools/consumer/tests/*.py",
        "tools/lean-inspector/README.md",
        "tools/lean-inspector/tests/test_cached_roots.py",
        "tools/lean-inspector/tests/test_program_inputs.py",
        "tools/lean-inspector/tests/test_report_trace.py",
        "tools/lean-inspector/tests/test_report_workspace.py",
        "tools/scripts/lean-fork-contribute/tests/*.py",
        "tools/scripts/pr.sh",
        "tools/scripts/workflow/ci-entry-test.sh",
        "tools/scripts/workflow/ci-entry.sh",
        "tools/scripts/workflow/ci_required.py",
        "tools/scripts/workflow/test_ci_checks.py",
        "tools/scripts/workflow/test_ci_compute.py",
        "tools/scripts/workflow/playbook-workflows.sh",
        "tools/scripts/workflow/test_ci_contract.py",
        "tools/scripts/workflow/test_ci_detect.py",
        "tools/scripts/workflow/test_ci_required.py",
        "tools/scripts/worktree/lean-cache-ensure.sh",
        "tools/scripts/worktree/test_lean_cache_generation.py",
        "tools/scripts/worktree/test_lean_compile_layers.py",
        "tools/scripts/worktree/test_lean_generation_plan.py",
        "tools/scripts/worktree/test_lean_generation_seed.py",
        "tools/scripts/worktree/test_lean_module_cache.py",
        "tools/scripts/worktree/test_lean_module_remote.py",
        "tools/scripts/worktree/test_lean_module_shards.py",
        "tools/scripts/worktree/test_lean_release_volumes.py",
        "tools/scripts/worktree/test_restore_observations.py",
        "tools/tests/StrataLint.PrScript.Tests/**/*.cs",
        "tools/tests/StrataLint.PrScript.Tests/**/*.csproj",
        "tools/tests/StrataLint.PrScript.Tests/**/*.json",
):
    declarations = [line for line in lines if f'pattern = "{retired}"' in line]
    if len(declarations) > 1:
        raise ValueError(f"duplicate FILEMAP pattern in fixture: {retired}")
    if declarations:
        lines.remove(declarations[0])
owner, added = "tools/lean-inspector/scoped.py", "tools/lean-inspector/cached_roots.py"
declaration, = (line for line in lines if f'pattern = "{owner}"' in line)
required = declaration.replace(f'pattern = "{owner}"', f'pattern = "{added}"')
if required not in lines:
    index = next(i for i, line in enumerate(lines)
                 if line.startswith('  { pattern = "') and line.split('"', 2)[1] > added)
    lines.insert(index, required)
consumer_pattern = "tools/consumer/*.py"
consumer_rule, = (line for line in lines if f'pattern = "{consumer_pattern}"' in line)
pins = (
    "tools/consumer/compiled-dependencies/mise.toml",
    "tools/consumer/research-readouts/mise.toml",
)
for pin in pins:
    entry = consumer_rule.replace(consumer_pattern, pin).replace('"GitHub-Actions"', '"developer"')
    if entry not in lines:
        index = next(i for i, line in enumerate(lines)
                     if line.startswith('  { pattern = "') and line.split('"', 2)[1] > pin)
        lines.insert(index, entry)
# Register the independent contract component used by the installed xUnit project.
contract_pin = Path("Meta/cache-publish-contracts/mise.toml")
installed_pin = fixture / contract_pin
installed_pin.parent.mkdir(exist_ok=True)
installed_pin.write_bytes((candidate / ".github/consumer-fixture" / contract_pin).read_bytes())
contract_row = '  { pattern = "Meta/cache-publish-contracts/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["dotnet"], verified_by = ["dotnet-test"], artifact_id = "none", runtime_disposition = "committed-source" },\n'
if contract_row not in lines:
    at = next(i for i, line in enumerate(lines) if line.startswith('  { pattern = "') and line.split('"', 2)[1] > str(contract_pin))
    lines.insert(at, contract_row)
# The pinned consumer predates the independent Admission selftest. Install
# the two policy entries shipped with its host adoption.
for entry in (candidate / ".github/scripts/fixtures/admission-selftest-filemap.txt").read_text().splitlines(keepends=True):
    if entry not in lines:
        pattern = entry.split('"', 2)[1]
        index = next(i for i, line in enumerate(lines)
                     if line.startswith('  { pattern = "') and line.split('"', 2)[1] > pattern)
        lines.insert(index, entry)
filemap.write_text("".join(lines))
projects = fixture / "Meta/engineering-projects.json"
registry = json.loads(projects.read_bytes())
registry["projects"] = [entry for entry in registry["projects"]
                        if entry["path"] not in {
                            "tools/tests/StrataLint.PrScript.Tests/StrataLint.PrScript.Tests.csproj",
                            "tools/tests/StrataLint.HeaderScript.Tests/StrataLint.HeaderScript.Tests.csproj",
                        }]
projects.write_text(json.dumps(registry, indent=2, ensure_ascii=False) + "\n")
inputs = fixture / "lean-report-inputs.json"
scope = json.loads(inputs.read_bytes())
registered = scope["producer_scopes"]["lean-report"]["include"]
registered.remove({"pattern": "tools/scripts/worktree/lean-cache-ensure.sh", "optional": False})
inputs.write_text(json.dumps(scope, ensure_ascii=False) + "\n")
subprocess.run(["git", "add", "--", lock, filemap, installed_pin, projects, inputs, profile], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
