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
# The fixed consumer predates the four paper reader entries. Project the entries
# adopted in Trureturing 707936008771c381e7153ba49885daa8bb1ad332 onto this fixture.
filemap = fixture / "Meta/FILEMAP.toml"
lines = filemap.read_text().splitlines(keepends=True)
registered = '"tools/scripts/worktree/lean_cache.py"'
anchor, = [line for line in lines if registered in line]
readers = ["lean_artifact_inventory.py", "lean_compile_layers.py", "lean_generation_plan.py", "lean_module_cache.py"]
for name in readers:
    entry = anchor.replace(registered, f'"tools/scripts/worktree/{name}"')
    position = next(i for i, line in enumerate(lines)
                    if line.startswith('  { pattern = "tools/scripts/worktree/') and line > entry)
    lines.insert(position, entry)
filemap.write_text("".join(lines))
subprocess.run(["git", "add", "--", lock, filemap], cwd=fixture, check=True)
subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@invalid",
                "commit", "--allow-empty", "-qm", "Test the candidate release"], cwd=fixture, check=True)
subprocess.run([sys.executable, "-I", "-B", ".github/scripts/install-tools.py", "--archive",
                str(archive)], cwd=fixture, check=True)
