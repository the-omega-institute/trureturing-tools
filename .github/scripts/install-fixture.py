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
        "tools/consumer/tests/*.py",
        "tools/lean-inspector/README.md",
        "tools/lean-inspector/tests/test_program_inputs.py",
        "tools/lean-inspector/tests/test_report_trace.py",
        "tools/lean-inspector/tests/test_report_workspace.py",
        "tools/scripts/agent/contribution_queue.py",
        "tools/scripts/agent/integration-mirror-test.sh",
        "tools/scripts/agent/selfaudit.sh",
        "tools/scripts/lean-fork-contribute/tests/*.py",
        "tools/scripts/workflow/ci-entry-test.sh",
        "tools/scripts/workflow/ci-entry.sh",
        "tools/scripts/workflow/ci_required.py",
        "tools/scripts/workflow/scribe-content-checks.sh",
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
        "tools/scripts/worktree/warm-donor.sh",
        "tools/tests/StrataLint.ScriptTests/Fixtures/contribution_queue_contract.py",
):
    declarations = [line for line in lines if f'pattern = "{retired}"' in line]
    if len(declarations) > 1:
        raise ValueError(f"duplicate FILEMAP pattern in fixture: {retired}")
    if declarations:
        lines.remove(declarations[0])
for owner, added in (
        ("tools/lean-inspector/scoped.py", "tools/lean-inspector/cached_roots.py"),
        ("tools/lean-inspector/tests/test_streaming.py", "tools/lean-inspector/tests/test_cached_roots.py")):
    declaration, = (line for line in lines if f'pattern = "{owner}"' in line)
    required = declaration.replace(f'pattern = "{owner}"', f'pattern = "{added}"')
    if required not in lines:
        index = next(i for i, line in enumerate(lines)
                     if line.startswith('  { pattern = "') and line.split('"', 2)[1] > added)
        lines.insert(index, required)
# Install the independently pinned programs used by the frozen fixture.
component_profiles = (
    ("Meta/cache-publish-contracts/mise.toml", "dotnet", "dotnet-test"),
    ("Meta/contribution-queue/mise.toml", "developer", "repository-policy"),
    ("Meta/contribution-queue/source/mise.toml", "developer", "repository-policy"),
    ("Meta/contribution-queue-contract/mise.toml", "dotnet", "dotnet-test"),
)
for name, consumer, verifier in component_profiles:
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
# Project the two standalone test owners into this frozen consumer.
solution_profile = Path("Meta/admission-solution-projects/mise.toml")
solution_pin = fixture / solution_profile
solution_pin.parent.mkdir(exist_ok=True, parents=True)
solution_pin.write_bytes((candidate / ".github/consumer-fixture" / solution_profile).read_bytes())
for project in ("StrataLint.Engineering.Tests", "StrataLint.TestEvidence.Tests"):
    for suffix in ("*.cs", "*.csproj", "*.json"):
        pattern = f"tools/tests/{project}/{suffix}"
        line, = [row for row in lines if f'pattern = "{pattern}"' in row]
        lines.remove(line)
profile_row = ('  { pattern = "Meta/admission-solution-projects/mise.toml", kind = "program", '
               'admission_plane = "judge", produced_by = "none", consumed_by = ["dotnet"], '
               'verified_by = ["dotnet-test"], artifact_id = "none", runtime_disposition = "committed-source" },\n')
at = next(i for i, row in enumerate(lines) if row.startswith('  { pattern = "') and row.split('"', 2)[1] > str(solution_profile))
lines.insert(at, profile_row)
donor = Path("Meta/warm-donor/mise.toml")
donor_rows = [line for line in lines if f'pattern = "{donor}"' in line]
if len(donor_rows) > 1:
    raise ValueError(f"duplicate FILEMAP pattern in fixture: {donor}")
if not donor_rows:
    index = next(i for i, line in enumerate(lines)
                 if line.startswith('  { pattern = "') and line.split('"', 2)[1] > str(donor))
    lines.insert(index, '  { pattern = "Meta/warm-donor/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["automation", "developer"], verified_by = ["repository-policy"], artifact_id = "none", runtime_disposition = "committed-source" },\n')
filemap.write_text("".join(lines))
engineering = fixture / "Meta/engineering-projects.json"
declarations = json.loads(engineering.read_bytes())
external = []
for name in ("StrataLint.Engineering.Tests", "StrataLint.TestEvidence.Tests"):
    logical = f"tools/tests/{name}/{name}.csproj"
    row, = (project for project in declarations["projects"] if project["path"] == logical)
    assert row["role"] == "owned-test" and row["assembly"] == name
    declarations["projects"].remove(row)
    declarations["historical_projects"].append(row)
    external.append({key: row[key] for key in ("path", "assembly", "test_partition", "owner")})
assert not declarations.get("external_owned_tests")
declarations["external_owned_tests"] = external
engineering.write_text(json.dumps(declarations, indent=2, ensure_ascii=False) + "\n")
(fixture / donor).parent.mkdir(parents=True, exist_ok=True)
(fixture / donor).write_bytes((candidate / donor).read_bytes())
makefile = fixture / "Makefile"
make = makefile.read_text()
old = "\t@/bin/bash tools/scripts/worktree/warm-donor.sh\n"
released = ('\t@MISE_ACTIVATE_AGGRESSIVE=1 mise -C Meta/warm-donor exec http:trureturing-lean-warm-donor'
            ' -- /usr/bin/env -C "$(CURDIR)" trureturing-lean-warm-donor --repository "$(CURDIR)"\n')
if old in make:
    if make.count(old) != 1 or "warm-donor: require-full-build\n" + old not in make:
        raise ValueError("ambiguous consumer warm-donor recipe")
    dependencies, = (line for line in make.splitlines(keepends=True)
                     if line.startswith("$(filter-out ") and line.endswith(",$(TOOLS_TARGETS)): | install-tools\n"))
    if "warm-donor" not in dependencies.split():
        make = make.replace(dependencies, dependencies.replace(",$(TOOLS_TARGETS))", " warm-donor,$(TOOLS_TARGETS))"))
    makefile.write_text(make.replace(old, released))
elif "warm-donor: require-full-build\n" + released not in make:
    raise ValueError("unrecognized consumer warm-donor recipe")
subprocess.run(["git", "add", "--", lock, filemap, donor, makefile, solution_pin, engineering, *(row[0] for row in component_profiles)], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
