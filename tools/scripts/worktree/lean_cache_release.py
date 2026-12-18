"""Optional, immutable Release snapshots; never a check verdict or a source selector."""
from __future__ import annotations

import argparse
import contextlib
import datetime
import hashlib
import importlib
import json
import os
import pathlib
import platform
import re
import shlex
import shutil
import signal
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import tomllib
from urllib.parse import quote

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
try:
    from maintenance_log import MaintenanceLog
except ImportError:
    MaintenanceLog = None

from lean_cache import SHARED_SEED_PLATFORMS, normalized_platform, partition_path, seed_partitions
from lean_cache_topology import checkout_topology, git_absolute_path, warm_dev_remediation
from lean_cache_release_io import (check_native_products, ArchiveInput, INDEXED_ASSET, INDEXED_SCHEMA, MultipartArchiveOutput,
                                   PRODUCTION_PREFIX, SPARSE_PLAN, VERIFICATION_PREFIX,
                                   OperationBudget, archive_sha, copy_chunks, extract_members, publish_progress, remaining)

# Historic release addresses bind the format and execution fields in this registration.
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "report"))
report_selection = importlib.import_module("lean-report-selection")

ASSET = "lean-build.tgz"
MANIFEST = "manifest.json"
REPO = os.environ.get("STRATALINT_CACHE_REPO", "the-omega-institute/trureturing")
# Issue #6194, run 34119746844: Release assets must be strictly below 2 GiB.
# Keep dev's 1.5 GiB headroom and two-digit, at-most-100-part inventory.
CHUNK_BYTES = 1610612736
VERIFICATION_TARGETS = ("D5.S0.Tower.GoldenGapWord",)
# Optional operation policy (#5985): a thirty-minute default budget for metadata,
# local validation and installation, with an explicitly selected finite extension
# for large multipart Release work. The asset stream itself is outside this
# budget; its integrity is checked before any cache bytes are installed. This is
# a policy choice, not a throughput derivation.
# Fetch includes all snapshot attempts; publish starts after the project cache is prepared.
RELEASE_OPERATION_TIMEOUT_SECONDS = 1800
RELEASE_OPERATION_TIMEOUT_MAX_SECONDS = 21600
# Asset downloads have no total-duration deadline. User cancellation still
# unwinds the owned child, staging and cache guard.
# prune() retains the five newest complete snapshots per partition.  Keep the
# same finite recovery window even when older releases remain on GitHub.
RELEASE_FETCH_MAX_ATTEMPTS = 5

LOG = None
LOG_LAST = {}
CURRENT_OPERATION = None
CURRENT_MODE = "production"
CURRENT_PHASE = "preflight"


def operation_deadline():
    variable = "STRATALINT_LEAN_CACHE_RELEASE_TIMEOUT_SECONDS"
    raw = os.environ.get(variable)
    if raw is None:
        seconds = RELEASE_OPERATION_TIMEOUT_SECONDS
    elif not re.fullmatch(r"[0-9]+", raw):
        raise ValueError(f"{variable} must be 1..{RELEASE_OPERATION_TIMEOUT_MAX_SECONDS}")
    else:
        try:
            seconds = int(raw)
        except ValueError:
            raise ValueError(f"{variable} must be 1..{RELEASE_OPERATION_TIMEOUT_MAX_SECONDS}") from None
        if not 0 < seconds <= RELEASE_OPERATION_TIMEOUT_MAX_SECONDS:
            raise ValueError(f"{variable} must be 1..{RELEASE_OPERATION_TIMEOUT_MAX_SECONDS}")
    return OperationBudget(time.monotonic() + seconds)


@contextlib.contextmanager
def observed_phase(phase, **fields):
    global CURRENT_PHASE
    CURRENT_PHASE = phase
    started = time.monotonic()
    if LOG is not None:
        LOG.emit("phase_started", operation=CURRENT_OPERATION, action=CURRENT_OPERATION,
                 mode=CURRENT_MODE, stage=phase,
                 **{key: value for key, value in fields.items() if key != "validated_bytes"})
    try:
        yield
    except BaseException as error:
        _observe(CURRENT_OPERATION or "fetch", "cancelled" if isinstance(error, KeyboardInterrupt)
                 else "failed", phase=phase, reason=type(error).__name__, error=error)
        if LOG is not None:
            LOG.emit("phase_finished", operation=CURRENT_OPERATION, action=CURRENT_OPERATION,
                     mode=CURRENT_MODE, stage=phase, outcome=LOG_LAST["outcome"],
                     error_type=LOG_LAST["error_type"],
                     phase_duration_seconds=round(time.monotonic() - started, 3))
        raise
    else:
        if LOG is not None:
            LOG.emit("phase_finished", operation=CURRENT_OPERATION, action=CURRENT_OPERATION,
                     mode=CURRENT_MODE, stage=phase, outcome="complete",
                     phase_duration_seconds=round(time.monotonic() - started, 3), **fields)


class GitHubCommandError(subprocess.CalledProcessError):
    """Keep captured diagnostics in callers' failure receipts."""
    def __str__(self):
        return f"{super().__str__()} stderr: {self.stderr or '<empty>'}"


class ReleaseInterrupted(KeyboardInterrupt):
    """A native signal requests stack unwinding and the existing rollback."""
    def __init__(self, signum):
        self.exit_code = 128 + signum
        super().__init__(signal.Signals(signum).name)


def interrupt_release(signum, _frame):
    # A second cooperative signal must not interrupt rollback or child joining.
    # The owning process runner retains its bounded hard-stop fallback.
    signal.signal(signal.SIGINT, signal.SIG_IGN)
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
    raise ReleaseInterrupted(signum)


def checked_run(command, deadline):
    try:
        return subprocess.run(command, check=True, capture_output=True, text=True,
                              timeout=None if deadline is None else remaining(deadline))
    except subprocess.CalledProcessError as error:
        raise GitHubCommandError(error.returncode, error.cmd,
                                 output=error.output, stderr=error.stderr) from error


def gh(deadline, *args):
    return checked_run(["gh", *args], deadline).stdout


def _reason_code(value):
    if value is None:
        return None
    raw = str(value).strip()
    if not raw:
        return None
    lowered = raw.lower()
    for word, code in (("deadline", "deadline_exhausted"), ("timed out", "timeout"),
                       ("checksum", "checksum_mismatch"), ("digest", "digest_mismatch"),
                       ("size", "size_mismatch"), ("linked worktree", "linked_worktree"),
                       ("no published snapshot", "snapshot_unavailable")):
        if word in lowered:
            return code
    return "operation_error"


def _error_category(status, reason, explicit=None):
    if isinstance(explicit, (TimeoutError, subprocess.TimeoutExpired)):
        return "timeout"
    if isinstance(explicit, KeyboardInterrupt):
        return "cancellation"
    if explicit:
        return type(explicit).__name__ if isinstance(explicit, BaseException) else str(explicit)[:96]
    if status in ("published", "prepared", "unpacked", "skipped", "exists", "staging-cleanup", "resolved"):
        return None
    text = str(reason or "").lower()
    if "timeout" in text or "timed out" in text or "deadline" in text:
        return "timeout"
    if "cancel" in text or "interrupt" in text:
        return "cancellation"
    return "failure"


def _observe(verb, status, *, phase=None, reason=None, error=None, mode=None,
             expected_bytes=None, transferred_bytes=None, validated_bytes=None, attempt_only=False):
    global LOG_LAST
    payload = dict(action=verb, operation=verb, transport=verb, mode=CURRENT_MODE,
                   phase=phase or CURRENT_PHASE, status=status, outcome=status,
                   reason_code=type(error).__name__ if error is not None else _reason_code(reason),
                   error_type=_error_category(status, reason, error),
                   expected_bytes=expected_bytes, transferred_bytes=transferred_bytes,
                   validated_bytes=validated_bytes)
    payload = {key: value for key, value in payload.items() if value is not None}
    if not attempt_only:
        LOG_LAST = payload
    if LOG is not None:
        LOG.emit("operation_finished", **payload)


def receipt(verb, status, **fields):
    attempt_only = fields.pop("_attempt_only", False)
    phase = fields.pop("_phase", None)
    error = fields.pop("_error", None)
    expected_bytes = fields.pop("_expected_bytes", None)
    transferred_bytes = fields.pop("_transferred_bytes", None)
    validated_bytes = fields.pop("_validated_bytes", None)
    mode = fields.get("mode")
    _observe(verb, status, phase=phase, reason=fields.get("reason"),
             error=error, mode=mode, expected_bytes=expected_bytes,
             transferred_bytes=transferred_bytes, validated_bytes=validated_bytes,
             attempt_only=attempt_only)
    prefix = "LEAN_CACHE_" + verb.upper() + ("_WARNING" if attempt_only else "")
    print(prefix + " " + json.dumps({"status": status, **fields}, separators=(",", ":")))


class RollbackFailed(Exception):
    """The previous generation remains in a named backup, not the active cache."""
    def __init__(self, backup, install_error, rollback_error):
        self.backup = str(backup)
        self.install_error, self.rollback_error = str(install_error), str(rollback_error)
        super().__init__(f"rollback failed: {rollback_error}; installation error: {install_error}")


def existing_release(tag, deadline):
    """Return exact release metadata, or None when the tag is absent."""
    try:
        raw = gh(deadline, "api", f"repos/{REPO}/releases/tags/{tag}")
    except GitHubCommandError as error:
        # gh uses the same nonzero exit for missing tags and transport/API
        # errors. Only GitHub's explicit 404 response permits a create attempt.
        try:
            failure = json.loads(error.output)
        except (TypeError, json.JSONDecodeError):
            raise error
        if isinstance(failure, dict) and failure.get("status") == "404":
            return None
        raise
    try:
        metadata = json.loads(raw)
    except (TypeError, json.JSONDecodeError) as error:
        raise ValueError(f"exact release {tag} returned malformed metadata: {error}") from error
    if not isinstance(metadata, dict) or type(metadata.get("draft")) is not bool:
        raise ValueError(f"exact release {tag} returned malformed metadata: expected boolean draft")
    if metadata.get("tag_name") != tag:
        raise ValueError(f"exact release {tag} returned malformed metadata: tag mismatch")
    return metadata


def partition_prefix(partition, verification=False, *, indexed=False):
    namespace = (VERIFICATION_PREFIX if verification else PRODUCTION_PREFIX)[indexed]
    return namespace + partition.replace("/", "-") + "-"


