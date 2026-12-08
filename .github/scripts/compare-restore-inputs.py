"""Compare full and scoped restore outputs at the same physical project paths."""
import hashlib
import json
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

STANDALONE_DIRECTORY = Path(".github/standalone-projects")
STANDALONE_PROJECTS = tuple(STANDALONE_DIRECTORY / name / (name + ".csproj") for name in (
    "StrataLint.Engineering.Tests", "StrataLint.TestEvidence.Tests",
))


def restore(root, target):
    subprocess.run(["dotnet", "restore", str(target), "--locked-mode", "--disable-build-servers"], cwd=root, check=True)


def assets(root, directory):
    return {str(path.relative_to(root)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in sorted((root / directory).rglob("obj/project.assets.json"))}


def restore_assets(root, projects):
    restore(root, "tools/StrataLint.sln")
    solution = assets(root, "tools")
    if not projects or set(solution) != projects:
        raise RuntimeError("solution locked restore differs from the scoped project inventory")
    if assets(root, STANDALONE_DIRECTORY):
        raise RuntimeError("solution restore unexpectedly includes standalone projects")
    for project in STANDALONE_PROJECTS:
        restore(root, project)
    standalone = assets(root, STANDALONE_DIRECTORY)
    expected = {str(project.parent / "obj/project.assets.json") for project in STANDALONE_PROJECTS}
    if set(standalone) != expected or assets(root, "tools") != solution:
        raise RuntimeError("standalone locked restore differs from the declared project inventory or solution assets")
    return solution, standalone


def compare(root, scoped):
    with tarfile.open(scoped) as component:
        files = set(component.getnames())
        projects = {str(Path(name).parent / "obj/project.assets.json") for name in files if name.endswith(".csproj")}
        full = restore_assets(root, projects)
        shutil.rmtree(root / "tools")
        for project in STANDALONE_PROJECTS:
            shutil.rmtree(root / project.parent / "obj")
        component.extractall(root, filter="data")
    reduced = restore_assets(root, projects)
    if reduced != full:
        raise RuntimeError("scoped locked restore differs from the source solution or standalone projects")
    solution, standalone = full
    return {"sha": hashlib.sha256(scoped.read_bytes()).hexdigest(), "members": len(files),
            "assets": solution, "standalone_assets": standalone}


def main():
    source = Path.cwd()
    scoped = Path(sys.argv[1]).resolve()
    receipt = Path(sys.argv[2]).resolve()
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        for name in ("global.json", "Directory.Build.props", "Directory.Packages.props"):
            shutil.copyfile(source / name, root / name)
        # Compare to committed sources. A previous restore can leave generated objects in the runner's checkout.
        archive = root / "original.tar"
        subprocess.run(["git", "archive", "-o", archive, "HEAD", "tools", str(STANDALONE_DIRECTORY)], check=True)
        with tarfile.open(archive) as original:
            original.extractall(root, filter="data")
        result = compare(root, scoped)
    receipt.write_text(json.dumps(result, indent=2) + "\n")


if __name__ == "__main__":
    main()
