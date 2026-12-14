#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
BASE_REF="origin/dev"
FORCE=0
LANES_ONLY=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --base)
      [[ $# -ge 2 ]] || { echo "clean-lanes.sh: --base requires a value" >&2; exit 2; }
      BASE_REF="$2"
      shift 2
      ;;
    --force)
      [[ "$FORCE" == "0" ]] || { echo "clean-lanes.sh: duplicate --force" >&2; exit 2; }
      FORCE=1
      shift
      ;;
    --lanes-only)
      [[ "$LANES_ONLY" == "0" ]] || { echo "clean-lanes.sh: duplicate --lanes-only" >&2; exit 2; }
      LANES_ONLY=1
      shift
      ;;
    *)
      echo "clean-lanes.sh: unknown argument '$1'" >&2
      exit 2
      ;;
  esac
done

cd "$ROOT"
test -s Meta/clean-lanes/mise.toml || { echo "missing Meta/clean-lanes/mise.toml" >&2; exit 2; }

arguments=(clean-lanes --host-root "$ROOT" --base refs/remotes/origin/dev --report-base "$BASE_REF")
if [[ "$FORCE" == 1 ]]; then arguments+=(--force); fi

cleanup() {
  mise --quiet -C Meta/clean-lanes exec cargo:chrono-harness/chrono-harness-worktree -- chrono-worktree "${arguments[@]}"
}

status=0
if [[ "$LANES_ONLY" == 1 ]]; then
  # The parent cleanup command uses this scope label in its combined report.
  command -v jq >/dev/null || { echo "clean-lanes: jq is required" >&2; exit 2; }
  cleanup | jq -c 'if .event == "clean_lanes_summary" then .scope = "lanes_only" else . end' || status=$?
else
  cleanup || status=$?
fi
make --no-print-directory worktree-pending >/dev/null || :
exit "$status"
