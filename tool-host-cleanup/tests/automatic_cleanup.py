"""Exercise delegated cleanup with disposable repositories and explicit artifact roots."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time


def exercise_automatic_cleanup(binary, config, *, directory=None, worktree=None):
    git_env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    git_env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull)

    def git(repo, *args):
        return subprocess.check_output(
            ["git", "-C", repo, "-c", "core.hooksPath=/dev/null",
             "-c", "user.name=Cleanup fixture", "-c", "user.email=fixture@invalid", *args],
            env=git_env, text=True,
        ).strip()

    with tempfile.TemporaryDirectory(dir=directory, prefix="host-cleanup-owner-") as scratch:
        root = Path(scratch).resolve()
        seed, bare, linked = (root / name for name in ("seed", "primary.git", "linked"))
        git(root, "init", "-q", "--template=", "-b", "dev", seed)
        policy_path = Path(".chrono-harness/worktree.json")
        (seed / policy_path).parent.mkdir()
        legacy_policy = json.loads(config.read_bytes())
        (seed / policy_path).write_text(json.dumps(legacy_policy))
        git(seed, "add", "--", policy_path)
        git(seed, "commit", "-qm", "Legacy policy")
        git(root, "clone", "-q", "--bare", seed, bare)
        git(bare, "update-ref", "refs/remotes/origin/dev", "HEAD")
        git(bare, "worktree", "add", "-qb", "linked", linked)

        owner = ".chrono-harness/automatic-cleanup.json"
        enrolled_policy = legacy_policy | {"automatic_cleanup": owner}
        (linked / policy_path).write_text(json.dumps(enrolled_policy))
        git(linked, "add", "--", policy_path)
        git(linked, "commit", "-qm", "Enroll the linked checkout")
        (linked / policy_path).write_text(json.dumps(legacy_policy))
        registrations = git(bare, "worktree", "list", "--porcelain")
        refs = git(bare, "for-each-ref", "--format=%(refname):%(objectname)")

        artifact_root = root / "artifacts"
        artifact_root.mkdir()
        artifact = artifact_root / "expired"
        artifact.write_text("expired artifact")
        old = time.time() - 3 * 86400
        os.utime(artifact, (old, old))
        env = os.environ | {"TMPDIR": str(root)}

        marker = root / "helper-invoked"
        fake = root / "fake-worktree"
        fake.write_text('#!/bin/sh\n: > "${0%/*}/helper-invoked"\nexit 69\n')
        fake.chmod(0o700)
        if worktree is not None:
            refusal = subprocess.run(
                [worktree, "preview-expired", "--host-root", linked, "--base",
                 "refs/remotes/origin/dev", "--report-base", "origin/dev", "--summary"],
                cwd=linked, env=env, capture_output=True, text=True,
            )
            assert refusal.returncode == 69 and "enrolled worktree owner" in refusal.stdout + refusal.stderr, refusal
            print("chrono-worktree preview-expired exited 69 for enrolled ownership", flush=True)

        args = [binary, "clean", "--repository", bare, "--codex-home", root / "codex",
                "--sshx-home", root / "sshx", "--tmp-root", artifact_root, "--verbose"]

        def run(helper, *flags):
            result = subprocess.run([*args, "--worktree-program", helper, *flags],
                                    cwd=bare, env=env, capture_output=True, text=True)
            events = [json.loads(line) for line in result.stdout.splitlines() if line.startswith("{")]
            summary, = [event for event in events if event.get("event") == "host_cleanup_summary"]
            return result, events, summary

        for flags, action in (([], "would_remove"), (["--delete"], "removed")):
            result, events, summary = run(worktree or fake, *flags)
            assert result.returncode == 0 and summary["status"] == "succeeded", result
            assert summary["worktree_exit"] is None and not marker.exists(), result
            delegation, = [event for event in events if event.get("event") == "host_cleanup_worktree"]
            assert delegation["status"] == "delegated" and delegation["reason"] == "automatic_cleanup", delegation
            assert delegation["host_root"] == str(linked) and delegation["owner"] == owner, delegation
            assert any(event.get("path") == str(artifact) and event.get("action") == action for event in events), events
            assert artifact.exists() == (action == "would_remove")
            assert git(bare, "worktree", "list", "--porcelain") == registrations
            assert git(bare, "for-each-ref", "--format=%(refname):%(objectname)") == refs
            assert (linked / policy_path).read_text() == json.dumps(legacy_policy)
            print(f"Enrolled cleanup {action} exited 0 with worktree_exit=null", flush=True)

        git(linked, "update-ref", "HEAD", "refs/heads/dev")
        (linked / policy_path).write_text(json.dumps(enrolled_policy))
        result, events, summary = run(fake)
        assert marker.exists() and result.returncode == 1 and summary["status"] == "failed", result
        assert summary["worktree_exit"] == 69, summary
        assert all(event.get("event") != "host_cleanup_worktree" for event in events)
        print("Legacy helper exited 69, cleanup exited 1 with worktree_exit=69", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("config", type=Path)
    parser.add_argument("--worktree-program", type=Path)
    args = parser.parse_args()
    exercise_automatic_cleanup(args.binary.resolve(), args.config.resolve(),
                               worktree=args.worktree_program.resolve() if args.worktree_program else None)
