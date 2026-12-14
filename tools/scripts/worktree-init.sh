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
test -s Meta/worktree-allocator/mise.toml || { echo "missing Meta/worktree-allocator/mise.toml" >&2; exit 2; }
selection=exact
if [[ "${WORKTREE_REUSE_ANY:-0}" == 1 ]]; then selection=any; fi
export MISE_ACTIVATE_AGGRESSIVE=1
exec mise -C Meta/worktree-allocator exec http:chrono-worktree -- chrono-worktree allocate \
  --host-root "$ROOT" --kind "$KIND" --name "$NAME" --path "$TARGET" --base "$BASE" \
  --selection "$selection" --allow-low-disk "$ALLOW_LOW_DISK" \
  --identity-env WORKTREE_AGENT_ID --identity-env CODEX_THREAD_ID=codex \
  --identity-env CODEX_SESSION_ID=codex --identity-env CLAUDE_CODE_SESSION_ID=claude
