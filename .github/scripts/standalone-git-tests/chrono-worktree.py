"""Exercise the Tools compatibility scripts against an independent, pinned host checkout."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

HOST = Path(sys.argv.pop(1)).resolve()
TOOLS = Path(__file__).resolve().parents[3] / "tools"


class ChronoWorktree(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix="chrono-tools-")
        self.addCleanup(scratch.cleanup)
        self.area = Path(scratch.name).resolve()
        self.host = self.area / "host with spaces"
        self.host.mkdir()
        for name in ("Makefile", ".gitignore", "lean-toolchain", "lake-manifest.json"):
            shutil.copy2(HOST / name, self.host / name)
        for name in (".chrono-harness", "Meta/worktree-allocator", "Meta/worktree-notify",
                     "Meta/worktree-pending", "Meta/worktree-status", "Meta/worktree-run",
                     "Meta/worktree-install", "Meta/worktree-uninstall", "Meta/clean-lanes"):
            shutil.copytree(HOST / name, self.host / name)
        shutil.copytree(TOOLS / "scripts", self.host / "tools/scripts", ignore=shutil.ignore_patterns("__pycache__"))
        shutil.copy2(TOOLS / "Makefile", self.host / "tools/Makefile")
        self.env = {key: value for key, value in os.environ.items()
                    if not key.startswith("GIT_") and key not in ("MAKEFLAGS", "MFLAGS", "MAKEOVERRIDES")}
        self.env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1",
                        GIT_AUTHOR_NAME="Fixture", GIT_AUTHOR_EMAIL="fixture@example.invalid",
                        GIT_COMMITTER_NAME="Fixture", GIT_COMMITTER_EMAIL="fixture@example.invalid",
                        MISE_TRUSTED_CONFIG_PATHS=str(self.area), MISE_CEILING_PATHS=str(self.area),
                        WORKTREE_AGENT_ID="test:fixture")
        for key in ("TMPDIR", "CODEX_HOME", "SSHX_HOME"):
            path = self.area / key
            path.mkdir()
            self.env[key] = str(path)
        self.git("init", "--initial-branch=dev")
        self.git("add", "-f", ".")
        self.git("commit", "-m", "Fixture")
        remote = self.area / "remote.git"
        self.git("init", "--bare", "--initial-branch=dev", remote)
        self.git("remote", "add", "origin", remote)
        self.git("push", "-u", "origin", "dev")

    def invoke(self, *args, status=0, **env):
        result = subprocess.run(args, cwd=self.host, env={**self.env, **env}, text=True,
                                capture_output=True, timeout=600)
        self.assertEqual(status, result.returncode, result.stderr[-2000:] + result.stdout[-500:])
        return result.stdout.strip()

    def git(self, *args, **env):
        return self.invoke("git", *args, **env)

    def test_allocate_and_resume_without_a_cli_project(self):
        dest = self.area / "new tree"
        args = ("bash", "tools/scripts/worktree-init.sh", "governance", "sample", dest, "origin/dev")
        profile = self.host / "Meta/worktree-allocator/mise.toml"
        saved = profile.rename(self.area / "pin")
        self.invoke(*args, status=2)
        self.assertFalse(dest.exists())
        saved.rename(profile)
        self.assertEqual("succeeded", json.loads(self.invoke(*args))["allocation"])
        self.assertEqual("lane/governance/sample", self.git("-C", dest, "branch", "--show-current"))
        head = self.git("-C", dest, "rev-parse", "HEAD")
        self.assertEqual("reused", json.loads(self.invoke(*args))["allocation"])
        self.assertEqual(head, self.git("-C", dest, "rev-parse", "HEAD"))
        self.assertEqual("", self.git("-C", dest, "status", "--porcelain"))

    def test_maintenance_aliases_use_the_host_profiles(self):
        for name in ("status", "run", "notify", "install", "uninstall"):
            args = ("make", "--no-print-directory", "-C", "tools", "worktree-maintenance-" + name)
            dry = self.invoke(*args, "-n")
            self.assertIn("Meta/worktree-" + name, dry)
            self.assertIn("chrono-worktree host-maintenance", dry)
            self.assertNotIn("worktree_maintenance.py", dry)
            if name in ("status", "notify", "run"):
                self.invoke(*args)

    def check_cleanup(self, target, scope):
        timestamp = "2025-01-01T00:00:00+00:00"
        commit = self.git("commit-tree", self.git("rev-parse", "HEAD^{tree}"), "-m", "old",
                          GIT_AUTHOR_DATE=timestamp, GIT_COMMITTER_DATE=timestamp)
        for name in ("idle", "locked", "changed"):
            self.git("worktree", "add", "-b", "lane/governance/" + name, self.area / name, commit)
        self.git("worktree", "lock", self.area / "locked")
        source = self.area / "changed/untracked"
        source.write_text("preserve\n")
        args = ("make", "-s", "-C", "tools", target, "CLEAN_TMP_ROOT=" + self.env["TMPDIR"],
                "CLEAN_CODEX_HOME=" + self.env["CODEX_HOME"], "CLEAN_SSHX_HOME=" + self.env["SSHX_HOME"],
                "BASE=origin/dev with spaces")
        self.assertIn("dry_run", self.invoke(*args, FORCE="1"))
        self.assertTrue((self.area / "idle").exists())
        profile = self.host / "Meta/clean-lanes/mise.toml"
        saved = profile.rename(self.area / "pin")
        self.invoke(*args, "FORCE=1", status=2)
        self.assertTrue((self.area / "idle").exists())
        saved.rename(profile)
        lines = self.invoke(*args, "FORCE=1").splitlines()
        summary, = [row for row in (json.loads(line) for line in lines if line.startswith("{"))
                    if row.get("event") == "clean_lanes_summary"]
        self.assertEqual(scope, summary["scope"])
        self.assertEqual("origin/dev with spaces", summary["base_revision"])
        self.assertEqual("succeeded", summary["status"])
        self.assertFalse((self.area / "idle").exists())
        self.assertTrue((self.area / "locked/.git").is_file())
        self.assertEqual("preserve\n", source.read_text())
        self.assertEqual(commit, self.git("rev-parse", "lane/governance/idle"))

    def test_lane_cleanup(self):
        self.check_cleanup("clean-lanes", "full")

    def test_combined_cleanup(self):
        self.check_cleanup("clean-all", "lanes_only")


if __name__ == "__main__":
    unittest.main(verbosity=2)
