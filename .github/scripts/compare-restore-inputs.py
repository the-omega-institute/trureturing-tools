"""Compare full and scoped restore outputs at the same physical project paths."""
import hashlib
import json
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

source = Path.cwd()
scoped = Path(sys.argv[1]).resolve()
receipt = Path(sys.argv[2]).resolve()


def restore(root):
    subprocess.run(["dotnet", "restore", "tools/StrataLint.sln", "--locked-mode", "--disable-build-servers"], cwd=root, check=True)
    return {str(path.relative_to(root)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in sorted((root / "tools").rglob("obj/project.assets.json"))}


with tempfile.TemporaryDirectory() as folder:
    root = Path(folder)
    for name in ("global.json", "Directory.Build.props", "Directory.Packages.props"):
        shutil.copyfile(source / name, root / name)
    # Compare to committed sources. A previous restore can leave generated objects in the runner's checkout.
    archive = root / "original.tar"
    subprocess.run(["git", "archive", "-o", archive, "HEAD", "tools"], check=True)
    with tarfile.open(archive) as original:
        original.extractall(root, filter="data")
    full = restore(root)
    shutil.rmtree(root / "tools")
    with tarfile.open(scoped) as component:
        files = set(component.getnames())
        component.extractall(root, filter="data")
    reduced = restore(root)
    projects = {str(Path(name).parent / "obj/project.assets.json") for name in files if name.endswith(".csproj")}
    if not projects or set(full) != projects or reduced != full:
        raise RuntimeError("scoped locked restore differs from the source solution")
    receipt.write_text(json.dumps({"sha": hashlib.sha256(scoped.read_bytes()).hexdigest(), "members": len(files), "assets": full}, indent=2)+"\n")
