"""Advisory, clone-local attribution for the current native registration."""
from contextlib import contextmanager
try:
    import fcntl
except ImportError:
    fcntl = None
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys
import time
import uuid

import worktree_protocol as native

STATE = "agent-state.json"
BUDGET_SECONDS = 4
MAX_BYTES = 16384
TOKEN = r"[A-Za-z0-9][A-Za-z0-9_.-]{0,159}"
AGENT = re.compile(r"[a-z][a-z0-9-]{0,31}:" + TOKEN + r"\Z")


def caller(environ=None):
    env = os.environ if environ is None else environ
    for key, namespace in (("WORKTREE_AGENT_ID", None), ("CODEX_THREAD_ID", "codex"),
                           ("CODEX_SESSION_ID", "codex"), ("CLAUDE_CODE_SESSION_ID", "claude")):
        if key in env:
            value = env[key] if namespace is None else namespace + ":" + env[key]
            return (value, None) if AGENT.fullmatch(value) else (None, "malformed:" + key)
    return None, "identity_absent"


@contextmanager
def budget():
    token = native.AUXILIARY_DEADLINE.set(time.monotonic() + BUDGET_SECONDS)
    try:
        yield
    finally:
        native.AUXILIARY_DEADLINE.reset(token)


def warning(error):
    print("WORKTREE_AGENT_WARNING " + json.dumps(str(error)[:512]), file=sys.stderr, flush=True)


def _stamp(stat):
    return [stat.st_dev, stat.st_ino]


@contextmanager
def registration(source, path, snapshot=None):
    if fcntl is None:
        raise ValueError("agent_metadata_coordination_unavailable")
    item, admin = native.identity(source, path, snapshot=snapshot)
    if admin == native.common(source):
        raise ValueError("main_worktree_has_no_agent_record")
    # An open directory pins the native registration even if Git removes and
    # recreates its pathname. All publication uses this descriptor, never mkdir.
    observed = _stamp(os.stat(admin))
    fd = os.open(admin, os.O_RDONLY | os.O_DIRECTORY)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        stamp = _stamp(os.fstat(fd))
        if stamp != observed:
            raise ValueError("registration_changed")
        pointer = Path(path).resolve() / ".git"
        pointer_bytes, backlink_bytes = pointer.read_bytes(), (admin / "gitdir").read_bytes()

        def verify():
            if (_stamp(os.stat(admin)) != stamp or pointer.read_bytes() != pointer_bytes
                    or (admin / "gitdir").read_bytes() != backlink_bytes):
                raise ValueError("registration_changed")
            rows = [row for row in native.inventory(source) if Path(row["worktree"]).resolve() == pointer.parent]
            if len(rows) != 1:
                raise ValueError("registration_changed")
            return rows[0]

        verify()
        yield fd, stamp, item, verify
    finally:
        os.close(fd)


def _valid_agent(value):
    return value is None or isinstance(value, str) and AGENT.fullmatch(value) is not None


def read(fd, stamp):
    try:
        state_fd = os.open(STATE, os.O_RDONLY | os.O_NONBLOCK, dir_fd=fd)
    except FileNotFoundError:
        return None
    with os.fdopen(state_fd, "rb") as stream:
        raw = stream.read(MAX_BYTES + 1)
    if len(raw) > MAX_BYTES:
        raise ValueError("agent_state_too_large")
    state = json.loads(raw)
    if (not isinstance(state, dict) or set(state) != {"version", "registration", "creator", "allocation"}
            or type(state["version"]) is not int or state["version"] != 1 or state["registration"] != stamp
            or not _valid_agent(state["creator"])):
        raise ValueError("malformed_agent_state")
    allocation = state["allocation"]
    if allocation is not None and (not isinstance(allocation, dict)
            or set(allocation) != {"agent", "branch"} or not _valid_agent(allocation["agent"])
            or not isinstance(allocation["branch"], str)
            or not allocation["branch"].startswith("refs/heads/")):
        raise ValueError("malformed_agent_allocation")
    return state


