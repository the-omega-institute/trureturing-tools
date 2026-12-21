"""Compare the native command with the released shell on actual pinned and tracked source."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[2]
RELEASE = "v0.1.1-pr.226.346.g0a658f91eff9"
SOURCE = "0a658f91eff9817229c49edb17493205a8c4a109"
ARCHIVE_SHA256 = "52225403dac10bdc180239ddd139fea5f1e82e6efff4ef2bf6fef929096b8a40"
ORIGINAL = "tools/scripts/agent/headroom.sh"
MARGINS = [-1, 0, 18, 19, 48, 49, 50, 95, 96, 97, 1000, 1001]


def compare(binary, original, repository, name, selected=None):
    for args in [["HEAD", str(value)] for value in MARGINS] + [["HEAD"], [], ["--selftest"], ["HEAD", "abc"], ["refs/heads/unknown-test-revision"]]:
        old = subprocess.run(["bash", original, *args], cwd=repository, capture_output=True)
        new = subprocess.run([binary, *args], cwd=selected or repository, capture_output=True)
        expected_exit = 2 if args in (["HEAD", "abc"], ["refs/heads/unknown-test-revision"]) else 0
        if (old.returncode, new.returncode) != (expected_exit, expected_exit):
            raise AssertionError((name, args, old.returncode, new.returncode, old.stderr, new.stderr))
        if old.stdout != new.stdout:
            raise AssertionError((name, args, "stdout differs"))
        if expected_exit:
            for stderr in [old.stderr, new.stderr]:
                if b"HEADROOM_LIMITS_UNREADABLE" not in stderr:
                    raise AssertionError((name, args, stderr))
        elif old.stderr != new.stderr:
            raise AssertionError((name, args, old.stderr, new.stderr))
        print(name, json.dumps(args), expected_exit, hashlib.sha256(new.stdout).hexdigest(), flush=True)


def git(repo, *args):
    return subprocess.check_output(["git", "-C", repo, *args])


def main():
    binary = Path(sys.argv[1]).resolve()
    archive = Path(sys.argv[2]).resolve()
    with archive.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != ARCHIVE_SHA256:
            raise ValueError("historical archive digest differs")
    with tempfile.TemporaryDirectory() as temp:
        scratch = Path(temp)
        original = scratch / "historical.sh"
        with tarfile.open(archive, "r:gz") as tar:
            original.write_bytes(tar.extractfile(ORIGINAL).read())
        tracked = scratch / "tracked"
        git(scratch, "clone", "--quiet", "--no-local", "--no-checkout", str(ROOT), str(tracked))
        head = git(ROOT, "rev-parse", "HEAD").decode().strip()
        git(tracked, "checkout", "--quiet", "--detach", head)
        git(tracked, "update-ref", "refs/remotes/origin/dev", head)
        compare(binary, original, tracked, "tracked")
        pinned = scratch / "pinned"
        git(scratch, "init", "--quiet", "--template=", str(pinned))
        pin = pinned / "Meta/tools-release.json"
        pin.parent.mkdir()
        pin.write_text(json.dumps(dict(version=RELEASE, source_sha=SOURCE, sha256=ARCHIVE_SHA256)))
        git(pinned, "add", "Meta/tools-release.json")
        git(pinned, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--quiet", "-m", "Select historical Tools")
        git(pinned, "update-ref", "refs/remotes/origin/dev", "HEAD")
        cached = pinned / "build" / "tools-releases" / (ARCHIVE_SHA256 + ".tar.gz")
        cached.parent.mkdir(parents=True)
        # The caller reads the original release bytes in its normal cache location.
        shutil.copyfile(archive, cached)
        compare(binary, original, pinned, "pinned")
        # The surveyed commit names the independent data. Its checkout has neither source nor a cached release.
        for label, source, arguments in [
            ("tracked", tracked, ["--source", head]),
            ("pinned", pinned, ["--archive", archive, "--pin", pin]),
        ]:
            retired = scratch / ("retired-" + label)
            git(scratch, "init", "--quiet", "--template=", str(retired))
            directory = retired / "Meta"
            directory.mkdir()
            subprocess.run([binary, "export", *arguments, "--output-dir", directory], cwd=source, check=True)
            descriptor = json.loads((directory / "headroom-input.json").read_text(encoding="utf-8"))
            census = retired / descriptor["path"]
            json.loads(census.read_text(encoding="utf-8"))
            git(retired, "add", "Meta/headroom-input.json", descriptor["path"])
            git(retired, "-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--quiet", "-m", "Select survey input")
            git(retired, "update-ref", "refs/remotes/origin/dev", "HEAD")
            compare(binary, original, source, "retired-" + label, selected=retired)


if __name__ == "__main__":
    main()
