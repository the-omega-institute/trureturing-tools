#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
KIND="${1-}"
NAME="${2-}"
TARGET="${3-}"
BASE="${4-origin/dev}"
ALLOW_LOW_DISK="${5-0}"

[[ -n "$KIND" ]] || { echo "WORKTREE_INIT_MISSING_KIND" >&2; exit 64; }
[[ -n "$NAME" ]] || { echo "WORKTREE_INIT_MISSING_NAME" >&2; exit 65; }
[[ -n "$TARGET" ]] || { echo "WORKTREE_INIT_MISSING_TARGET" >&2; exit 66; }
[[ -n "$BASE" ]] || { echo "WORKTREE_INIT_MISSING_BASE" >&2; exit 67; }
[[ "$ALLOW_LOW_DISK" == 0 || "$ALLOW_LOW_DISK" == 1 ]] || { echo "WORKTREE_INIT_INVALID_ALLOW_LOW_DISK" >&2; exit 64; }
[[ $# -le 5 ]] || { echo "WORKTREE_INIT_UNEXPECTED_ARGUMENT" >&2; exit 64; }

cd "$ROOT"
check_creation_disk() {
  local status
  local profile="$ROOT/Meta/worktree-allocator/disk" backend=http:chrono-worktree
  case "$(uname -s)/$(uname -m)" in
    Darwin/arm64|Linux/aarch64|Linux/x86_64) ;;
    *) profile="$profile/source"; backend=cargo:chrono-harness/chrono-harness-worktree ;;
  esac
  [[ -f "$profile/mise.toml" ]] || { echo "HOST_CLEANUP_FAILED missing disk profile $profile" >&2; return 1; }
  if MISE_ACTIVATE_AGGRESSIVE=1 mise -C "$profile" exec "$backend" -- /usr/bin/env -C "$ROOT" \
    chrono-worktree check-disk --minimum-available-percent 5 \
    --low-disk-remedy 'run make clean-all FORCE=1 or explicitly pass ALLOW_LOW_DISK=1' \
    --allow-low-disk "$ALLOW_LOW_DISK" --reuse-any "${WORKTREE_REUSE_ANY:-0}" --path "$ROOT" --path "$TARGET"; then
    return 0
  else
    status=$?
    [[ "$status" == 78 ]] || return "$status"
    export WORKTREE_REQUIRE_DISK_CHECK=1
  fi
}
unset WORKTREE_REQUIRE_DISK_CHECK
notify_on_refusal() {
  local disk_status
  if check_creation_disk; then
    :
  else
    disk_status=$?
    make --no-print-directory -C "$ROOT" worktree-maintenance-notify >/dev/null || true
    exit "$disk_status"
  fi
}
notify_on_refusal

creation_arguments=()
if [[ "${WORKTREE_REUSE_ANY:-0}" == 1 ]]; then creation_arguments+=(--reuse-any); fi

if [[ -f "$ROOT/tools/scripts/maintenance_log.py" ]]; then
  if [[ -n "${TRURETURING_MAINTENANCE_RUN_ID:-}" ]]; then
    export TRURETURING_MAINTENANCE_PARENT_RUN_ID="$TRURETURING_MAINTENANCE_RUN_ID"
  fi
  unset TRURETURING_MAINTENANCE_RUN_ID
  export TRURETURING_MAINTENANCE_SCRIPT=worktree-init
  export TRURETURING_MAINTENANCE_REPOSITORY="$ROOT"
fi
exec dotnet run \
  --project tools/StrataLint.Cli/StrataLint.Cli.csproj \
  --configuration Release \
  -- \
  worktree \
  --kind "$KIND" \
  --name "$NAME" \
  --path "$TARGET" \
  --base "$BASE" \
  ${creation_arguments[@]+"${creation_arguments[@]}"}
