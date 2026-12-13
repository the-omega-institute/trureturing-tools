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
for retired in (
        "tools/ARCHITECTURE.md",
        "tools/scripts/**/*.c",
        "tools/scripts/**/*.metal",
        "tools/scripts/agent/await.sh",
        "tools/scripts/agent/bindonly-probe.sh",
        "tools/scripts/agent/clean-runlocal.sh",
        "tools/scripts/agent/collect_lane.sh",
        "tools/scripts/agent/gpu5040/README.md",
        "tools/scripts/agent/prime_slab_cpu.py",
        "tools/scripts/agent/prime_slab_search.py",
        "tools/scripts/agent/prime_slabs/CPU.md",
        "tools/scripts/agent/test_prime_slab_search.py",
        "tools/scripts/agent/test_xi_quantization.py",
        "tools/scripts/agent/xi_quantization.py",
        "tools/scripts/agent/germ_jet_certificate.py",
        "tools/Architecture/HARDCODE-LEDGER.md",
        "tools/consumer/tests/*.py",
        "tools/lean-inspector/README.md",
        "tools/lean-inspector/tests/test_cached_roots.py",
        "tools/lean-inspector/tests/test_program_inputs.py",
        "tools/lean-inspector/tests/test_report_trace.py",
        "tools/lean-inspector/tests/test_report_workspace.py",
        "tools/scripts/agent/integration-mirror-test.sh",
        "tools/scripts/agent/*/**/*.py",
        "tools/scripts/agent/contribution_queue.py",
        "tools/scripts/agent/gen-judge-surface-git-options.py",
        "tools/scripts/agent/oeis-prior-art.py",
        "tools/scripts/agent/research_readouts/README.md",
        "tools/scripts/agent/scan-template-check.py",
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
    "tools/consumer/oeis-conjecture-scan/mise.toml",
    "tools/consumer/research-readouts/mise.toml",
)
for pin in pins:
    entry = consumer_rule.replace(consumer_pattern, pin).replace('"GitHub-Actions"', '"developer"')
    if entry not in lines:
        index = next(i for i, line in enumerate(lines)
                     if line.startswith('  { pattern = "') and line.split('"', 2)[1] > pin)
        lines.insert(index, entry)
filemap.write_text("".join(lines))
projects = fixture / "Meta/engineering-projects.json"
registry = json.loads(projects.read_bytes())
registry["projects"] = [entry for entry in registry["projects"]
                        if entry["path"] != "tools/tests/StrataLint.PrScript.Tests/StrataLint.PrScript.Tests.csproj"]
projects.write_text(json.dumps(registry, indent=2, ensure_ascii=False) + "\n")
subprocess.run(["git", "add", "--", lock, filemap, projects], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
