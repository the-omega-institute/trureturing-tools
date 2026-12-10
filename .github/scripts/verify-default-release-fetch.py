"""Exercise the host Makefile's default compiler-cache fetch using the Release fixture's local GitHub."""
from hashlib import sha256
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys


def verify(host, driver_directory, output):
    output.mkdir(parents=True, exist_ok=True)
    sys.path[:0] = [str(driver_directory), str(host / "tools/tests/StrataLint.ScriptTests/Fixtures")]
    from lean_seed_contract import TransportTests

    fixture = TransportTests("test_local_make_publication_and_restore_use_current_protected_head")
    fixture.setUp()
    try:
        snapshot, _, _ = fixture.local_assets_fixture(False)
        product = fixture.root / ".lake/build/lib/lean/D5/A.olean"
        expected = product.read_bytes()
        shutil.rmtree(fixture.root / ".lake/build")
        transport_log = output / "transport.jsonl"
        environment = fixture.transport_environment(GITHUB_ACTIONS="false", FAKE_GH_LOG=str(transport_log))
        for name in ("LEAN_COMPILER_CACHE", "LEAN_CACHE_PUBLISHER", "TRURETURING_COMPILER_CACHE_COMPONENT",
                     "TRURETURING_REG_CONFIG_DIR", "MAKEFLAGS", "MFLAGS"):
            environment.pop(name, None)
        arguments = [shutil.which("make"), "-C", str(host), "lean-cache-from-github-without-mathlib",
                     "LEAN_CACHE_REPOSITORY=" + str(fixture.root), "LEAN_CACHE_APPROVED_TAG=" + snapshot.name,
                     "LEAN_CACHE_APPROVED_PRODUCER=" + fixture.producer_commit, "LEAN_CACHE_INDEXED=0", "REFRESH_STALE=1"]
        plan = subprocess.check_output([*arguments, "-n"], cwd=host, env=environment, text=True)
        (output / "make-plan.txt").write_text(plan)
        assert "mise exec http:trureturing-compiler-cache" in plan and " -- trureturing-lean-cache-fetch " in plan
        trial = subprocess.run(arguments, cwd=host, env=environment, capture_output=True)
        (output / "stdout").write_bytes(trial.stdout)
        (output / "stderr").write_bytes(trial.stderr)
        if trial.returncode:
            raise RuntimeError((trial.stdout + trial.stderr).decode(errors="replace"))
        line, = (line for line in trial.stdout.decode().splitlines() if line.startswith("LEAN_CACHE_FETCH "))
        receipt = json.loads(line.removeprefix("LEAN_CACHE_FETCH "))
        assert (receipt["status"], receipt["resolved"], receipt["producer_commit_sha"]) == (
            "unpacked", snapshot.name, fixture.producer_commit)
        assert product.read_bytes() == expected == b"locally-produced-olean"
        calls = [json.loads(line) for line in transport_log.read_text().splitlines()]
        downloads = [call[call.index("--pattern") + 1] for call in calls if call[:2] == ["release", "download"]]
        assert sorted(downloads) == ["lean-build.tgz", "manifest.json"]
        profile = host / ".config/mise/conf.d/trureturing-compiler-cache.toml"
        evidence = dict(arguments=arguments, receipt=receipt, downloads=downloads, artifact=sha256(expected).hexdigest(),
                        makefile=sha256((host / "Makefile").read_bytes()).hexdigest(), profile=sha256(profile.read_bytes()).hexdigest())
        (output / "verified.json").write_text(json.dumps(evidence, indent=2) + "\n")
        print("Host default Release fetch restored", evidence["artifact"], flush=True)
    finally:
        fixture.tearDown()
        fixture.doCleanups()


if __name__ == "__main__":
    verify(*(Path(arg).resolve() for arg in sys.argv[1:]))
