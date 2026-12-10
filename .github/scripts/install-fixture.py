"""Install the candidate under test in the pinned consumer fixture."""

import hashlib
import json
from pathlib import Path
import subprocess
import sys

candidate = Path(__file__).resolve().parents[2]
fixture = Path(sys.argv[1]).resolve()

subprocess.run([sys.executable, str(candidate / "package_release.py")], check=True)
source = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=candidate, text=True).strip()
archive = candidate / "build/trureturing-tools.tar.gz"
with archive.open("rb") as stream:
    digest = hashlib.file_digest(stream, "sha256").hexdigest()
pin = {"version": f"v0.0.0-ci.g{source}", "sha256": digest}
lock = fixture / "Meta/tools-release.json"
lock.write_text(json.dumps(pin, indent=2) + "\n")
# Apply the FILEMAP changes that accompany this archive in the consumer.
filemap = fixture / "Meta/FILEMAP.toml"
lines = filemap.read_text().splitlines(keepends=True)
retired_contracts = {
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_fixture.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_publication_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/cache_snapshot_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/lean_input_contract.py",
    "tools/tests/StrataLint.ScriptTests/Fixtures/pr_cache_contract.py",
}
lines = [line for line in lines if not any(f'pattern = "{path}"' in line for path in retired_contracts)]
for retired in (
        "tools/tests/StrataLint.ReportSupervisor.Tests/Fixtures/runner_diagnostics_contract.py",
        "tools/tests/StrataLint.LeanCacheScript.Tests/Fixtures/lean_build_lock_contract.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_contract.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_transport.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_transport_fake.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/lean_release_legacy.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/lean_release_verification.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/build_work_contract.py",
        "tools/tests/StrataLint.WorkflowScript.Tests/Fixtures/cache_material_contract.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/judge_producer_contract.py",
        "tools/ARCHITECTURE.md",
        "tools/Architecture/HARDCODE-LEDGER.md",
        "tools/consumer/tests/*.py",
        "tools/lean-inspector/README.md",
        "tools/lean-inspector/tests/test_cached_roots.py",
        "tools/lean-inspector/tests/test_program_inputs.py",
        "tools/lean-inspector/tests/test_report_trace.py",
        "tools/lean-inspector/tests/test_report_workspace.py",
        "tools/scripts/agent/contribution_queue.py",
        "tools/scripts/agent/integration-mirror-test.sh",
        "tools/scripts/agent/research_readouts/README.md",
        "tools/scripts/lean-fork-contribute/tests/*.py",
        "tools/scripts/pr.sh",
        "tools/scripts/workflow/ci-entry-test.sh",
        "tools/scripts/workflow/ci-entry.sh",
        "tools/scripts/workflow/ci_required.py",
        "tools/scripts/workflow/test_ci_checks.py",
        "tools/scripts/workflow/test_ci_compute.py",
        "tools/scripts/workflow/test_ci_contract.py",
        "tools/scripts/workflow/test_ci_detect.py",
        "tools/scripts/workflow/test_ci_required.py",
        "tools/scripts/worktree/lean_ci_cache_scope.py",
        "tools/scripts/worktree/test_lean_cache_generation.py",
        "tools/scripts/worktree/test_lean_compile_layers.py",
        "tools/scripts/worktree/test_lean_generation_plan.py",
        "tools/scripts/worktree/test_lean_generation_seed.py",
        "tools/scripts/worktree/test_lean_module_cache.py",
        "tools/scripts/worktree/test_lean_module_remote.py",
        "tools/scripts/worktree/test_lean_module_shards.py",
        "tools/scripts/worktree/test_lean_release_volumes.py",
        "tools/scripts/worktree/test_restore_observations.py",
        "tools/tests/StrataLint.ScriptTests/Fixtures/contribution_queue_contract.py",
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
# Register the independent contract component used by the installed xUnit project.
contract_pin = Path("Meta/cache-publish-contracts/mise.toml")
installed_pin = fixture / contract_pin
installed_pin.parent.mkdir(exist_ok=True)
installed_pin.write_bytes((candidate / ".github/consumer-fixture" / contract_pin).read_bytes())
contract_row = '  { pattern = "Meta/cache-publish-contracts/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["dotnet"], verified_by = ["dotnet-test"], artifact_id = "none", runtime_disposition = "committed-source" },\n'
if contract_row not in lines:
    at = next(i for i, line in enumerate(lines) if line.startswith('  { pattern = "') and line.split('"', 2)[1] > str(contract_pin))
    lines.insert(at, contract_row)
# The frozen host predates the installed queue and its managed test profile.
queue_profiles = (
    ("Meta/contribution-queue/mise.toml", "developer", "repository-policy"),
    ("Meta/contribution-queue/source/mise.toml", "developer", "repository-policy"),
    ("Meta/contribution-queue-contract/mise.toml", "dotnet", "dotnet-test"),
)
for name, consumer, verifier in queue_profiles:
    target = fixture / name
    target.parent.mkdir(exist_ok=True, parents=True)
    target.write_bytes((candidate / ".github/consumer-fixture" / name).read_bytes())
    declaration = (f'  {{ pattern = "{name}", kind = "program", admission_plane = "judge", '
                   f'produced_by = "none", consumed_by = ["{consumer}"], verified_by = ["{verifier}"], '
                   'artifact_id = "none", runtime_disposition = "committed-source" },\n')
    if declaration not in lines:
        at = next(i for i, row in enumerate(lines)
                  if row.startswith('  { pattern = "') and row.split('"', 2)[1] > name)
        lines.insert(at, declaration)
filemap.write_text("".join(lines))
projects = fixture / "Meta/engineering-projects.json"
registry = json.loads(projects.read_bytes())
registry["projects"] = [entry for entry in registry["projects"]
                        if entry["path"] != "tools/tests/StrataLint.PrScript.Tests/StrataLint.PrScript.Tests.csproj"]
projects.write_text(json.dumps(registry, indent=2, ensure_ascii=False) + "\n")
subprocess.run(["git", "add", "--", lock, filemap, installed_pin, *(row[0] for row in queue_profiles), projects], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