def release_key(root):
    selection = report_selection.Selection(root)
    selection.validate('lean-report')
    registered = selection.data.get('report_execution')
    if registered is None:
        raise ValueError("Release key requires registered execution")
    environment = {name: os.environ.get(name, '') for name in registered['environment']}
    if any(environment[name] for name in ('LEAN_PATH', 'LEAN_SRC_PATH', 'LEAN_SYSROOT', 'LEAN_OPTS')):
        raise ValueError("Release key requires a registered semantic environment")
    execution = dict(registered,
                     platform={name: getattr(platform, name)() for name in registered['platform']},
                     environment=environment)
    system, machine = normalized_platform(execution['platform']['system'], execution['platform']['machine'])
    platform_name = system + "-" + machine
    family = next((group for group in SHARED_SEED_PLATFORMS if platform_name in group), (platform_name,))
    projection = dict(toolchain=(root / execution['toolchain']).read_text(encoding='utf-8').strip(),
        tools=sorted(execution['tools']), platform="+".join(sorted(family)),
        environment=execution['environment'])
    digest = hashlib.sha256(json.dumps(projection, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    return dict(report_format=report_selection.REPORT_FORMAT, execution_sha256=digest)


def prefix(partition, cache_key, verification=False, *, indexed=False):
    return (partition_prefix(partition, verification, indexed=indexed) + "report-" + cache_key['report_format']
            + "-env-" + cache_key['execution_sha256'][:12] + "-")


def validate_source_ref(repo, source_ref, source_commit, api):
    def commit(value):
        if not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{40}", value) or value == "0" * 40:
            raise ValueError("source commit must be a nonzero immutable 40-hex SHA")
        return value

    commit(source_commit)
    if (not isinstance(source_ref, str) or not source_ref.startswith("refs/heads/")
            or subprocess.run(["git", "check-ref-format", source_ref], capture_output=True).returncode != 0):
        raise ValueError("source ref must be a full branch ref")
    branch = source_ref.removeprefix("refs/heads/")
    prefix = "repos/" + repo + "/"
    source = api(prefix + "branches/" + quote(branch, safe=""))
    if not isinstance(source, dict) or source.get("name") != branch or source.get("protected") is not True:
        raise ValueError("source branch is not protected or its identity differs")
    if not isinstance(source.get("commit"), dict):
        raise ValueError("source branch snapshot is missing its commit")
    tip = commit(source["commit"].get("sha"))
    comparison = api(prefix + "compare/" + source_commit + "..." + tip)
    if (not isinstance(comparison, dict) or comparison.get("status") not in ("ahead", "identical")
            or not isinstance(comparison.get("merge_base_commit"), dict)
            or comparison["merge_base_commit"].get("sha") != source_commit):
        raise ValueError("source commit is not on the protected branch snapshot")
    return branch


def verification_identity(root, source_ref, source_commit, deadline):
    run, attempt = (os.environ.get(field, "") for field in ("GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    event = os.environ.get("GITHUB_EVENT_NAME")
    verification_workflow = ".github/workflows/ci-publication-verify.yml"
    protected_dispatch = (event == "workflow_dispatch" and os.environ.get("GITHUB_REF_PROTECTED") == "true"
                          and re.fullmatch(r"refs/heads/integration-ci-[A-Za-z0-9._/-]+-tests", source_ref)
                          and os.environ.get("GITHUB_WORKFLOW_REF") == f"{REPO}/{verification_workflow}@{source_ref}")
    if (os.environ.get("GITHUB_ACTIONS") != "true" or (event != "push" and not protected_dispatch)
            or not source_ref.startswith("refs/heads/integration-")
            or os.environ.get("GITHUB_REF") != source_ref or os.environ.get("GITHUB_SHA") != source_commit
            or os.environ.get("GITHUB_REPOSITORY") != REPO
            or not re.fullmatch(r"[0-9a-f]{40}", source_commit)
            or not all(re.fullmatch(r"[1-9][0-9]*", value) for value in (run, attempt))):
        raise ValueError("verification requires an integration event with explicit matching source and run attribution")
    head = checked_run(["git", "-C", str(root), "rev-parse", "--verify", "HEAD"], deadline).stdout.strip()
    dirty = checked_run(["git", "-C", str(root), "status", "--porcelain", "--untracked-files=no"], deadline).stdout
    if head != source_commit or dirty:
        raise ValueError("verification requires the clean fixed source checkout")
    request = lambda path: json.loads(gh(deadline, "api", path))
    branch = validate_source_ref(REPO, source_ref, source_commit, request)
    record = request(f"repos/{REPO}/actions/runs/{run}/attempts/{attempt}")
    if (not isinstance(record, dict) or type(record.get("id")) is not int or record["id"] != int(run)
            or type(record.get("run_attempt")) is not int or record["run_attempt"] != int(attempt)
            or record.get("event") != event or record.get("head_sha") != source_commit
            or (protected_dispatch and record.get("path") != verification_workflow)
            or record.get("head_branch") != branch or not isinstance(record.get("repository"), dict)
            or record["repository"].get("full_name") != REPO):
        raise ValueError("verification run does not match the source, event and attempt")
    return {"producer_commit_sha": source_commit, "workflow_run_id": run,
            "workflow_run_attempt": attempt, "source_ref": source_ref}


def candidate_identity(root, source_commit, deadline):
    """Bind an explicitly published local seed to a clean, remotely available commit."""
    if os.environ.get("GITHUB_ACTIONS") == "true":
        raise ValueError("candidate publication requires a local caller")
    if not re.fullmatch(r"[0-9a-f]{40}", source_commit) or source_commit == "0" * 40:
        raise ValueError("candidate source must be a nonzero immutable commit")
    head = checked_run(["git", "-C", str(root), "rev-parse", "--verify", "HEAD"], deadline).stdout.strip()
    dirty = checked_run(["git", "-C", str(root), "status", "--porcelain"], deadline).stdout
    if head != source_commit or dirty:
        raise ValueError("candidate publication requires the clean fixed source checkout")
    source = json.loads(gh(deadline, "api", f"repos/{REPO}/commits/{source_commit}"))
    if not isinstance(source, dict) or source.get("sha") != source_commit:
        raise ValueError("candidate source is not available in this repository")
    return {"producer_commit_sha": source_commit}


def publication_identity(root, deadline, verification=None):
    """Bind the snapshot to clean protected-branch content; suffixes only disambiguate writes."""
    commit = checked_run(["git", "-C", str(root), "rev-parse", "--verify", "HEAD"], deadline).stdout.strip()
    dirty = checked_run(["git", "-C", str(root), "status", "--porcelain"], deadline).stdout
    if dirty:
        raise ValueError("snapshot publication requires a clean working tree")
    if verification is None:
        request = lambda path: json.loads(gh(deadline, "api", path))
        validate_source_ref(REPO, "refs/heads/dev", commit, request)
    elif commit != verification['producer_commit_sha']:
        raise ValueError("verification source changed during the build")
    identity = dict(producer_commit_sha=commit)
    if (verification is not None and "workflow_run_id" in verification) or os.environ.get("GITHUB_ACTIONS") == "true":
        run, attempt = (os.environ.get(field, "") for field in ("GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
        if not all(re.fullmatch(r"[1-9][0-9]*", value) for value in (run, attempt)):
            raise ValueError("CI snapshot suffix requires a run ID and attempt")
        identity.update(workflow_run_id=run, workflow_run_attempt=attempt, publication_id="ci-" + run + "-" + attempt)
    else:
        stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
        identity['publication_id'] = "local-" + commit[:12] + "-" + stamp
    if verification is not None:
        identity.update(verification)
    return identity


def valid_publication_id(value):
    return isinstance(value, str) and re.fullmatch(
        r"ci-[1-9][0-9]*-[1-9][0-9]*|local-[0-9a-f]{12}-[0-9]{8}T[0-9]{12}Z", value) is not None


def declared_parts(manifest, maximum_bytes=CHUNK_BYTES):
    asset = INDEXED_ASSET if manifest.get("schema") == INDEXED_SCHEMA else ASSET
    parts = manifest.get("parts")
    if not isinstance(parts, list) or not 1 <= len(parts) <= 100:
        raise ValueError("invalid archive parts inventory")
    for index, part in enumerate(parts):
        name = asset if len(parts) == 1 else f"{asset}.part-{index:02d}"
        if (not isinstance(part, dict) or set(part) != {"name", "sha256", "bytes"}
                or part["name"] != name or not isinstance(part["sha256"], str)
                or not re.fullmatch(r"[0-9a-f]{64}", part["sha256"])
                or type(part["bytes"]) is not int or not 0 < part["bytes"] <= maximum_bytes):
            raise ValueError("invalid archive parts inventory")
    if (type(manifest.get("archive_bytes")) is not int
            or sum(part["bytes"] for part in parts) != manifest["archive_bytes"]):
        raise ValueError("archive byte count does not match its parts")
    return parts


def prune(partition, tag, deadline, *, indexed=False):
    pruned = 0
    try:
        releases = json.loads(gh(deadline, "release", "list", "--repo", REPO, "--limit", "100",
            "--json", "tagName,createdAt,isDraft"))
        if not isinstance(releases, list) or any(not isinstance(item, dict)
                or not isinstance(item.get("tagName"), str) or not isinstance(item.get("createdAt"), str)
                or not isinstance(item.get("isDraft"), bool) for item in releases):
            raise ValueError("snapshot cleanup metadata is malformed; pruned nothing")
        snapshots = sorted((item for item in releases if item.get("isDraft") is False
            and item.get("tagName", "").startswith(partition_prefix(partition, indexed=indexed))),
            key=lambda item: item["createdAt"], reverse=True)
        # Preserve the existing five-snapshot retention window, now per partition.
        for old in snapshots[5:]:
            if old["tagName"] == tag:
                continue
            gh(deadline, "release", "delete", old["tagName"], "--repo", REPO, "--yes", "--cleanup-tag")
            pruned += 1
        return pruned, None
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        return pruned, str(error)


def requires_tools_install_guard(root):
    config = pathlib.Path(os.environ.get("TRURETURING_REG_CONFIG_DIR") or root / ".config/mise/conf.d")
    return (root / "Meta/tools-release.json").is_file() or (config / "reg-workspace.toml").is_file()


@contextlib.contextmanager
def tools_install_guard(root):
    if not requires_tools_install_guard(root):
        yield
        return

    try:
        import fcntl
    except ImportError as error:
        raise OSError(f"POSIX tools installation locking unavailable: {error}") from error

    build = root / "build"
    cache = build / "tools-releases"
    for directory in (build, cache):
        if directory.is_symlink():
            raise ValueError(f"unexpected symbolic link at {directory}")
        directory.mkdir(exist_ok=True)
    with open(cache / "install.lock", "a",
              opener=lambda path, flags: os.open(path, flags | os.O_NOFOLLOW)) as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_SH | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise OSError("tools installation guard is busy") from error
        yield


@contextlib.contextmanager
def cache_guard(root, shared=False):
    # Same POSIX lock protocol as LeanCacheGuard. Snapshot reads share ownership;
    # direct restores require exclusive ownership of the private target.
    import fcntl
    directory = pathlib.Path.home() / ".cache/stratalint-lean-cache-guards"
    directory.mkdir(parents=True, exist_ok=True)
    address = hashlib.sha256(str((root / ".lake").resolve()).encode()).hexdigest()
    with (directory / (address + ".lock")).open("a+b") as lock:
        fcntl.flock(lock, (fcntl.LOCK_SH if shared else fcntl.LOCK_EX) | fcntl.LOCK_NB)
        yield


def staging_candidates(lake):
    """List only direct extraction directories, excluding rollback backups and links."""
    if lake.is_symlink() or not lake.is_dir():
        return
    for path in sorted(lake.iterdir()):
        if (not re.fullmatch(r"\.release-[A-Za-z0-9_-]+", path.name)
                or path.name.startswith(".release-backup-")):
            continue
        try:
            directory = stat.S_ISDIR(path.lstat().st_mode)
        except OSError:
            # The guarded observation reports unavailable matching entries.
            directory = True
        if directory:
            yield path


def staging_snapshot(path, cutoff):
    """An extraction residue is empty or contains only an owned, old build tree."""
    if path.parent.is_symlink() or not stat.S_ISDIR(path.lstat().st_mode):
        return dict(reason="symlink")
    names = list(path.iterdir())
    if names and (len(names) != 1 or names[0].name != "build"
                  or not stat.S_ISDIR(names[0].lstat().st_mode)):
        return dict(reason="staging_shape")
    parent = path.parent.lstat()
    device = parent.st_dev
    if device != path.parent.parent.stat().st_dev:
        return dict(reason="mount")
    flags = (stat.UF_IMMUTABLE | stat.UF_APPEND | stat.UF_NOUNLINK |
             stat.SF_IMMUTABLE | stat.SF_APPEND | stat.SF_NOUNLINK)
    if parent.st_uid != os.getuid():
        return dict(reason="not_owned")
    if getattr(parent, "st_flags", 0) & flags:
        return dict(reason="protected_flag")
    digest, size, pending = hashlib.sha256(), 0, [path]
    digest.update(str((parent.st_dev, parent.st_ino, parent.st_mode, parent.st_ctime_ns)).encode())
    while pending:
        entry = pending.pop()
        info = entry.lstat()
        if info.st_uid != os.getuid():
            return dict(reason="not_owned")
        if info.st_dev != device:
            return dict(reason="mount")
        if getattr(info, "st_flags", 0) & flags:
            return dict(reason="protected_flag")
        if "\n" in str(entry) or "\r" in str(entry):
            return dict(reason="unrepresentable_path")
        if info.st_mtime > cutoff:
            return dict(reason="recent")
        if not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode)):
            return dict(reason="staging_shape")
        digest.update(os.fsencode(str(entry.relative_to(path))))
        digest.update(str((info.st_dev, info.st_ino, info.st_mode, info.st_size,
                           info.st_mtime_ns, info.st_ctime_ns)).encode())
        if stat.S_ISDIR(info.st_mode):
            pending.extend(sorted(entry.iterdir()))
        else:
            size += info.st_size
    return dict(reason=None, fingerprint=digest.hexdigest(), apparent_bytes=size)


def clean_staging(lake, cutoff=None, delete=True, inspect=None, guard_owned=False, *, now):
    """Check twice and remove extraction residue under the physical lake's exclusive guard."""
    lake = pathlib.Path(lake)
    cutoff = cutoff if cutoff is not None else now - 24 * 3600
    results = []
    try:
        candidates = list(staging_candidates(lake))
    except OSError as error:
        return [dict(path=str(lake), action="kept", reason="unreadable",
                     detail=str(error), apparent_bytes=0)]
    for path in candidates:
        result = dict(path=str(path), action="kept", reason=None, apparent_bytes=0)
        results.append(result)
        removal_started = False
        try:
            with contextlib.nullcontext() if guard_owned else cache_guard(lake.parent):
                def observe():
                    snapshot = staging_snapshot(path, cutoff)
                    if snapshot["reason"] is None and inspect:
                        checked = inspect(path)
                        if checked["reason"] is not None:
                            return checked
                        snapshot["activity_fingerprint"] = checked["fingerprint"]
                    return snapshot
                before = observe()
                result.update({key: before[key] for key in ("reason", "apparent_bytes") if key in before})
                if before["reason"] is not None:
                    continue
                if not delete:
                    result["action"] = "would_remove"
                    continue
                if observe() != before:
                    result["reason"] = "changed"
                    continue
                removal_started = True
                for directory, _, _ in os.walk(path):
                    os.chmod(directory, stat.S_IMODE(os.lstat(directory).st_mode) | stat.S_IRWXU)
                shutil.rmtree(path)
                if os.path.lexists(path):
                    raise OSError("deletion returned with staging residue: " + str(path))
                result["action"] = "removed"
        except BlockingIOError:
            result["reason"] = "cache_busy"
        except FileNotFoundError as error:
            result.update(action="failed" if removal_started else "kept", reason="vanished", detail=str(error))
        except (OSError, ValueError) as error:
            result.update(action="failed" if removal_started else "kept", reason="unreadable", detail=str(error))
        if result["action"] == "failed":
            result.update(retained_path=str(path), residue_exists=os.path.lexists(path))
    return results


def fetch_staging_cleanup(root, *, now):
    """Report extraction-residue outcomes while the fetch caller owns the cache guard."""
    results = clean_staging(root / ".lake", now=now, guard_owned=True)
    if results:
        receipt("fetch", "staging-cleanup", items=results)
    failed = [row for row in results if row["action"] == "failed"]
    if failed:
        raise OSError("staging_cleanup_failed: " + json.dumps(failed, sort_keys=True))
    return results


def validate_project_cache(root):
    build = root / ".lake/build"
    library = build / "lib/lean"
    if library.is_symlink() or not library.is_dir():
        raise ValueError("project cache is missing lib/lean")
    packages = {root: library}
    for name, source in report_selection.Selection(root).modules().items():
        package = root / "Reg" if pathlib.PurePosixPath(source).parts[0] == "Reg" else root
        if package not in packages:
            config = tomllib.loads((package / "lakefile.toml").read_text())
            configured = package / config.get("buildDir", ".lake/build")
            packages[package] = pathlib.Path(os.path.normpath(configured)) / "lib/lean"
        compiled = packages[package].joinpath(*name.split(".")).with_suffix(".olean")
        if (has_unsafe_parent(build, compiled.relative_to(build)) or compiled.is_symlink()
                or not compiled.is_file()):
            raise ValueError("project cache is missing the compiler output for " + name)


def retired_report_member(member):
    path = pathlib.PurePosixPath(member.name)
    if path.parts[:2] == ("build", "stratalint") and len(path.parts) > 2:
        return path.parts[2].startswith("raw-lean-report.json")
    return (len(path.parts) == 3 and path.parts[:2] == ("build", "lean-inspector")
            and (path.name.startswith("report.zip") or path.name == "inputs.json"))


def cache_tar_member(member):
    if retired_report_member(member):
        return None
    if member.isfile() and member.name.endswith(".setup.json"):
        return None
    return member


def published_tar_filter(root):
    from functools import cache
    from lean_artifact_inventory import (inspector_build_path, interface_binding, lean_artifact_paths, project_imports,
                                         release_scope, workspace_modules)

    @cache
    def inspector_outputs():
        modules = workspace_modules(root)
        scope = release_scope(modules, project_imports(root, modules))
        return {path for name in scope if inspector_build_path(modules[name].build)
                for path in lean_artifact_paths(name, modules[name])}

    @cache
    def additional_build():
        component = interface_binding(root)
        return pathlib.PurePosixPath(component["build"]) if component else None

    def accept(member):
        path = pathlib.PurePosixPath(member.name).relative_to("build")
        if cache_tar_member(member) is None:
            return None
        if not inspector_build_path(path):
            return member
        # Old Actions seeds may carry optional programs and inputs in the same build.
        if len(path.parts) >= 2 and path.parts[1] not in ("producer", "interface", "reg"):
            if pathlib.PurePosixPath(*path.parts[:2]) != additional_build():
                return None
        if member.isdir():
            return member
        return member if path.parts[2:3] in (("lib",), ("ir",)) and path in inspector_outputs() else None
    return accept


def publish(root, partition, verification=None, *, build_cache=True, indexed=False, prepare_only=False):
    # Build/content and local archive failures remain failures. Remote transport is optional;
    # explicit verification succeeds only after the uploaded bytes restore.
    if indexed and os.environ.get("LEAN_CACHE_RELEASE_VOLUMES") == "1":
        indexed = "volumes"
    physical = indexed == "volumes"
    if prepare_only and not build_cache:
        raise ValueError("cache preparation requires a build")
    plan = None
    if os.environ.get("LEAN_CACHE_SPARSE_PLAN") or os.path.lexists(root / SPARSE_PLAN):
        import lean_release_sparse as sparse

        plan = sparse.read_plan(root)
    if plan and (not physical or (not build_cache and plan.get("restoring_full"))):
        raise ValueError("a sparse project build requires completed volume Release preparation")
    if build_cache:
        if os.environ.get("FULL_BUILD") != "1":
            print("cache production requires explicit FULL_BUILD=1", file=sys.stderr)
            return 2
        command = ["bash", str(pathlib.Path(__file__).with_name("lean-cache-run.sh")), "--build-release"]
        if physical or prepare_only:
            publish_progress("compile_started", sparse=bool(plan))
        if plan:
            build = sparse.prepare_cache(sys.modules[__name__], root, command, partition, verification is not None, plan)
        else:
            build = subprocess.run(command, cwd=root)
        if build.returncode:
            _observe("publish", "failed", phase="build",
                     error=subprocess.CalledProcessError(build.returncode, command))
            return build.returncode
        if plan:
            plan = sparse.read_plan(root)
        if physical or prepare_only:
            publish_progress("compile_ready", sparse=bool(plan))
        if prepare_only:
            _observe("publish", "prepared", phase="build")
            return 0
    content_validated = False
    preparing = False
    try:
        deadline = operation_deadline()
        with contextlib.ExitStack() as lifetime, tempfile.TemporaryDirectory(prefix="lean-release-") as temporary:
            stage = pathlib.Path(temporary)
            # Validate the layout and take the snapshot under the same read lock.
            with cache_guard(root, shared=True):
                if (root / ".lake").is_symlink() or not (root / ".lake/build").is_dir():
                    raise ValueError("no private project build to publish")
                check_native_products(root / ".lake/build", partition)
                if not plan:
                    validate_project_cache(root)
                if partition != partition_path(root):
                    raise ValueError("publication partition differs from the local tree")
                cache_key = release_key(root)
                identity = publication_identity(root, deadline, verification)
                content_validated = True
                tag = prefix(partition, cache_key, verification is not None, indexed=indexed) + identity['publication_id']
                existing = existing_release(tag, deadline)
                if existing is not None:
                    if existing["draft"]:
                        raise ValueError(f"exact release {tag} is an incomplete draft; refusing to modify it")
                    if verification is not None:
                        raise ValueError(f"verification release {tag} already exists; refusing to replace it")
                    snapshot_manifest(partition, tag, stage, deadline,
                                      expected=identity, metadata=existing, cache_key=cache_key)
                    receipt("publish", "exists", tag=tag, release_target=existing.get("target_commitish"), **identity)
                    return 0
                # Level 1 keeps the gzip protocol within the transport window.
                preparing = True
                if physical:
                    import lean_release_volume_remote as remote

                    contents = remote.stage_publication(sys.modules[__name__], root, stage, partition, cache_key,
                                                        identity, verification is not None, deadline)
                elif indexed:
                    import lean_release_index as indexed_release

                    contents = indexed_release.pack(root, stage, CHUNK_BYTES, deadline)
                else:
                    with MultipartArchiveOutput(stage, ASSET, CHUNK_BYTES, deadline) as output:
                        with tarfile.open(stage / ASSET, "w:gz", compresslevel=1,
                                          fileobj=output) as archive:
                            archive.add(root / ".lake/build", arcname="build",
                                        filter=published_tar_filter(root))
                    contents = output.metadata()
            metadata = {"schema": ("lean-release-seed-v6" if physical else INDEXED_SCHEMA) if indexed else "lean-release-seed-v4",
                        "partition": partition, "cache_key": cache_key, **identity, **contents}
            (stage / MANIFEST).write_text(json.dumps(metadata, sort_keys=True) + "\n")
            remaining(deadline)
            preparing = False
            # Never clobber an existing snapshot. Failed/racing publishers leave
            # at most a draft, which fetch never considers an applicable seed.
            # The server's default branch anchors only the storage container.
            if physical:
                publish_progress("snapshot_draft", tag=tag)
            gh(deadline, "release", "create", tag, "--repo", REPO, "--draft",
               "--title", "Lean cache " + partition, "--notes", "Lean compiler artifacts for incremental reuse.")
            entries = metadata.get("parts", []) + ([metadata["index"]] if indexed else [])
            gh(deadline, "release", "upload", tag, *(str(stage / part["name"]) for part in entries),
               str(stage / MANIFEST), "--repo", REPO)
            draft = None
            if indexed:
                if physical:
                    publish_progress("snapshot_verify_draft", tag=tag)
                locator = json.loads(gh(deadline, "release", "view", tag, "--repo", REPO,
                                        "--json", "databaseId,isDraft,tagName"))
                release_id = locator.get("databaseId")
                if (type(release_id) is not int or release_id <= 0 or locator.get("isDraft") is not True
                        or locator.get("tagName") != tag):
                    raise ValueError("uploaded Release draft identity is unavailable")
                draft = json.loads(gh(deadline, "api", f"repos/{REPO}/releases/{release_id}"))
                draft_check = stage / "draft-confirmed"
                draft_check.mkdir()
                snapshot_manifest(partition, tag, draft_check, deadline, expected=metadata,
                                  verification=verification is not None, metadata=draft,
                                  cache_key=cache_key, expect_draft=True)
            else:
                gh(deadline, "release", "edit", tag, "--repo", REPO, "--draft=false", "--latest=false")
            if verification is not None:
                if physical:
                    publish_progress("snapshot_verify_restore", tag=tag)
                # Uploaded transport copies must not share the empty restore
                # target's disk budget with the independently downloaded bytes.
                for name in {ASSET, *(part["name"] for part in entries)}:
                    (stage / name).unlink(missing_ok=True)
                downloaded = stage / "downloaded"
                downloaded.mkdir()
                if indexed:
                    lifetime.enter_context(cache_guard(root))
                    with tempfile.TemporaryDirectory(prefix=".release-scoped-", dir=root / ".lake") as empty:
                        control = pathlib.Path(empty)
                        transport = control / "download"
                        transport.mkdir()
                        modules, transferred = restore_scoped(root, partition, tag, transport, deadline,
                            cache_key=cache_key, producer=identity["producer_commit_sha"],
                            targets=VERIFICATION_TARGETS, verification=True,
                            destination_root=control, release_metadata=draft, require_complete=True) or (0, 0)
                        if not modules or not 0 < transferred < metadata["archive_bytes"]:
                            raise ValueError("indexed verification did not restore a strict subset")
                        recovered = control / ".lake/build"
                        for member in recovered.rglob("*"):
                            if member.is_file() and archive_sha(member, deadline) != archive_sha(
                                    root / ".lake/build" / member.relative_to(recovered), deadline):
                                raise ValueError("scoped restore bytes differ from the producer")
                if all(verification.get(field) for field in
                       ("workflow_run_id", "workflow_run_attempt", "source_ref")):
                    # Only the attributed native job owns a disposable source build.
                    # Failure after retirement may leave it absent; other callers
                    # retain their source. Hold the writer through owned cleanup.
                    if not indexed:
                        lifetime.enter_context(cache_guard(root))
                    lake, build = root / ".lake", root / ".lake/build"
                    if lake.is_symlink() or build.is_symlink() or not build.is_dir():
                        raise ValueError("native verification requires a private source build")
                    with tempfile.TemporaryDirectory(prefix=".release-verify-", dir=lake) as empty:
                        target = pathlib.Path(empty)
                        remaining(deadline)
                        shutil.rmtree(build)
                        if not restore_snapshot(target, partition, tag, downloaded, deadline, metadata,
                                                cache_key=cache_key, release_metadata=draft):
                            raise ValueError("native verification did not install the remote build")
                        # Restore has completed under its fresh post-transfer budget.
                        (target / ".lake/build").rename(build)
                else:
                    # Local candidate publication also verifies, but owns no
                    # disposable native workspace.
                    target = stage / "verified-target"
                    target.mkdir()
                    restore_snapshot(target, partition, tag, downloaded, deadline, metadata, cache_key=cache_key,
                                     release_metadata=draft)
            if indexed:
                # Draft validation and verification restore are complete. Give
                # the final promotion and read-back their own bounded budget.
                deadline = operation_deadline()
                if physical:
                    publish_progress("snapshot_promote", tag=tag)
                gh(deadline, "release", "edit", tag, "--repo", REPO, "--draft=false", "--latest=false")
            pruned, prune_error = 0, None
            if indexed or verification is None:
                if physical:
                    publish_progress("snapshot_readback", tag=tag)
                current = existing_release(tag, deadline)
                if current is None or current["draft"]:
                    raise ValueError(f"new snapshot {tag} is not readable as published; pruned nothing")
                confirmed = stage / "confirmed"
                confirmed.mkdir()
                snapshot_manifest(partition, tag, confirmed, deadline, expected=metadata, metadata=current,
                                  verification=verification is not None, cache_key=cache_key)
                if physical and verification is not None and (old_tag := os.environ.get("LEAN_CACHE_VOLUME_RETIRE_TAG")):
                    remote.retire_verification(sys.modules[__name__], partition, cache_key, tag, metadata, old_tag, deadline)
                if verification is None:
                    if physical:
                        publish_progress("snapshot_prune", tag=tag)
                        pruned, prune_error = remote.prune(sys.modules[__name__], partition, cache_key, tag,
                                                         identity["publication_id"], deadline)
                    else:
                        pruned, prune_error = (prune(partition, tag, deadline, indexed=True) if indexed
                                               else prune(partition, tag, deadline))
        receipt("publish", "published", tag=tag, pruned=pruned, prune_error=prune_error, **metadata)
    except ImportError as error:
        if error.name == "fcntl":
            receipt("publish", "skipped", reason="POSIX cache locking unavailable: " + str(error))
            return 1 if verification is not None else 0
        receipt("publish", "failed", _error=error, reason=str(error))
        return 1 if verification is not None else 2
    except (OSError, EOFError, ValueError, TypeError, KeyError, subprocess.SubprocessError, tarfile.TarError) as error:
        receipt("publish", "failed", _error=error, reason=str(error))
        return 1 if verification is not None else (0 if content_validated and not preparing else 2)
    return 0


def snapshot_manifest(partition, tag, stage, deadline, expected=None, verification=False, metadata=None, *,
                      cache_key, expect_draft=False):
    """Validate the small manifest and inventory before confirming or restoring a snapshot."""
    if metadata is None:
        metadata = json.loads(gh(deadline, "api", f"repos/{REPO}/releases/tags/{tag}"))
    if not isinstance(metadata, dict) or metadata.get("draft") is not expect_draft or metadata.get("tag_name") != tag:
        raise ValueError("snapshot is not a draft" if expect_draft else "snapshot is not published")
    manifest_name = MANIFEST
    assets = metadata.get("assets", [])
    if (not isinstance(assets, list) or any(not isinstance(asset, dict)
            or not isinstance(asset.get("name"), str) for asset in assets)
            or len({asset["name"] for asset in assets}) != len(assets)):
        raise ValueError("snapshot asset set is incomplete")
    recorded = {asset["name"]: asset.get("digest") for asset in assets}
    gh(deadline, "release", "download", tag, "--repo", REPO, "--dir", str(stage),
       "--pattern", manifest_name)
    if recorded.get(manifest_name) != "sha256:" + archive_sha(stage / manifest_name, deadline):
        raise ValueError("transferred asset digest mismatch")
    manifest = json.loads((stage / manifest_name).read_bytes(), object_pairs_hook=report_selection.unique_object)
    if not isinstance(manifest, dict):
        raise ValueError("snapshot manifest must be an object")
    commit, publication_id = manifest.get("producer_commit_sha", ""), manifest.get("publication_id", "")
    physical = tag.startswith(partition_prefix(partition, verification, indexed="volumes"))
    indexed = "volumes" if physical else tag.startswith(partition_prefix(partition, verification, indexed=True))
    schema = ("lean-release-seed-v6" if physical else INDEXED_SCHEMA) if indexed else "lean-release-seed-v4"
    if (manifest.get("schema") != schema or manifest.get("partition") != partition
            or manifest.get("cache_key") != cache_key
            or not isinstance(commit, str) or not re.fullmatch(r"[0-9a-f]{40}", commit)
            or not valid_publication_id(publication_id)
            or tag != prefix(partition, cache_key, verification, indexed=indexed) + publication_id):
        raise ValueError("snapshot partition or source attribution mismatch")
    if publication_id.startswith("ci-"):
        run, attempt = manifest.get("workflow_run_id"), manifest.get("workflow_run_attempt")
        if (not all(isinstance(value, str) and re.fullmatch(r"[1-9][0-9]*", value) for value in (run, attempt))
                or publication_id != f"ci-{run}-{attempt}"):
            raise ValueError("snapshot partition or source attribution mismatch")
    else:
        if publication_id.split("-")[1] != commit[:12]:
            raise ValueError("snapshot partition or source attribution mismatch")
        datetime.datetime.strptime(publication_id.split("-")[2], "%Y%m%dT%H%M%S%fZ")
    if expected is not None and any(manifest.get(key) != value for key, value in expected.items()):
        raise ValueError("snapshot does not match this exact publication")
    if physical:
        import lean_release_volume_remote as remote

        scope = remote.namespace(partition, cache_key, verification, publication_id, sys.modules[__name__],
                                 test_id=manifest.get("volume_test_id"), source_ref=manifest.get("source_ref"))
        if (manifest.get("volume_scope") != scope or "parts" in manifest
                or type(manifest.get("archive_bytes")) is not int
                or not 0 < manifest["archive_bytes"] <= CHUNK_BYTES * 100):
            raise ValueError("invalid physical volume namespace or snapshot size")
    parts = [] if physical else declared_parts(manifest)
    index = manifest.get("index")
    entries = parts
    if indexed:
        import lean_release_index as indexed_release

        if (not indexed_release.valid_digest(manifest.get("archive_sha256"))
                or not indexed_release.valid_digest(manifest.get("lake_inputs_sha256"))):
            raise ValueError("invalid indexed archive or workspace digest")
        if (not isinstance(index, dict) or set(index) != {"name", "sha256", "bytes"}
                or index["name"] != indexed_release.INDEX or not indexed_release.valid_digest(index["sha256"])
                or type(index["bytes"]) is not int or not 0 < index["bytes"] <= 32 * 1024 * 1024):
            raise ValueError("invalid Release index asset")
        entries = [*parts, index]
    if sorted(recorded) != sorted([manifest_name, *[part["name"] for part in entries]]):
        raise ValueError("snapshot asset set is incomplete")
    assets_by_name = {asset["name"]: asset for asset in assets}
    if indexed:
        manifest_asset = assets_by_name[manifest_name]
        if type(manifest_asset.get("size")) is not int or manifest_asset["size"] != (stage / MANIFEST).stat().st_size:
            raise ValueError("transferred manifest size mismatch")
        ids = [asset.get("id") for asset in assets]
        if any(type(value) is not int or value <= 0 for value in ids) or len(set(ids)) != len(ids):
            raise ValueError("invalid indexed Release asset identities")
    for part in entries:
        asset = assets_by_name[part["name"]]
        if asset.get("digest") != "sha256:" + part["sha256"]:
            raise ValueError("transferred asset digest mismatch")
        if type(asset.get("size")) is not int or asset["size"] != part["bytes"]:
            raise ValueError("transferred asset size mismatch")
    return metadata, manifest, parts


def range_blocks(asset, offset, length, deadline):
    asset_id = asset.get("id")
    size = asset.get("size")
    if type(asset_id) is not int or asset_id <= 0 or type(size) is not int:
        raise ValueError("Release volume asset identity is unavailable")
    end = offset + length - 1
    command = ["gh", "api", "--include", "-H", "Accept: application/octet-stream",
               "-H", f"Range: bytes={offset}-{end}", f"repos/{REPO}/releases/assets/{asset_id}"]
    with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as process:
        watchdog = threading.Timer(remaining(deadline), process.kill)
        watchdog.start()
        try:
            status = process.stdout.readline(8192).split()
            if len(status) < 2 or not status[0].startswith(b"HTTP/") or status[1] != b"206":
                raise ValueError("Release asset did not return a partial response")
            found = []
            budget = 32768
            while budget > 0:
                line = process.stdout.readline(budget)
                budget -= len(line)
                if line in (b"\n", b"\r\n"):
                    break
                if not line or not line.endswith(b"\n"):
                    raise ValueError("incomplete Release range headers")
                key, _, value = line.partition(b":")
                if key.lower() == b"content-range":
                    found.append(value.strip())
            expected = f"bytes {offset}-{end}/{size}".encode()
            if budget <= 0 or found != [expected]:
                raise ValueError("Release asset Content-Range mismatch")
            left = length
            while left:
                remaining(deadline)
                block = process.stdout.read(min(left, 1024 * 1024))
                if not block:
                    raise ValueError("truncated Release range")
                left -= len(block)
                yield block
            if process.stdout.read(1) or process.wait() != 0:
                raise ValueError("Release range did not complete exactly")
        finally:
            watchdog.cancel()
            if process.poll() is None:
                process.kill()


def download_range(asset, offset, length, output, deadline):
    with contextlib.closing(range_blocks(asset, offset, length, deadline)) as blocks:
        for block in blocks:
            output.write(block)


def restore_scoped(root, partition, tag, stage, deadline, *, cache_key, producer, targets, verification,
                   destination_root=None, release_metadata=None, require_complete=False,
                   validated_snapshot=None) -> tuple[int, int] | None:
    """Return installed module and byte counts, or None for an incompatible workspace."""
    from lean_artifact_inventory import lake_configuration
    import lean_release_index as indexed_release

    metadata, manifest, parts = validated_snapshot or snapshot_manifest(partition, tag, stage, deadline,
        expected={"producer_commit_sha": producer} if producer else None,
        verification=verification, cache_key=cache_key, metadata=release_metadata,
        expect_draft=release_metadata is not None)
    physical = manifest["schema"] == "lean-release-seed-v6"
    if not physical and manifest["schema"] != INDEXED_SCHEMA:
        raise ValueError("scoped restore requires an indexed Release")
    if lake_configuration(root) != manifest["lake_inputs_sha256"]:
        receipt("fetch", "scoped-miss", resolved=tag, reason="Lake workspace configuration changed")
        return None
    index = manifest["index"]
    gh(deadline, "release", "download", tag, "--repo", REPO, "--dir", str(stage), "--pattern", index["name"])
    index_path = stage / index["name"]
    if index_path.stat().st_size != index["bytes"] or archive_sha(index_path, deadline) != index["sha256"]:
        raise ValueError("Release index checksum or size mismatch")
    lake = (root if destination_root is None else destination_root) / ".lake"
    if physical:
        import lean_release_volume_remote as remote
        import lean_release_volumes as volumes

        tree = volumes.read_tree(index_path, manifest)
        rows = tree["members"]
    else:
        rows = indexed_release.read_index(index_path, manifest["archive_bytes"])
    rows = indexed_release.scoped_members(root, rows,
        targets, lake / "build", require_complete=require_complete)
    if lake.is_symlink() or (lake / "build").is_symlink():
        raise ValueError("scoped restore requires a private project build")
    lake.mkdir(exist_ok=True)
    assets = {asset["name"]: asset for asset in metadata["assets"]}
    if physical:
        spans = remote.asset_ranges(sys.modules[__name__], manifest, tree, rows, deadline, assets)
    else:
        spans = indexed_release.selected_volume_ranges(parts, assets, rows)
    with tempfile.TemporaryDirectory(prefix=".release-", dir=lake) as temporary:
        unpacked = pathlib.Path(temporary)
        extracted = set()
        requests, transferred = indexed_release.extract_ranges(
            range_blocks, spans, rows, unpacked, extracted, deadline)
        target = lake / "build"
        supplemental = set()
        restored_modules, deferred_modules = [], []
        for row in rows:
            paths = [pathlib.PurePosixPath(name) for name in row["paths"]]
            conflicts = [path for path in paths if os.path.lexists(target / path) and
                         (has_unsafe_parent(target, path) or (target / path).is_symlink()
                          or not (target / path).is_file()
                          or archive_sha(target / path, deadline) != archive_sha(unpacked / path, deadline))]
            if conflicts:
                deferred_modules.append(row["module"])
            else:
                restored_modules.append(row["module"])
                supplemental.update(path for path in paths if not os.path.lexists(target / path))
        install_scoped(target, unpacked, supplemental, deadline)
    receipt("fetch", "scoped", resolved=tag, producer_commit_sha=manifest["producer_commit_sha"],
            modules=restored_modules, deferred=deferred_modules, requests=requests,
            index_bytes=index["bytes"], data_bytes=transferred)
    return len(restored_modules), transferred


def artifact_parents(target, path):
    return [target, *(target / parent for parent in reversed(path.parents) if parent.parts)]


def has_unsafe_parent(target, path):
    return any(parent.is_symlink() or (parent.exists() and not parent.is_dir())
               for parent in artifact_parents(target, path))


def install_scoped(target, unpacked, extracted, deadline):
    paths = sorted(extracted)
    missing_directories = set()
    for path in paths:
        if os.path.lexists(target / path) or has_unsafe_parent(target, path):
            raise ValueError("scoped restore conflicts with a local artifact path: " + str(path))
        missing_directories.update(parent for parent in artifact_parents(target, path) if not parent.exists())
    try:
        for path in paths:
            remaining(deadline)
            destination = target / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            # A successful link is recoverable even if interrupted immediately.
            os.link(unpacked / path, destination)
    except BaseException:
        for path in paths:
            destination = target / path
            if os.path.lexists(destination) and os.path.samestat(destination.lstat(), (unpacked / path).stat()):
                destination.unlink()
        for parent in sorted(missing_directories, key=lambda path: len(path.parts), reverse=True):
            if parent.is_dir() and not parent.is_symlink() and not any(parent.iterdir()):
                parent.rmdir()
        raise


def clone_local_parts(local_assets, stage, parts, deadline):
    """Clone regular files from an explicit source into the private fetch stage."""
    if sys.platform != "darwin":
        raise ValueError("local assets require macOS native clonefile")
    import ctypes
    clone = getattr(ctypes.CDLL(None, use_errno=True), "fclonefileat", None)
    if clone is None:
        raise ValueError("native fclonefileat is unavailable")
    clone.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    clone.restype = ctypes.c_int
    # Pin the directory and each regular source; never follow a supplied symlink
    # or block opening a FIFO. fclonefileat cannot fall back to an ordinary copy.
    with contextlib.ExitStack() as opened:
        source_dir = os.open(local_assets, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        opened.callback(os.close, source_dir)
        target_dir = os.open(stage, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        opened.callback(os.close, target_dir)
        for part in parts:
            remaining(deadline)
            source = os.open(part["name"], os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=source_dir)
            try:
                if not stat.S_ISREG(os.fstat(source).st_mode):
                    raise ValueError("local asset is not a regular file: " + part["name"])
                if clone(source, target_dir, os.fsencode(part["name"]), 0) != 0:
                    error = ctypes.get_errno()
                    raise OSError(error, "local asset clonefile failed: " + os.strerror(error), part["name"])
            finally:
                os.close(source)
            remaining(deadline)


def restore_snapshot(root, partition, tag, stage, deadline, expected=None, refresh_stale=False, *,
                     cache_key, approved_producer=None, on_installed=None,
                     local_assets=None, release_metadata=None, verification_tag=True, validated_snapshot=None):
    verification = expected is not None and verification_tag
    with observed_phase("manifest"):
        metadata, manifest, parts = validated_snapshot or snapshot_manifest(partition, tag, stage, deadline,
            expected=expected if approved_producer is None else {"producer_commit_sha": approved_producer},
            verification=verification, cache_key=cache_key, metadata=release_metadata,
            expect_draft=release_metadata is not None)
    physical = manifest.get("schema") == "lean-release-seed-v6"
    indexed = physical or manifest.get("schema") == INDEXED_SCHEMA
    entries = [*parts, manifest["index"]] if indexed else parts
    commit = manifest["producer_commit_sha"]
    one_volume = False
    with observed_phase("transfer", expected_bytes=manifest["archive_bytes"]):
        if physical:
            import lean_release_volume_remote as remote

            tree = remote.load_tree(sys.modules[__name__], tag, stage, manifest, deadline)
            one_volume = remote.single_volume_restore(stage, root, manifest, tree)
            if not one_volume:
                parts = remote.download_full(sys.modules[__name__], stage, manifest, tree, deadline)
        elif local_assets is None:
            # A multi-gigabyte Release asset is a streaming transport. Its
            # duration depends on the link and must not consume the bounded
            # metadata/install operation budget. Integrity and attribution are
            # checked after the transfer before any cache bytes are installed.
            # Restore the metadata budget even when this download fails, so a
            # fallback candidate retains the unspent computation time.
            with deadline.pause():
                gh(None, "release", "download", tag, "--repo", REPO, "--dir", str(stage),
                   *(argument for part in entries for argument in ("--pattern", part["name"])))
        else:
            clone_local_parts(local_assets, stage, entries, None)
    # Start a fresh bounded local budget after the unbounded network transfer.
    # This keeps hashing, reassembly, tar validation and installation fail-closed
    # without making a slow link look like a corrupt snapshot.
    deadline = operation_deadline()
    with observed_phase("part_validation", validated_bytes=manifest["archive_bytes"]):
        for part in entries:
            path = stage / part["name"]
            if part["sha256"] != archive_sha(path, deadline) or part["bytes"] != path.stat().st_size:
                raise ValueError("part checksum or size mismatch: " + part["name"])
        if not indexed:
            for asset in metadata["assets"]:
                if asset.get("digest") != "sha256:" + archive_sha(stage / asset["name"], deadline):
                    raise ValueError("transferred asset digest mismatch")
    if not indexed:
        with observed_phase("reassembly"):
            if len(parts) > 1:
                with (stage / ASSET).open("wb") as archive:
                    for part in parts:
                        path = stage / part["name"]
                        start = archive.tell()
                        with path.open("rb") as source:
                            copy_chunks(source, archive, deadline)
                        archive.flush()
                        remaining(deadline)
                        if archive.tell() - start != part["bytes"]:
                            raise ValueError("part copy size mismatch: " + part["name"])
                        path.unlink()
        with observed_phase("archive_validation", validated_bytes=manifest["archive_bytes"]):
            if (manifest.get("archive_sha256") != archive_sha(stage / ASSET, deadline)
                    or manifest.get("archive_bytes") != (stage / ASSET).stat().st_size):
                raise ValueError("archive checksum or size mismatch")
    lake = root / ".lake"
    if lake.is_symlink():
        raise ValueError("shared cache target is forbidden")
    installed, backup = [], None
    target = lake / "build"
    try:
        with contextlib.ExitStack() as opened:
            lake.mkdir(exist_ok=True)
            # Restore into a same-filesystem staging tree for the existing rollback.
            with tempfile.TemporaryDirectory(prefix=".release-", dir=lake) as temporary:
                unpacked = pathlib.Path(temporary)
                source = unpacked / "build"
                if indexed:
                    import lean_release_index as indexed_release

                    with observed_phase("extraction"):
                        rows = (tree["members"] if physical else
                                indexed_release.read_index(stage / indexed_release.INDEX, manifest["archive_bytes"]))
                        source.mkdir()
                        if one_volume:
                            remote.restore_one_volume(sys.modules[__name__], stage, manifest, tree, source, deadline)
                        else:
                            indexed_release.restore_full(stage, dict(manifest, parts=parts), rows, source, deadline)
                else:
                    compressed = opened.enter_context((stage / ASSET).open("rb"))
                    with observed_phase("tar_scan"):
                        archive = opened.enter_context(tarfile.open(
                            name=str(stage / ASSET), fileobj=ArchiveInput(compressed, deadline)))
                        members = []
                        for member in archive:
                            remaining(deadline)
                            members.append(member)
                    paths = {}
                    for member in members:
                        remaining(deadline)
                        path = pathlib.PurePosixPath(member.name)
                        if (path.is_absolute() or ".." in path.parts or not path.parts
                                or path.parts[0] != "build"
                                or not (member.isfile() or member.isdir())):
                            raise ValueError("archive contains an invalid cache member")
                        if path in paths:
                            raise ValueError("archive contains an invalid cache member: duplicate path")
                        paths[path] = member
                    for path in paths:
                        remaining(deadline)
                        if any(parent in paths and not paths[parent].isdir() for parent in path.parents):
                            raise ValueError("archive contains an invalid cache member: file ancestor")
                    # Consume gzip's footer before installing the extracted build.
                    while archive.fileobj.read(1024 * 1024):
                        remaining(deadline)
                    with observed_phase("extraction"):
                        kept = [member for member in members if cache_tar_member(member) is not None]
                        extract_members(archive, unpacked, kept, deadline)
                if not source.is_dir():
                    raise ValueError("archive has no project build")
                invalidated = check_native_products(source, partition, staging=True)
                if invalidated:
                    receipt("native", "invalidated", products=invalidated, partition=partition)
                compiled = source / "lib/lean"
                if compiled.is_symlink() or not compiled.is_dir():
                    raise ValueError("project cache is missing lib/lean")
                remaining(deadline)
                with observed_phase("install"):
                    remaining(deadline)
                    if not target.is_symlink() and (not target.exists() or (target.is_dir()
                            and (refresh_stale or not any(target.iterdir())))):
                        (source / ".release-refreshed-at").write_text(
                            datetime.datetime.now(datetime.timezone.utc).isoformat() + "\n", encoding="utf-8")
                        had_build = target.is_dir()
                        backup = pathlib.Path(tempfile.mkdtemp(prefix=".release-backup-", dir=lake))
                        if had_build:
                            target.rename(backup / "build")
                        source.rename(target)
                        installed.append("build")
                        if on_installed is not None:
                            on_installed()
    except BaseException as install_error:
        if backup is not None:
            # Keep both trees if rollback itself fails; never clean that backup.
            try:
                # Signals can raise after a rename but before Python records its
                # return. Recover from the saved entries and pre-mutation state.
                saved_build = backup / "build"
                if saved_build.is_dir() or not had_build:
                    if target.exists():
                        target.rename(backup / "replacement")
                    if saved_build.is_dir():
                        saved_build.rename(target)
            except OSError as rollback_error:
                raise RollbackFailed(backup, install_error, rollback_error) from rollback_error
            # Removing discarded bytes is housekeeping after a successful rollback.
            try:
                shutil.rmtree(backup)
            except OSError:
                pass
        raise
    cleanup = {}
    if backup is not None:
        try:
            shutil.rmtree(backup)
        except OSError as error:
            # Installation committed; failed housekeeping is not a failed fetch.
            cleanup = dict(cleanup_error=str(error), retained_backup=str(backup))
            _observe("fetch", "cleanup-deferred", phase="cleanup", error=error,
                     attempt_only=True)
    receipt("fetch", "unpacked" if installed else "skipped",
            mode="verification" if verification else "partition", resolved=tag,
            installed=installed,
            producer_commit_sha=commit, publication_id=manifest["publication_id"], partition=partition,
            **{key: manifest[key] for key in ("workflow_run_id", "workflow_run_attempt") if key in manifest},
            release_target=metadata.get("target_commitish"), **cleanup,
            _phase="install", _expected_bytes=manifest.get("archive_bytes"),
            _transferred_bytes=sum(part["bytes"] for part in parts) if local_assets is None else None,
            _validated_bytes=sum(part["bytes"] for part in parts))
    return bool(installed)


def fetch_verification(root, partition, identity, *, indexed=False):
    cache_key = release_key(root)
    if indexed and os.environ.get("LEAN_CACHE_RELEASE_VOLUMES") == "1":
        indexed = "volumes"
    tag = prefix(partition, cache_key, True, indexed=indexed) + "ci-" + identity["workflow_run_id"] + "-" + identity["workflow_run_attempt"]
    try:
        deadline = operation_deadline()
        with cache_guard(root), tempfile.TemporaryDirectory(prefix="lean-fetch-verify-") as temporary:
            fetch_staging_cleanup(root, now=time.time())
            restore_snapshot(root, partition, tag, pathlib.Path(temporary), deadline, identity, cache_key=cache_key)
        return 0
    except RollbackFailed as error:
        receipt("fetch", "rollback-failed", mode="verification", _error=error, reason=str(error),
                backup=error.backup, resolved=tag, partition=partition)
        return 2
    except (OSError, EOFError, ImportError, ValueError, KeyError, TypeError, subprocess.SubprocessError, tarfile.TarError) as error:
        receipt("fetch", "miss", mode="verification", _error=error, reason=str(error), resolved=tag, partition=partition)
        return 1


def fetch_candidate(root, partition, tag, producer, *, targets=()):
    """Restore a pinned Release before the long producer builds its own snapshot."""
    if not re.fullmatch(r"[0-9a-f]{40}", producer) or producer == "0" * 40:
        raise ValueError("candidate fetch requires the immutable producer commit")
    deadline = operation_deadline()
    protected_build = False
    if os.environ.get("GITHUB_ACTIONS") == "true":
        from lean_actions import manual_source_is_valid, preparation_source_is_valid
        protected_build = manual_source_is_valid()
        head = checked_run(["git", "-C", str(root), "rev-parse", "--verify", "HEAD"], deadline).stdout.strip()
        if (not (protected_build or preparation_source_is_valid())
                or head != os.environ.get("STRATALINT_CACHE_CHECKED_OUT_SHA")):
            raise ValueError("candidate fetch in CI requires a validated long producer source")
    cache_key = release_key(root)
    source, suffix, indexed = next(((part, tag.removeprefix(candidate), indexed)
        for part in seed_partitions(root) for indexed in (False, True, "volumes")
        if tag.startswith(candidate := prefix(part, cache_key, True, indexed=indexed))), (None, "", False))
    verification = source is not None
    if verification:
        if not valid_publication_id(suffix) or not suffix.startswith(("local-" + producer[:12] + "-", "ci-")):
            raise ValueError("candidate tag is outside the compatible partition or producer")
    elif protected_build and not targets:
        # A manual producer can rebuild Actions from an exact public production snapshot.
        source = (snapshot_partition(root, partition, tag, cache_key, indexed=True)
                  or snapshot_partition(root, partition, tag, cache_key))
    if source is None:
        raise ValueError("Release tag is outside the compatible partition or producer")
    if targets and not indexed:
        raise ValueError("scoped Release restore requires an indexed snapshot")
    def notify_installed():
        if os.environ.get("GITHUB_ACTIONS") == "true":
            for variable, content in (("GITHUB_ENV", "STRATALINT_RELEASE_CACHE_SEEDED=1\n"),
                                      ("GITHUB_OUTPUT", "restored=true\n")):
                if os.environ.get(variable):
                    with open(os.environ[variable], "a", encoding="utf-8") as output:
                        output.write(content)
    try:
        with cache_guard(root), tempfile.TemporaryDirectory(prefix="lean-fetch-candidate-") as temporary:
            fetch_staging_cleanup(root, now=time.time())
            if targets:
                if os.environ.get("GITHUB_ACTIONS") == "true" or checkout_topology(root)[0]:
                    raise ValueError("scoped Release restore requires a local main checkout")
                restore_scoped(root, source, tag, pathlib.Path(temporary), deadline,
                               cache_key=cache_key, producer=producer, targets=targets, verification=True)
                return 0
            installed = restore_snapshot(root, source, tag, pathlib.Path(temporary), deadline,
                {"producer_commit_sha": producer}, refresh_stale=True,
                cache_key=cache_key, verification_tag=verification,
                on_installed=notify_installed)
            if not installed:
                raise ValueError("candidate snapshot was not installed")
        return 0
    except RollbackFailed as error:
        receipt("fetch", "rollback-failed", mode="candidate", _error=error, reason=str(error), backup=error.backup)
        return 2
    except (OSError, EOFError, ImportError, ValueError, KeyError, TypeError,
            subprocess.SubprocessError, tarfile.TarError) as error:
        receipt("fetch", "miss", mode="candidate", _error=error, reason=str(error), resolved=tag, partition=partition)
        return 1


def fetch(root, partition, writer_owned=False, refresh_stale=False, approved_tag=None, approved_producer=None,
          local_assets=None, *, indexed=False, targets=(), generation_tag=None):
    if os.environ.get("GITHUB_ACTIONS") == "true":
        receipt("fetch", "skipped", reason="CI does not consume Release seeds")
        return 0
    try:
        linked, main_checkout = checkout_topology(root)
    except ValueError as error:
        receipt("fetch", "refused", _error=error, reason=str(error))
        return 1
    if linked:
        receipt("fetch", "refused", reason="linked worktree: release archive disabled",
                remediation=warm_dev_remediation(main_checkout))
        return 1
    if os.environ.get("STRATALINT_ACTIONS_CACHE_SEEDED", "").lower() in ("1", "true"):
        receipt("fetch", "skipped", reason="Actions supplied an applicable seed")
        return 0
    try:
        deadline = operation_deadline()
        with contextlib.nullcontext() if writer_owned else cache_guard(root):
            if approved_tag is None and local_assets is None:
                if generation_tag is None or generation_tag.startswith('lean-modules-'):
                    from lean_module_cache import fetch_published as fetch_modules
                    result = fetch_modules(root, targets, deadline, refresh_stale=refresh_stale, version=generation_tag)
                    if result is not None or generation_tag:
                        return 1 if result is None else result
                from lean_cache_generation import fetch_published
                result = fetch_published(root, targets, deadline, refresh_stale=refresh_stale,
                                         tag=generation_tag, compiler_only=True)
                if result is not None:
                    return result
            return fetch_locked(root, partition, deadline, refresh_stale, approved_tag, approved_producer,
                                local_assets, indexed=indexed, targets=targets)
    except (OSError, ImportError, ValueError, KeyError, tarfile.TarError, subprocess.SubprocessError) as error:
        receipt("fetch", "miss", _error=error, reason=str(error), partition=partition)
        return 1


def snapshot_partition(root, partition, tag, cache_key, *, indexed=False, verification=False):
    compatible = [partition] + [other for other in seed_partitions(root) if other != partition]
    formats = ("volumes", True) if indexed is True else (indexed,)
    return next((candidate for candidate in compatible for fmt in formats
        if tag.startswith(address := prefix(candidate, cache_key, verification, indexed=fmt))
        and valid_publication_id(tag[len(address):])), None)


def release_tags(deadline):
    """Enumerate GitHub Releases in creation order, including drafts."""
    owner, name = REPO.split("/", 1)
    query = """query($owner: String!, $name: String!, $after: String) {
      repository(owner: $owner, name: $name) {
        releases(first: 100, after: $after, orderBy: {field: CREATED_AT, direction: DESC}) {
          nodes { tagName isDraft }
          pageInfo { hasNextPage endCursor }
        }
      }
    }"""
    cursor_args = []
    while True:
        page = json.loads(gh(deadline, "api", "graphql", "-f", "query=" + query,
                             "-f", "owner=" + owner, "-f", "name=" + name, *cursor_args,
                             "--jq", ".data.repository.releases"))
        yield from page["nodes"]
        if not page["pageInfo"]["hasNextPage"]:
            break
        cursor = page["pageInfo"]["endCursor"]
        if not isinstance(cursor, str) or not cursor or cursor_args == ["-f", "after=" + cursor]:
            raise ValueError("invalid GitHub Release pagination cursor")
        cursor_args = ["-f", "after=" + cursor]


def snapshot_candidates(root, partition, deadline, cache_key, *, indexed=False, fallback=False, rolling_mode=None):
    """Walk published Releases newest first, preferring indexed snapshots across all pages."""
    legacy = []
    for release in release_tags(deadline):
        if release["isDraft"] is not False:
            continue
        tag = release["tagName"]
        verification = rolling_mode == "verification"
        source = snapshot_partition(root, partition, tag, cache_key, indexed=indexed, verification=verification)
        if source is not None:
            yield source, tag
        elif indexed and fallback:
            source = snapshot_partition(root, partition, tag, cache_key, verification=verification)
            if source is not None:
                if rolling_mode:
                    yield source, tag
                else:
                    legacy.append((source, tag))
    yield from legacy


def fetch_locked(root, partition, deadline, refresh_stale=False, approved_tag=None, approved_producer=None,
                 local_assets=None, *, indexed=False, targets=()):
    if local_assets is not None and (not approved_tag or not approved_producer or not refresh_stale):
        raise ValueError("local assets require an approved production refresh")
    fetch_staging_cleanup(root, now=time.time())
    reason = "no published snapshot in this partition"
    final_error = None
    skipped_configuration = False
    cache_key = release_key(root)
    try:
        if approved_tag is not None:
            source = snapshot_partition(root, partition, approved_tag, cache_key, indexed=indexed)
            if source is None and indexed and not targets:
                source = snapshot_partition(root, partition, approved_tag, cache_key)
            if source is None:
                raise ValueError("approved snapshot is outside the compatible partitions")
            candidates = [(source, approved_tag)]
        elif indexed:
            candidates = snapshot_candidates(root, partition, deadline, cache_key,
                                             indexed=True, fallback=not targets)
        else:
            candidates = snapshot_candidates(root, partition, deadline, cache_key)
        attempts = 0
        for source, tag in candidates:
            if attempts >= RELEASE_FETCH_MAX_ATTEMPTS:
                break
            attempts += 1
            remaining(deadline)
            try:
                temporary = tempfile.TemporaryDirectory(prefix="lean-fetch-")
                try:
                    if targets:
                        restored = restore_scoped(root, source, tag, pathlib.Path(temporary.name), deadline,
                                                  cache_key=cache_key, producer=approved_producer, targets=targets,
                                                  verification=False)
                        if restored is None:
                            skipped_configuration = True
                            continue
                    else:
                        restore_snapshot(root, source, tag, pathlib.Path(temporary.name), deadline,
                            refresh_stale=refresh_stale, cache_key=cache_key, approved_producer=approved_producer,
                            local_assets=local_assets)
                finally:
                    try:
                        temporary.cleanup()
                    except OSError as error:
                        receipt("fetch", "cleanup-deferred", _attempt_only=True, _error=error,
                                _phase="cleanup", reason=str(error), resolved=tag)
                return 0
            except RollbackFailed as error:
                receipt("fetch", "rollback-failed", _error=error, reason=str(error), backup=error.backup,
                        resolved=tag, partition=partition)
                return 2
            except (OSError, EOFError, ValueError, KeyError, TypeError, subprocess.SubprocessError, tarfile.TarError) as error:
                reason, final_error = str(error), error
                receipt("fetch", "miss", _error=error, reason=reason, resolved=tag, partition=partition)
                if approved_tag is not None or isinstance(error, (TimeoutError, subprocess.TimeoutExpired)):
                    break
        if skipped_configuration and final_error is None:
            return 0
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        reason, final_error = str(error), error
    receipt("fetch", "miss", _error=final_error, reason=reason, partition=partition)
    return 1


def latest_snapshot(root, partition, deadline):
    """Read the newest compatible published manifest without downloading its archive."""
    cache_key = release_key(root)
    prefer_index = os.environ.get("LEAN_CACHE_INDEXED", "1") == "1"
    for source, tag in snapshot_candidates(root, partition, deadline, cache_key,
                                           indexed=prefer_index, fallback=prefer_index):
        with tempfile.TemporaryDirectory(prefix="lean-fetch-manifest-") as temporary:
            _, manifest, _ = snapshot_manifest(source, tag, pathlib.Path(temporary), deadline,
                                               cache_key=cache_key)
        return tag, manifest["producer_commit_sha"]
    return None


def publisher_run(run, attempt, workflow, request):
    record = request(f"repos/{REPO}/actions/runs/{run}/attempts/{attempt}")
    if (record["id"] != int(run) or record["run_attempt"] != int(attempt)
            or record["repository"]["full_name"] != REPO or record["path"] != workflow):
        raise ValueError("rolling base requires the protected publisher workflow and run identity")
    return record


def rolling_source(args, deadline, request):
    env = os.environ
    verification = args.mode == "verification"
    ref = args.source_ref
    workflow_ref = env.get("GITHUB_REF", "")
    manual_dev = not verification and env.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
    workflow = (".github/workflows/ci-publication-verify.yml" if verification
                else ".github/workflows/lean-cache-publish.yml")
    events = ("push", "workflow_dispatch") if verification else ("push", "schedule", "workflow_dispatch")
    if (args.mode not in ("verification", "production") or REPO != "the-omega-institute/trureturing"
            or env.get("GITHUB_ACTIONS") != "true" or env.get("GITHUB_REPOSITORY") != REPO
            or env.get("GITHUB_REF_PROTECTED") != "true"
            or env.get("GITHUB_WORKFLOW_REF") != f"{REPO}/{workflow}@{workflow_ref}"
            or (ref != workflow_ref and not manual_dev)
            or env.get("GITHUB_EVENT_NAME") not in events
            or not (re.fullmatch(r"refs/heads/integration-ci-[A-Za-z0-9._/-]+-tests", ref)
                    if verification else ref == "refs/heads/dev")):
        raise ValueError("rolling base requires the matching protected Release publisher")
    run, attempt = env.get("GITHUB_RUN_ID", ""), env.get("GITHUB_RUN_ATTEMPT", "")
    if not all(re.fullmatch(r"[1-9][0-9]*", value) for value in (run, attempt)):
        raise ValueError("rolling base requires a valid publisher run and attempt")
    event = env["GITHUB_EVENT_NAME"]
    record = publisher_run(run, attempt, workflow, request)
    run_sha = record["head_sha"]
    if (record["event"] != event or "refs/heads/" + record["head_branch"] != workflow_ref
            or run_sha != env.get("GITHUB_SHA") or (not manual_dev and run_sha != args.source_commit)):
        raise ValueError("publisher event commit differs from the checked-out source")
    if manual_dev:
        if (not re.fullmatch(r"refs/heads/(?:dev|integration-[A-Za-z0-9._/-]+)", workflow_ref)
                or any(env.get(name) != "loning" for name in ("GITHUB_ACTOR", "GITHUB_TRIGGERING_ACTOR"))
                or any(record[name]["login"] != "loning" for name in ("actor", "triggering_actor"))):
            raise ValueError("manual dev Release requires the authorized actor and protected workflow ref")
        inputs = json.loads(pathlib.Path(env["GITHUB_EVENT_PATH"]).read_bytes())["inputs"]
        if (inputs.get("operation"), inputs.get("source_ref"), inputs.get("source_sha")) != (
                "release", ref, args.source_commit):
            raise ValueError("manual Release event does not select the requested dev source")
        if workflow_ref != ref or run_sha != args.source_commit:
            validate_source_ref(REPO, workflow_ref, run_sha, request)
    git = ["git", "-C", str(args.repository)]
    head = checked_run([*git, "rev-parse", "--verify", "HEAD"], deadline).stdout.strip()
    dirty = checked_run([*git, "status", "--porcelain", "--untracked-files=normal"], deadline).stdout
    if head != args.source_commit or dirty:
        raise ValueError("rolling base requires a clean checkout at the specified source SHA")
    validate_source_ref(REPO, ref, head, request)
    return workflow, events


def rolling_producer(manifest, args, workflow, events, request):
    producer = manifest["producer_commit_sha"]
    verification = args.mode == "verification"
    if manifest.get("source_ref") != (args.source_ref if verification else None):
        return False
    if manifest["publication_id"].startswith("ci-"):
        run = manifest["workflow_run_id"]
        attempt = manifest["workflow_run_attempt"]
        prior = publisher_run(run, attempt, workflow, request)
        if prior["event"] not in events:
            return False
        prior_ref = "refs/heads/" + prior["head_branch"]
        if not verification and prior["event"] == "workflow_dispatch":
            if (not re.fullmatch(r"refs/heads/(?:dev|integration-[A-Za-z0-9._/-]+)", prior_ref)
                    or any(prior[name]["login"] != "loning" for name in ("actor", "triggering_actor"))):
                return False
            # GitHub does not expose historical dispatch inputs in the run response.
            # Bind its manifest to the authorized workflow and a protected dev ancestor.
            validate_source_ref(REPO, prior_ref, prior["head_sha"], request)
        elif prior_ref != args.source_ref:
            return False
        elif prior["head_sha"] != producer:
            raise ValueError("published manifest producer differs from its workflow run")
    elif verification:
        return False
    comparison = request(f"repos/{REPO}/compare/{producer}...{args.source_commit}")
    status = comparison["status"]
    if status in ("behind", "diverged"):
        return False
    if status not in ("ahead", "identical") or comparison["merge_base_commit"]["sha"] != producer:
        raise ValueError("invalid rolling base ancestry comparison")
    return True


def rolling_result(args, tag="", producer="", digest="", indexed=False):
    fields = dict(found="true" if tag else "false", tag=tag, producer=producer,
                  manifest_sha256=digest, indexed="true" if indexed else "false")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as stream:
            for name, value in fields.items():
                print(f"{name}={value}", file=stream)
    receipt(args.command, "hit" if tag else "miss", **fields)
    return 0


def rolling_base(args):
    select = args.command == "select-base"
    if (args.writer_owned or args.approved_tag or args.approved_producer or args.local_assets
            or args.refresh_stale or args.no_build or args.indexed or (args.previous_commit_only and not select)
            or (select and (args.tag or args.producer or args.manifest_sha256 or args.target))):
        raise ValueError("invalid option for the protected Release base reader")
    if not select and (not args.tag or not re.fullmatch(r"[0-9a-f]{40}", args.producer)
                       or (args.manifest_sha256 and not re.fullmatch(r"[0-9a-f]{64}", args.manifest_sha256))):
        raise ValueError("install-base requires an exact Release tag and producer commit")
    deadline = operation_deadline()
    def request(path):
        return json.loads(gh(deadline, "api", path))
    workflow, events = rolling_source(args, deadline, request)
    root = args.repository
    partition = partition_path(root)
    key = release_key(root)
    verification = args.mode == "verification"
    preferred_scope = None
    if select and os.environ.get("LEAN_CACHE_RELEASE_SPARSE_ONLY") == "1":
        import lean_release_volume_remote as remote

        preferred_scope = remote.namespace(partition, key, verification, "ci-publisher", sys.modules[__name__],
            test_id=os.environ.get("LEAN_CACHE_VOLUME_TEST_ID") or None, source_ref=args.source_ref)
    if select:
        candidates = snapshot_candidates(root, partition, deadline, key, indexed=True,
                                         fallback=True, rolling_mode=args.mode)
    else:
        source = next((part for indexed in (True, False) if (part := snapshot_partition(
            root, partition, args.tag, key, indexed=indexed, verification=verification))), None)
        candidates = [(source, args.tag)] if source else []
    for source, tag in candidates:
        if preferred_scope and (source != partition or not tag.startswith(prefix(partition, key, verification, indexed="volumes"))):
            continue
        with tempfile.TemporaryDirectory(prefix="lean-rolling-base-") as temporary:
            stage = pathlib.Path(temporary)
            metadata = existing_release(tag, deadline)
            if metadata is None or metadata["draft"]:
                continue
            snapshot = snapshot_manifest(source, tag, stage, deadline, cache_key=key,
                                         verification=verification, metadata=metadata)
            _, manifest, _ = snapshot
            if preferred_scope and (manifest["schema"] != remote.SCHEMA or manifest["volume_scope"] != preferred_scope):
                continue
            producer = manifest["producer_commit_sha"]
            if args.previous_commit_only and producer == args.source_commit:
                continue
            digest = archive_sha(stage / MANIFEST, deadline)
            if not select and (producer != args.producer or (args.manifest_sha256 and digest != args.manifest_sha256)):
                raise ValueError("rolling base differs from the selected producer or manifest digest")
            if not rolling_producer(manifest, args, workflow, events, request):
                continue
            indexed = manifest["schema"] in (INDEXED_SCHEMA, "lean-release-seed-v6")
            if indexed:
                from lean_artifact_inventory import lake_configuration
                if manifest["lake_inputs_sha256"] != lake_configuration(root):
                    continue
            if not select:
                with cache_guard(root):
                    if (not args.target and manifest["schema"] == "lean-release-seed-v6" and source == partition
                            and os.environ.get("LEAN_CACHE_RELEASE_SPARSE") == "1"):
                        import lean_release_sparse as sparse

                        if sparse.install(sys.modules[__name__], root, stage, tag, manifest, digest,
                                          args.source_commit, args.source_ref,
                                          verification, deadline):
                            return rolling_result(args, tag, producer, digest, indexed)
                    if args.target and indexed:
                        result = restore_scoped(root, source, tag, stage, deadline, cache_key=key,
                            producer=producer, targets=args.target, verification=verification, validated_snapshot=snapshot)
                        if not result or not result[0]:
                            continue
                    elif not restore_snapshot(root, source, tag, stage, deadline,
                            expected={"producer_commit_sha": producer}, verification_tag=verification,
                            cache_key=key, validated_snapshot=snapshot):
                        raise ValueError("rolling base needs an empty private project build")
            return rolling_result(args, tag, producer, digest, indexed)
    return rolling_result(args)


def _main():
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=("address", "publish", "fetch", "select-base", "install-base"))
    parser.add_argument("--repository", type=pathlib.Path, default=pathlib.Path(__file__).resolve().parents[3])
    parser.add_argument("--mode", choices=("production", "verification", "candidate"), default="production")
    parser.add_argument("--source-ref", default="")
    parser.add_argument("--source-commit", default="")
    parser.add_argument("--tag", default="", help="exact candidate or rolling base Release")
    parser.add_argument("--producer", default="", help="immutable commit of the selected rolling base")
    parser.add_argument("--manifest-sha256", default="", help="digest returned by select-base")
    parser.add_argument("--previous-commit-only", action="store_true",
                        help="select a rolling base from a strict ancestor of the target commit")
    parser.add_argument("--target", action="append", default=[], help="restore the current import closure for this Lean module")
    parser.add_argument("--indexed", action="store_true", help="use indexed Release snapshot transport")
    build_mode = parser.add_mutually_exclusive_group()
    build_mode.add_argument("--no-build", action="store_true", help="publish an existing project cache")
    build_mode.add_argument("--prepare-only", action="store_true", help="prepare the project cache and stop before packing")
    # Internal handoff from LeanArchiveFetch after its typed guard assertion.
    parser.add_argument("--writer-owned", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--approved-tag", help=argparse.SUPPRESS)
    parser.add_argument("--approved-producer", help=argparse.SUPPRESS)
    parser.add_argument("--local-assets", type=pathlib.Path,
                        help="native-clone standard part filenames for an approved production refresh")
    parser.add_argument("--refresh-stale", action="store_true",
                        help="replace an expired private project build after validating the complete snapshot")
    args = parser.parse_args()
    if args.command == "fetch" and args.mode == "production" and os.environ.get("LEAN_CACHE_INDEXED", "1") == "1":
        args.indexed = True
    global CURRENT_OPERATION, CURRENT_MODE, LOG_LAST
    CURRENT_OPERATION, CURRENT_MODE = args.command, args.mode
    LOG_LAST = {}
    if LOG is not None:
        LOG.emit("operation_started", operation=CURRENT_OPERATION, action=CURRENT_OPERATION, mode=CURRENT_MODE)
    lifetime = contextlib.ExitStack()
    try:
        args.repository = args.repository.resolve()
        # Direct Release callers take the install lock before any cache guard.
        # The .NET archive fetch already owns the guards needed by its workspace.
        if not args.writer_owned:
            lifetime.enter_context(tools_install_guard(args.repository))
        if args.prepare_only and args.command != "publish":
            raise ValueError("--prepare-only requires publish")
        if args.command in ("select-base", "install-base"):
            return rolling_base(args)
        if args.producer or args.manifest_sha256 or args.previous_commit_only:
            raise ValueError("rolling base options require select-base or install-base")
        if args.target and (args.command != "fetch" or args.mode == "verification"
                            or (args.mode == "production" and not args.indexed)):
            raise ValueError("--target requires an indexed production or exact indexed candidate fetch")
        if args.no_build and args.command != "publish":
            raise ValueError("--no-build requires publish")
        generation_tag = (args.tag if args.mode == "production" and args.command == "fetch"
                          and re.fullmatch(r"lean-generation-v1-[0-9a-f]{64}|lean-modules-[0-9a-f]{40}", args.tag) else None)
        if args.tag and not generation_tag and (args.mode != "candidate" or args.command != "fetch"):
            raise ValueError("--tag requires candidate fetch or an immutable generation tag")
        if generation_tag and (args.approved_tag or args.local_assets):
            raise ValueError("an immutable generation tag selects one Release source")
        if args.refresh_stale and (args.command != "fetch" or args.mode != "production"):
            raise ValueError("--refresh-stale requires production fetch")
        if args.approved_tag is not None or args.approved_producer is not None:
            if (not args.approved_tag or args.approved_producer is None
                    or not re.fullmatch(r"[0-9a-f]{40}", args.approved_producer)
                    or not args.refresh_stale):
                raise ValueError("approved snapshot requires a tag, producer and production refresh")
        if args.local_assets is not None and (args.command != "fetch" or args.mode != "production"
                                              or not args.approved_tag):
            raise ValueError("local assets require an approved production refresh")
        if args.mode == "production" and (args.source_ref or args.source_commit):
            raise ValueError("explicit source parameters require verification mode")
        verification = None
        if args.mode == "verification":
            if args.command == "address" or args.writer_owned:
                raise ValueError("verification requires publish/fetch with its own private cache guard")
            verification = verification_identity(args.repository, args.source_ref, args.source_commit, operation_deadline())
        if args.mode == "candidate":
            if args.source_ref or args.writer_owned or args.approved_tag or args.command == "address":
                raise ValueError("candidate mode requires an explicit local publication or exact fetch")
            partition = partition_path(args.repository)
            if args.command == "fetch":
                return fetch_candidate(args.repository, partition, args.tag, args.source_commit, targets=args.target)
            verification = candidate_identity(args.repository, args.source_commit, operation_deadline())
        partition = partition_path(args.repository)
        if args.command == "address":
            cache_key = release_key(args.repository)
            physical = args.indexed and os.environ.get("LEAN_CACHE_RELEASE_VOLUMES") == "1"
            payload = {"partition": partition, "cache_key": cache_key,
                       "release_prefix": prefix(partition, cache_key, indexed="volumes" if physical else args.indexed),
                       "asset": INDEXED_ASSET if args.indexed else ASSET}
            _observe("address", "resolved", phase="address")
            print(json.dumps(payload))
            return 0
        if args.command == "fetch":
            if verification is not None:
                return fetch_verification(args.repository, partition, verification, indexed=args.indexed)
            return fetch(args.repository, partition, args.writer_owned, args.refresh_stale,
                         args.approved_tag, args.approved_producer, args.local_assets,
                         indexed=args.indexed, targets=args.target, generation_tag=generation_tag)
        if (not args.prepare_only and args.mode != "verification"
                and REPO.lower() == "the-omega-institute/trureturing"):
            raise ValueError("shared Lean cache publication requires Cache Release Publish")
        return publish(args.repository, partition, verification, build_cache=not args.no_build, indexed=args.indexed,
                       prepare_only=args.prepare_only)
    except RollbackFailed as error:
        receipt(args.command, "rollback-failed", _error=error, reason=str(error), backup=error.backup)
        return 2
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        receipt(args.command, "miss" if args.command == "fetch" else "failed",
                _error=error, reason=("verification: " if args.mode == "verification" else "") + str(error))
        return 1 if args.command == "fetch" else 2
    finally:
        lifetime.close()


def main():
    global LOG, LOG_LAST, CURRENT_OPERATION, CURRENT_PHASE
    LOG_LAST, CURRENT_OPERATION, CURRENT_PHASE = {}, None, "preflight"
    LOG = MaintenanceLog.from_environment() if MaintenanceLog else None
    if LOG is not None:
        LOG.emit("run_started", action=os.environ.get("TRURETURING_MAINTENANCE_SCRIPT"),
                 operation=CURRENT_OPERATION)
    previous_run_id = os.environ.get("TRURETURING_MAINTENANCE_RUN_ID")
    if LOG is not None:
        os.environ["TRURETURING_MAINTENANCE_RUN_ID"] = LOG.run_id
    previous_signals = {kind: signal.signal(kind, interrupt_release)
                        for kind in (signal.SIGINT, signal.SIGTERM)}
    try:
        try:
            exit_code = _main()
        except BaseException as error:
            code = error.exit_code if isinstance(error, ReleaseInterrupted) else \
                error.code if isinstance(error, SystemExit) and isinstance(error.code, int) else 130 \
                if isinstance(error, KeyboardInterrupt) else 1
            if isinstance(error, ReleaseInterrupted):
                receipt(CURRENT_OPERATION or "fetch", "interrupted", _phase=CURRENT_PHASE,
                        _error=error, reason=str(error), exit_code=code)
            if LOG is not None:
                if not isinstance(error, ReleaseInterrupted):
                    _observe(CURRENT_OPERATION or "unknown",
                             "cancelled" if isinstance(error, KeyboardInterrupt) else "failed",
                             phase=CURRENT_PHASE, reason=type(error).__name__, error=error)
                LOG.finish(code, operation=CURRENT_OPERATION, action=CURRENT_OPERATION, mode=CURRENT_MODE,
                           status=LOG_LAST.get("status"), outcome=LOG_LAST.get("outcome"),
                           stage=LOG_LAST.get("phase"), error_type=LOG_LAST.get("error_type"),
                           reason_code=LOG_LAST.get("reason_code"))
            if isinstance(error, ReleaseInterrupted):
                return code
            raise
        if LOG is not None:
            LOG.finish(exit_code, operation=CURRENT_OPERATION, action=CURRENT_OPERATION, mode=CURRENT_MODE,
                       status=LOG_LAST.get("status"), outcome=LOG_LAST.get("outcome"),
                       stage=LOG_LAST.get("phase"), error_type=LOG_LAST.get("error_type"),
                       reason_code=LOG_LAST.get("reason_code"))
        return exit_code
    finally:
        for kind, handler in previous_signals.items():
            signal.signal(kind, handler)
        if previous_run_id is None:
            os.environ.pop("TRURETURING_MAINTENANCE_RUN_ID", None)
        else:
            os.environ["TRURETURING_MAINTENANCE_RUN_ID"] = previous_run_id


if __name__ == "__main__":
    raise SystemExit(main())
