#!/bin/bash
# Usage: rework.sh LANE PR NEXTROUND WORKTREE OLDHEAD RW MW [REWORK_SPEC.json]
set -uo pipefail
command -v python3 >/dev/null 2>&1 || { printf 'CHAIN_TOOL_MISSING python3\n' >&2; exit 12; }
. "$(dirname "$0")/../pipeline/common.sh" || exit 12
chain_dir="$OP_PYTHON/chains"
python3 "$chain_dir/runtime.py" rework "$@"
rc=$?
printf 'CHAIN_EXIT=%s\n' "$rc"
exit "$rc"
