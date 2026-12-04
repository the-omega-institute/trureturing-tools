#!/usr/bin/env bash
set -euo pipefail
[[ $# -gt 0 ]] || { echo 'lean-cache-run: COMMAND is required' >&2; exit 2; }
launcher="${BASH_SOURCE[0]}"
[[ "$launcher" == /* ]] || launcher="$PWD/$launcher"
# Resolve the host without walking through tools/, which can be between renames.
case "$launcher" in
  */tools/scripts/worktree/lean-cache-run.sh) launcher_root="${launcher%/tools/scripts/worktree/lean-cache-run.sh}" ;;
  *) launcher_root="$(dirname "$launcher")/../../.." ;;
esac
launcher_root="$(cd "${launcher_root:-/}" && pwd -P)"
ROOT="$launcher_root"
# A current Release driver can compile an older checkout with its own installed cache tools.
if [[ "$1" == --build-release ]]; then ROOT="$(pwd -P)"; fi
cd "$ROOT"

# Use the host installer's lock before the common build lock and cache writer.
# Match RegWorkspaceCommand.RequiresInstallGuard for source-only workspaces.
if [[ "${FUNCNAME[1]:-}" != lean_cache_run_with_install_guard ]]; then
  install_roots=()
  reg_config="${TRURETURING_REG_CONFIG_DIR:-$ROOT/.config/mise/conf.d}"
  if [[ -f "$ROOT/Meta/tools-release.json" || -f "$reg_config/reg-workspace.toml" ]]; then
    install_roots+=("$ROOT")
  fi
  if [[ "$launcher_root" != "$ROOT" && -f "$launcher_root/Meta/tools-release.json" ]]; then
    install_roots+=("$launcher_root")
  fi
  if [[ ${#install_roots[@]} != 0 ]]; then
    # Reopen the launcher under the guard. Bash may have opened the previous
    # release before activation started.
    exec python3 -I -c '
from contextlib import ExitStack
import fcntl
import os
from pathlib import Path
import signal
import subprocess
import sys

count = int(sys.argv[1])
roots = sys.argv[2:2 + count]
bash, invoked_as, launcher, *args = sys.argv[2 + count:]

def forward_signal(signum, _):
    if child is None:
        pending_signals.append(signum)
    else:
        try:
            os.kill(child.pid, signum)
        except ProcessLookupError:
            pass

with ExitStack() as snapshot:
    try:
        for root in roots:
            build = Path(root) / "build"
            cache = build / "tools-releases"
            for directory in (build, cache):
                if directory.is_symlink():
                    raise OSError(f"unexpected symbolic link at {directory}")
                directory.mkdir(exist_ok=True)
            lock = snapshot.enter_context(open(cache / "install.lock", "a",
                opener=lambda path, flags: os.open(path, flags | os.O_NOFOLLOW)))
            # Release drivers and the .NET reader also take shared locks.
            # Never queue behind an installer which may be waiting for us.
            fcntl.flock(lock, fcntl.LOCK_SH | fcntl.LOCK_NB)
    except OSError as error:
        print(f"lean-cache-run: tools installation guard is busy or unavailable: {error}", file=sys.stderr)
        sys.exit(2)

    # The guard lives in this process so a descendant cannot keep an installer
    # waiting after the reader exits. Keep the original foreground process group.
    child = None
    pending_signals = []
    for signum in (signal.SIGINT, signal.SIGTERM):
        signal.signal(signum, forward_signal)
    with subprocess.Popen([bash, "-c", """
lean_cache_run_with_install_guard() {
    local launcher=$1
    shift
    source "$launcher"
}
lean_cache_run_with_install_guard "$@"
""", invoked_as, launcher, *args]) as child:
        for signum in pending_signals:
            forward_signal(signum, None)
        status = child.wait()
sys.exit(status if status >= 0 else 128 - status)
' "${#install_roots[@]}" "${install_roots[@]}" "$BASH" "$0" "$launcher" "$@"
  fi
fi

# Full Release and report preparation keep full cache admission for their named targets.
if [[ "$1" == --build-release ]]; then
  [[ "${FULL_BUILD:-0}" == 1 && $# == 1 ]] || { echo 'lean-cache-run: Release compilation requires FULL_BUILD=1' >&2; exit 2; }
  set -- --build Trureturing
  if [[ -f "$ROOT/Reg/lakefile.toml" ]]; then set -- "$@" Reg; fi
elif [[ "$1" == --build-report-programs ]]; then
  [[ "${FULL_BUILD:-0}" == 1 && $# -gt 1 ]] || { echo 'lean-cache-run: full report programs require FULL_BUILD=1 and named targets' >&2; exit 2; }
  shift
  set -- --build "$@"
elif [[ "$1" == --build-report-scope || ( "$1" == --build && $# -gt 1 ) ]]; then
  export FULL_BUILD=0
fi
if [[ "$1" == --build ]]; then
  for target in "${@:2}"; do
    [[ -n "${target//[[:space:]]/}" ]] || { echo 'lean-cache-run: empty module target is forbidden' >&2; exit 2; }
  done
fi
if [[ "$1" == --build && $# == 1 && "${FULL_BUILD:-0}" != 1 ]]; then
  echo 'full build requires explicit FULL_BUILD=1; pass nonempty module targets for a scoped build' >&2
  exit 2
fi
if [[ "$1" == --build && $# == 1 && "${STRATALINT_WARM_DONOR:-0}" == 1 ]]; then
  if [[ "$(git symbolic-ref --quiet --short HEAD)" != dev ||
        ! "$(git rev-parse --git-dir)" -ef "$(git rev-parse --git-common-dir)" ]]; then
    echo 'lean-cache-run: only the dev main checkout may publish Lake artifacts' >&2
    exit 2
  fi
  if ! warm_status="$(git status --porcelain --untracked-files=normal)" || [[ -n "$warm_status" ]]; then
    echo 'lean-cache-run: warm publication requires a clean dev checkout' >&2
    exit 2
  fi
  # Explicit full warming can build the initial seed when no Release exists.
  export LAKE_ARTIFACT_CACHE=true LAKE_RESTORE_ARTIFACTS=true STRATALINT_ACCEPT_COLD_BUILD=1
fi
if [[ "$1" == --build-report-modules && ( "${FULL_BUILD:-0}" != 1 || $# != 2 || ! -f "$2" ) ]]; then
  echo 'lean-cache-run: --build-report-modules requires FULL_BUILD=1 and a report module list' >&2
  exit 2
fi
if [[ ( "$1" == --build || "$1" == --build-report-modules || "$1" == --build-report-scope ) && "${LEAN_SKIP_LOCK:-0}" != 1 ]]; then
  # All linked worktrees share this Git directory. Keep the descriptor open
  # through cache preparation and every build phase; never unlink the lock file.
  lean_common_dir="$(git rev-parse --path-format=absolute --git-common-dir)"
  exec 9>>"$lean_common_dir/stratalint-lean-build.lock"
  python3 - <<'PY'
import fcntl
import sys

try:
    try:
        fcntl.flock(9, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        print("lean-cache-run: waiting for another Lean build to finish", file=sys.stderr, flush=True)
        fcntl.flock(9, fcntl.LOCK_EX)
except KeyboardInterrupt:
    raise SystemExit(130)
PY
fi
# Lake checks each pinned Git dependency with `git diff --exit-code HEAD`.
# Compare with disposable indexes so Git can refresh restored stat data without
# rewriting the dependency's index. Required writes still use the native index.
reader_git="$ROOT/tools/scripts/worktree/lean-git/git"
[[ -x "$reader_git" ]] || { echo 'lean-cache-run: reader Git adapter is absent' >&2; exit 2; }
if [[ -z "${STRATALINT_LEAN_READER_GIT:-}" ]]; then
  native_git="$(command -v git)" || { echo 'lean-cache-run: git is required' >&2; exit 2; }
  [[ "$native_git" == /* ]] || native_git="$PWD/$native_git"
  export STRATALINT_LEAN_READER_GIT="$native_git"
fi
export PATH="$(dirname "$reader_git"):$PATH"
# Keep optional refresh disabled outside the adapter's private-index comparisons.
# Append to, rather than replace, caller configuration.
git_config_count="${GIT_CONFIG_COUNT:-0}"
[[ "$git_config_count" =~ ^[0-9]+$ ]] || { echo 'lean-cache-run: invalid GIT_CONFIG_COUNT' >&2; exit 2; }
while [[ ${#git_config_count} -gt 1 && "$git_config_count" == 0* ]]; do
  git_config_count="${git_config_count#0}"
done
# Git accepts a signed int count; leave room for the appended entry.
if [[ ${#git_config_count} -gt 10 ]] || (( 10#$git_config_count >= 2147483647 )); then
  echo 'lean-cache-run: GIT_CONFIG_COUNT cannot be extended' >&2
  exit 2
fi
export "GIT_CONFIG_KEY_${git_config_count}=diff.autoRefreshIndex"
export "GIT_CONFIG_VALUE_${git_config_count}=false"
export GIT_CONFIG_COUNT="$((git_config_count + 1))"
if [[ "$1" == --prebuilt ]]; then
  export STRATALINT_LEAN_PRODUCER_DLL="${STRATALINT_LEAN_PRODUCER_DLL:-$ROOT/tools/StrataLint.Lean/bin/Release/net10.0/StrataLint.Lean.dll}"
fi
if [[ -n "${STRATALINT_LEAN_PRODUCER_DLL:-}" ]]; then
  [[ "$STRATALINT_LEAN_PRODUCER_DLL" == /* && -f "$STRATALINT_LEAN_PRODUCER_DLL" ]] || { echo 'lean-cache-run: candidate producer DLL is absent' >&2; exit 2; }
  cli=(dotnet "$STRATALINT_LEAN_PRODUCER_DLL")
else
  # Reused MSBuild nodes can hold these output pipes after the producer exits.
  export MSBUILDDISABLENODEREUSE=1
  cli=(dotnet run --project "$ROOT/tools/StrataLint.Lean/StrataLint.Lean.csproj" --configuration Release --)
fi
if [[ "$1" == --prebuilt ]]; then
  shift
  [[ $# -gt 0 ]] || { echo 'lean-cache-run: --prebuilt requires a command' >&2; exit 2; }
  exec "${cli[@]}" with-cache-reader --prebuilt -- python3 -B \
    "$ROOT/tools/lean-inspector/native.py" prebuilt-workspace "$ROOT" "$@"
fi
donor=()
[[ -z "${STRATALINT_LEAN_CACHE_DONOR_REPOSITORY:-}" ]] || donor=(--donor-repository "$STRATALINT_LEAN_CACHE_DONOR_REPOSITORY")
if [[ "$1" == --build-report-scope ]]; then
  [[ $# == 2 && -n "$2" ]] || { echo 'lean-cache-run: scoped preparation requires report roots' >&2; exit 2; }
  # One writer owns dependency admission, discovery and compilation for this scope.
  exec "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- python3 -B \
    "$ROOT/tools/lean-inspector/build_inputs.py" compile-scope-with-writer --targets "$2"
fi
if [[ "$1" == --build-report-modules ]]; then
  exec "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error \
    -d "$ROOT/tools/lean-inspector-reg" script run leanInspector/compileReportModules "$2"
fi
if [[ "$1" == --build ]]; then
  shift
  if [[ -n "${TRURETURING_LAKE_BUILD_PLAN:-}" ]]; then
    plan_file="$(mktemp)"
    if "$TRURETURING_LAKE_BUILD_PLAN" "$ROOT" -- "$@" >"$plan_file"; then
      exec 8<"$plan_file"
      rm -f "$plan_file"
    else
      plan_status=$?
      rm -f "$plan_file"
      exit "$plan_status"
    fi
    # The planner emits one NUL-terminated argv per workspace with an empty separator.
    groups_run=0
    lake_args=()
    while IFS= read -r -d '' argument <&8; do
      if [[ -n "$argument" ]]; then
        lake_args+=("$argument")
      else
        [[ ${#lake_args[@]} -gt 0 ]] || { echo 'lean-cache-run: empty Lake invocation' >&2; exit 2; }
        "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error "${lake_args[@]}" 8<&-
        groups_run=$((groups_run + 1))
        lake_args=()
      fi
    done
    [[ $groups_run -gt 0 && ${#lake_args[@]} -eq 0 && -z "$argument" ]] || { echo 'lean-cache-run: incomplete Lake invocation' >&2; exit 2; }
    exit 0
  fi
  root_targets=() impl_targets=() reg_targets=() downstream_targets=()
  for target in "$@"; do
    case "$target" in
      LeanInformationAuditRegTests*|LeanInformationAuditRegAnalysis*|+LeanInformationAuditReg*|regInspector/*|@regInspector|@regInspector/*|@regInspector:*) downstream_targets+=("$target") ;;
      Reg|Reg.*|Reg:*|+Reg|+Reg.*|reg/*|@reg|@reg/*|@reg:*) reg_targets+=("$target") ;;
      LeanInformationAudit*|+LeanInformationAudit*|leanInspector/*|leanInspectorInterface/*|@leanInspector|@leanInspector/*|@leanInspector:*|@leanInspectorInterface|@leanInspectorInterface/*|@leanInspectorInterface:*) impl_targets+=("$target") ;;
      *) root_targets+=("$target") ;;
    esac
  done
  if [[ $# == 0 || ${#root_targets[@]} != 0 ]]; then
    "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error build ${root_targets[@]+"${root_targets[@]}"}
  fi
  # The downstream workspace already includes the Inspector package. Build
  # shared program targets in one native graph when both layers are selected.
  if [[ ${#downstream_targets[@]} != 0 && ${#impl_targets[@]} != 0 ]]; then
    downstream_targets+=("${impl_targets[@]}")
    impl_targets=()
  fi
  if [[ $# == 0 || ${#impl_targets[@]} != 0 ]]; then
    "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error -d "$ROOT/tools/lean-inspector" build ${impl_targets[@]+"${impl_targets[@]}"}
  fi
  if [[ ${#reg_targets[@]} != 0 || ( $# == 0 && -f "$ROOT/Reg/lakefile.toml" ) ]]; then
    "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error -d "$ROOT/Reg" build ${reg_targets[@]+"${reg_targets[@]}"}
  fi
  if [[ ${#downstream_targets[@]} != 0 || $# == 0 ]]; then
    "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- lake --log-level=error -d "$ROOT/tools/lean-inspector-reg" build ${downstream_targets[@]+"${downstream_targets[@]}"}
  fi
  exit 0
fi
exec "${cli[@]}" with-cache-reader ${donor[@]+"${donor[@]}"} -- "$@"
