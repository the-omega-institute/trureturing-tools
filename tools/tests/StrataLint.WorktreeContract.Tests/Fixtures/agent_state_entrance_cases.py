"""Direct protocol stdout, exit and reminder boundaries."""
import json
import os
import signal
import socket
import subprocess
import sys
import threading
import unittest

import agent_state_cases as cases


class AgentEntranceTests(unittest.TestCase):
    setUp = cases.AgentStateTests.setUp
    tearDown = cases.AgentStateTests.tearDown
    protocol_command = cases.AgentStateTests.protocol_command
    claim = cases.AgentStateTests.claim
    register = cases.AgentStateTests.register
    local = cases.AgentStateTests.local
    saved = cases.AgentStateTests.saved

    def test_with_reminder_reaches_caller_while_child_waits_for_release(self):
        tree = self.root / "waiting"
        child = ("import socket, sys; s = socket.socket(socket.AF_UNIX); "
                 "s.connect(sys.argv[1]); s.sendall(b'ready'); s.recv(1); "
                 "print('child-only'); print('child-error', file=sys.stderr); raise SystemExit(17)")
        with cases.agent("codex:waiting"):
            self.register("waiting", tree)
            entrances = {
                "direct": [sys.executable, "-B", str(cases.ROOT / "tools/scripts/worktree/worktree_protocol.py"),
                           "--source", str(self.main)],
            }
            for entrance, command in entrances.items():
                with self.subTest(entrance=entrance), socket.socket(socket.AF_UNIX) as listener:
                    address = str(self.root / (entrance + ".sock"))
                    listener.bind(address)
                    listener.listen(1)
                    listener.settimeout(20)
                    errors, reminder = [], threading.Event()
                    process = subprocess.Popen(command + ["with", "--path", str(tree), "--",
                        sys.executable, "-c", child, address], cwd=self.main,
                        env=cases.protocol.git_environment(), text=True, stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE, start_new_session=True)

                    def read_errors():
                        for line in process.stderr:
                            errors.append(line)
                            if line.startswith("WORKTREE_AGENT_PENDING "):
                                reminder.set()

                    reader = threading.Thread(target=read_errors)
                    reader.start()
                    try:
                        with listener.accept()[0] as connection:
                            connection.settimeout(20)
                            self.assertEqual(connection.recv(5), b"ready")
                            try:
                                self.assertTrue(reminder.wait(10),
                                    entrance + ": no reminder visible while child is active")
                                self.assertIsNone(process.poll())
                            finally:
                                connection.sendall(b"x")
                        process.wait(timeout=20)
                        reader.join(timeout=20)
                        self.assertFalse(reader.is_alive())
                        self.assertEqual(process.returncode, 17)
                        self.assertEqual(process.stdout.read(), "child-only\n")
                        error = "".join(errors)
                        self.assertEqual(error.count("WORKTREE_AGENT_PENDING "), 1)
                        self.assertIn('"pending": 1', error)
                        self.assertIn(str(tree), error)
                        self.assertEqual(error.count("child-error\n"), 1)
                        self.assertLess(error.index("WORKTREE_AGENT_PENDING "), error.index("child-error\n"))
                    finally:
                        if process.poll() is None:
                            os.killpg(process.pid, signal.SIGKILL)
                        process.wait(timeout=20)
                        reader.join(timeout=20)
                        process.stdout.close()
                        process.stderr.close()

    def test_observation_with_preserves_allocation_stdout_and_exit(self):
        tree = self.root / "wrapped"
        with cases.agent("codex:owner"):
            self.register("wrapped", tree)
        with cases.agent("claude:observer"):
            before = self.local(tree).read_bytes()
            result = self.protocol_command("with", "--path", tree, "--", sys.executable, "-c",
                              "print('child-only'); raise SystemExit(17)", check=False)
            self.assertEqual(result.returncode, 17)
            self.assertEqual(result.stdout, "child-only\n")
            self.assertEqual(result.stderr.count("WORKTREE_AGENT_PENDING "), 1)
            self.assertIn('"pending": 0', result.stderr)
            self.assertEqual(self.local(tree).read_bytes(), before)
            pending = self.protocol_command("pending")
            self.assertEqual(json.loads(pending.stdout)["pending"], [])
            self.assertEqual(pending.stderr.count("WORKTREE_AGENT_PENDING "), 1)
        with cases.agent("codex:owner"):
            result = self.protocol_command("with", "--path", tree, "--", sys.executable, "-c", "pass")
            self.assertIn(str(tree), result.stderr)
            for guidance in ("maintain:", "worktree-checkpoint", "worktree-stale", "worktree-remove"):
                self.assertIn(guidance, result.stderr)

    def test_checkpoint_publication_failures_and_released_new_checkpoint(self):
        tree = self.root / "publication"
        with cases.agent("codex:publisher"):
            self.register("publication", tree)
            missing = self.protocol_command("checkpoint", "--path", tree, "--message-file", self.root / "missing",
                               check=False)
            self.assertEqual(missing.returncode, 73)
            self.assertEqual(missing.stdout, "")
            self.assertEqual(missing.stderr.count("WORKTREE_AGENT_PENDING "), 1)
            published = self.protocol_command("publish", "--path", tree, "--branch", "wrong", check=False)
            self.assertEqual(published.returncode, 73)
            self.assertIn("publication_branch_mismatch", published.stderr)
            self.assertEqual(published.stderr.count("WORKTREE_AGENT_PENDING "), 1)
            released = self.protocol_command("return", "--path", tree)
            self.assertEqual(json.loads(released.stdout)["status"], "stale")
            self.assertIn('"pending": 0', released.stderr)
            (tree / "new-source").write_text("ordinary source\n")
            message = self.root / "message"
            message.write_text("Checkpoint source\n")
            result = self.protocol_command("checkpoint", "--path", tree, "--message-file", message)
            self.assertEqual(json.loads(result.stdout)["status"], "committed")
            self.assertEqual(result.stderr.count("WORKTREE_AGENT_PENDING "), 1)
            self.assertIn('"pending": 1', result.stderr)
            self.assertEqual(cases.run(tree, "status", "--porcelain").stdout, "")


if __name__ == "__main__":
    unittest.main(verbosity=2)
