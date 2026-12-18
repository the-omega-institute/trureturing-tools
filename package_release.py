"""Build the tools release asset from a Git revision."""

import argparse
import gzip
import hashlib
import io
import os
from pathlib import Path, PurePosixPath
import re
import subprocess
import tarfile
import tempfile


ROOT = Path(__file__).resolve().parent
ASSET = "trureturing-tools.tar.gz"


def git(*args, stdin=None):
    return subprocess.check_output(["git", *args], cwd=ROOT, input=stdin)


RESTORE_ASSET = "stratalint-restore-inputs.tar.gz"
SOLUTION = "tools/StrataLint.sln"
SOLUTION_FOLDER = "2150E333-8FDC-42A3-9474-1A3956D46DE8"


def restore_members(members):
    solution = git("cat-file", "blob", members[SOLUTION][1]).decode("utf-8-sig")
    selected = {"tools/LICENSE", SOLUTION}
    projects = set()
    for line in solution.splitlines():
        if not line.startswith("Project("):
            continue
        row = re.fullmatch(r'Project\("\{([0-9A-Fa-f-]+)\}"\) = "[^"]+", "([^"]+)", "\{[0-9A-Fa-f-]+\}"', line)
        if row is None:
            raise ValueError(f"invalid solution project: {line}")
        if row[1].upper() == SOLUTION_FOLDER:
            continue
        relative = row[2].replace(chr(92), "/")
        path = PurePosixPath(relative)
        if path.is_absolute() or path.as_posix() != relative or ".." in path.parts or path.suffix != ".csproj":
            raise ValueError(f"unsupported restore project: {relative}")
        project = PurePosixPath("tools") / path
        if project in projects:
            raise ValueError(f"duplicate restore project: {relative}")
        projects.add(project)
        selected.add(str(project))
        selected.add(str(project.parent / "packages.lock.json"))
        for parent in project.parents:
            if parent == PurePosixPath("."):
                break
            for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
                item = str(parent / name)
                if item in members:
                    selected.add(item)
    if not projects or not selected <= members.keys():
        raise ValueError("missing an input to locked solution restore")
    return {name: members[name] for name in selected}


def write_archive(revision, output, *, restore_solution=False):
    tree = git("rev-parse", "--verify", "--end-of-options", revision + "^{tree}").strip()
    listing = git("ls-tree", "-rz", tree, "--", "LICENSE", "tools")
    members = {}
    for record in listing.rstrip(b"\0").split(b"\0"):
        metadata, raw_path = record.split(b"\t", 1)
        mode, kind, oid = metadata.split()
        path = raw_path.decode("utf-8")
        if mode not in (b"100644", b"100755") or kind != b"blob":
            raise ValueError(f"release input must be a regular file: {path}")
        if path == "tools/LICENSE":
            raise ValueError("tools/LICENSE is reserved for the repository license")
        name = "tools/LICENSE" if path == "LICENSE" else path
        members[name] = (mode, oid)
    if "tools/LICENSE" not in members or len(members) == 1:
        raise ValueError("release requires LICENSE and a nonempty tools tree")

    if restore_solution:
        members = restore_members(members)
    ordered = sorted(members.items())
    objects = b"".join(oid + b"\n" for _, (_, oid) in ordered)
    blobs = io.BytesIO(git("cat-file", "--batch", stdin=objects))
    with gzip.GzipFile(filename="", mode="wb", fileobj=output, mtime=0, compresslevel=9) as gz:
        with tarfile.open(mode="w|", fileobj=gz, format=tarfile.PAX_FORMAT) as archive:
            for path, (mode, expected_oid) in ordered:
                oid, kind, size = blobs.readline().split()
                if oid != expected_oid or kind != b"blob":
                    raise ValueError(f"Git returned the wrong object for {path}")
                entry = tarfile.TarInfo(path)
                entry.size = int(size)
                entry.mode = 0o755 if mode == b"100755" else 0o644
                archive.addfile(entry, blobs)
                if blobs.read(1) != b"\n":
                    raise ValueError(f"incomplete Git blob for {path}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--revision", default="HEAD")
    parser.add_argument("--output-dir", type=Path, default=ROOT / "build")
    parser.add_argument("--restore-solution", action="store_true", help="package the inputs to locked solution restore")
    args = parser.parse_args()
    args.output_dir.mkdir(parents=True, exist_ok=True)
    target = args.output_dir / (RESTORE_ASSET if args.restore_solution else ASSET)
    with tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as staging:
        temp_path = Path(staging.name)
        try:
            write_archive(args.revision, staging, restore_solution=args.restore_solution)
            staging.flush()
            staging.seek(0)
            digest = hashlib.file_digest(staging, "sha256").hexdigest()
            os.replace(temp_path, target)
        finally:
            temp_path.unlink(missing_ok=True)
    print(f"{digest}  {target.name}")


if __name__ == "__main__":
    main()
