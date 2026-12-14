"""Build the deterministic, platform-independent cache publication contract archive."""
import argparse
import gzip
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[2]
COMPONENT = ROOT / "cache-publish-contracts"


def package(output):
    files = subprocess.check_output(
        ["git", "ls-files", "-z", "--", "bin", "lib"], cwd=COMPONENT,
    ).split(b"\0")[:-1]
    if b"bin/trureturing-cache-publish-contracts" not in files:
        raise ValueError("missing cache publication contract entry point")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as staging:
        name = Path(staging.name)
    try:
        with name.open("wb") as stream, gzip.GzipFile(
            fileobj=stream, mode="wb", filename="", mtime=0, compresslevel=9,
        ) as compressed, tarfile.open(fileobj=compressed, mode="w") as archive:
            for raw_path in sorted([b"LICENSE", *files]):
                relative = os.fsdecode(raw_path)
                source = ROOT / "LICENSE" if relative == "LICENSE" else COMPONENT / relative
                member = tarfile.TarInfo(relative)
                member.mode = 0o755 if os.access(source, os.X_OK) else 0o644
                member.size = source.stat().st_size
                with source.open("rb") as data:
                    archive.addfile(member, data)
        name.replace(output)
    finally:
        name.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    package(parser.parse_args().output)