def publish(fd, state, verify, branch=None):
    # This UUID names only an atomic-publication temporary, never an agent.
    temporary = ".agent-state-" + uuid.uuid4().hex
    try:
        file_fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600, dir_fd=fd)
        with os.fdopen(file_fd, "w") as stream:
            json.dump(state, stream, sort_keys=True)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        current = verify()
        if branch is not None and current.get("branch") != branch:
            raise ValueError("allocation_branch_changed")
        os.replace(temporary, STATE, src_dir_fd=fd, dst_dir_fd=fd)
    finally:
        try:
            os.unlink(temporary, dir_fd=fd)
        except FileNotFoundError:
            pass


def record(source, path, *, created=False, branch=None):
    """Capture immediately after add, or claim after successful explicit setup."""
    try:
        with budget(), registration(source, path) as (fd, stamp, item, verify):
            actual = item.get("branch")
            if not actual or branch is not None and actual != branch:
                raise ValueError("allocation_branch_mismatch")
            agent, reason = caller()
            if reason:
                warning(reason)
            state = read(fd, stamp)
            if state is None:
                state = dict(version=1, registration=stamp,
                             creator=agent if created else None, allocation=None)
            # Unknown callers cannot erase a known allocation for this branch.
            if agent is not None or state["allocation"] is None or state["allocation"]["branch"] != actual:
                state["allocation"] = dict(agent=agent, branch=actual)
            publish(fd, state, verify, actual)
    except Exception as error:
        warning(error)


def component_summary(source, profile):
    backend = "http:chrono-worktree"
    if (platform.system(), platform.machine()) not in {("Darwin", "arm64"), ("Linux", "x86_64"), ("Linux", "aarch64")}:
        profile = profile / "source"
        backend = "cargo:chrono-harness/chrono-harness-worktree"
    if not (profile / "mise.toml").is_file():
        raise ValueError(f"missing Worktree pending profile: {profile}")
    result = subprocess.run(
        ["mise", "-C", profile, "exec", backend, "--", "chrono-worktree", "agent-pending",
         "--host-root", str(source), "--stale-key", "worktreeStaleHead",
         "--identity-env", "WORKTREE_AGENT_ID", "--identity-env", "CODEX_THREAD_ID=codex",
         "--identity-env", "CODEX_SESSION_ID=codex", "--identity-env", "CLAUDE_CODE_SESSION_ID=claude",
         "--tree-hint", "maintain: cd {path}; make worktree-checkpoint MESSAGE=FILE; "
         "release: make worktree-stale WORKTREE_PATH={path}; remove: make worktree-remove NAMES={name}",
         "--incomplete-hint", "incomplete view: inspect unknown paths; maintain in the selected tree with "
         "make worktree-checkpoint MESSAGE=FILE; release with make worktree-stale WORKTREE_PATH=DIR; "
         'remove with make worktree-remove NAMES="DIR". Supply a supported session identity when unknown.'],
        capture_output=True, env=native.git_environment({"MISE_ACTIVATE_AGGRESSIVE": "1"}),
        timeout=BUDGET_SECONDS)
    if result.returncode:
        detail = result.stderr.decode(errors="replace").strip()
        raise ValueError(f"Worktree pending exited {result.returncode}: {detail}")
    view = json.loads(result.stdout)
    if (view.get("event") != "worktree_agent_pending" or type(view.get("complete")) is not bool
            or not isinstance(view.get("pending"), list) or not isinstance(view.get("unknown"), list)):
        raise ValueError("invalid Worktree pending response")
    for line in result.stderr.decode(errors="replace").splitlines():
        if line.startswith(("WORKTREE_AGENT_PENDING ", "WORKTREE_AGENT_TREE ")):
            prefix, payload = line.split(" ", 1)
            line = prefix + " " + json.dumps(json.loads(payload))
        print(line, file=sys.stderr, flush=True)
    return view


def report(source):
    try:
        source = Path(source).resolve()
        return component_summary(source, source / "Meta/worktree-pending/legacy")
    except Exception as error:
        warning("pending_unavailable:" + str(error))
        view = dict(event="worktree_agent_pending", complete=False, agent=None, pending=[],
                    unknown=[dict(reason="pending_unavailable")])
        print("WORKTREE_AGENT_PENDING " + json.dumps(view | {"pending": 0}), file=sys.stderr, flush=True)
        return view
