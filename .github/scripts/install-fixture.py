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
        "tools/consumer/tests/*.py",
        "tools/scripts/agent/section-context.sh",
        "tools/scripts/agent/headroom.sh",
        "tools/lean-inspector/tests/test_program_inputs.py",
        "tools/lean-inspector/tests/test_report_trace.py",
        "tools/lean-inspector/tests/test_report_workspace.py",
        "tools/scripts/agent/frozen-refresh.sh",
        "tools/scripts/agent/integration-mirror-test.sh",
        "tools/scripts/lean-fork-contribute/tests/*.py",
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
        "tools/scripts/worktree/test_lean_module_shards.py",
        "tools/scripts/worktree/test_lean_release_volumes.py",
        "tools/scripts/worktree/test_restore_observations.py",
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
# Install the profiles consumed by the fixture's public commands.
profiles = {
    Path("Meta/cache-publish-contracts/mise.toml"): '  { pattern = "Meta/cache-publish-contracts/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["dotnet"], verified_by = ["dotnet-test"], artifact_id = "none", runtime_disposition = "committed-source" },\n',
    Path("Meta/frozen-membership/mise.toml"): '  { pattern = "Meta/frozen-membership/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["automation", "developer"], verified_by = ["repository-policy"], artifact_id = "none", runtime_disposition = "committed-source" },\n',
    Path("Meta/frozen-refresh/mise.toml"): '  { pattern = "Meta/frozen-refresh/mise.toml", kind = "program", admission_plane = "judge", produced_by = "none", consumed_by = ["automation", "developer"], verified_by = ["repository-policy"], artifact_id = "none", runtime_disposition = "committed-source" },\n',
}
for pin_path, declaration in profiles.items():
    installed = fixture / pin_path
    installed.parent.mkdir(exist_ok=True)
    installed.write_bytes((candidate / ".github/consumer-fixture" / pin_path).read_bytes())
    if declaration not in lines:
        at = next(i for i, line in enumerate(lines)
                  if line.startswith('  { pattern = "') and line.split('"', 2)[1] > str(pin_path))
        lines.insert(at, declaration)

# The pinned fixture predates the issued Make recipe and uses the host's direct report driver.
makefile = fixture / "Makefile"
make_text = makefile.read_text()
previous = "frozen-refresh:\n\t@/bin/bash tools/scripts/agent/frozen-refresh.sh\n"
selected = ("frozen-refresh: export STRATALINT_SCOPED_REPORT_DRIVER := direct\n"
            "frozen-refresh:\n"
            '\t@MISE_ACTIVATE_AGGRESSIVE=1 mise -C Meta/frozen-refresh exec http:trureturing-frozen-refresh -- /usr/bin/env -C "$(CURDIR)" trureturing-frozen-refresh\n')
if make_text.count(previous) != 1:
    raise ValueError("missing frozen-refresh rule in the pinned fixture")
makefile.write_text(make_text.replace(previous, selected))
filemap.write_text("".join(lines))
subprocess.run(["git", "add", "--", lock, filemap, makefile, *profiles], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
