#!/bin/bash
set -euo pipefail

SCRIPT_DIRECTORY="$(dirname "${BASH_SOURCE[0]}")"
ROOT="$(cd "$SCRIPT_DIRECTORY/../.." && pwd -P)"
project_identity=false
if [[ "${1:-}" == "--project-assembly" ]]; then
  shift
  [[ "${1:-}" == *.csproj ]] || { echo "--project-assembly requires a test project" >&2; exit 2; }
  project_identity=true
fi
restore_args=()
[[ "${CI_DOTNET_PREPARED:-0}" != 1 ]] || restore_args=(--no-restore)
evidence_prepared="${CI_DOTNET_EVIDENCE_PREPARED:-0}"
# Only this CI entry's projects were restored. Test-created projects retain
# their own restore behavior and execution/hang budgets.
unset CI_DOTNET_PREPARED
unset CI_DOTNET_EVIDENCE_PREPARED

SOLUTION="$ROOT/tools/StrataLint.sln"
requested_target="${1:-}"
test_target="${requested_target:-$SOLUTION}"
if [[ "$test_target" == -* ]]; then test_target="$SOLUTION"; fi

filtered=false
filter_args=()
other_args=()
test_options=("$@")
if [[ "$requested_target" != -* && $# -gt 0 ]]; then test_options=("${@:2}"); fi
for ((index=0; index<${#test_options[@]}; index++)); do
  argument="${test_options[index]}"
  case "$argument" in
    --filter)
      filtered=true
      index=$((index + 1))
      filter_args=(--filter "${test_options[index]:-}")
      ;;
    --filter=*)
      filtered=true
      filter_args=(--filter "${argument#--filter=}")
      ;;
    --no-build|--no-restore) ;; # Issued projects already have binaries.
    --) other_args+=("$argument"); break ;;
    *) other_args+=("$argument") ;;
  esac
done

ENGINEERING_TEST=tools/tests/StrataLint.Engineering.Tests/StrataLint.Engineering.Tests.csproj
EVIDENCE_TEST=tools/tests/StrataLint.TestEvidence.Tests/StrataLint.TestEvidence.Tests.csproj
published_project=
published_solution=false

solution_has_project() {
  local relative_path="${1#tools/}"
  [[ "$solution_text" == *", \"${relative_path//\//\\}\", "* ]]
}

# The physical solution distinguishes the retired layout from earlier releases
# and source-only fixtures. Match the caller's actual path, including parents
# that no longer exist for a retired project.
if [[ "$project_identity" == false && -f "$SOLUTION" ]]; then
  case "${requested_target##*/}" in
    StrataLint.sln|StrataLint.Engineering.Tests.csproj|StrataLint.TestEvidence.Tests.csproj)
      selected="$(python3 -c 'import os, sys; print(os.path.realpath(sys.argv[1]))' "$test_target")"
      ;;
    *) selected= ;;
  esac
  if [[ ( -z "$requested_target" || "$requested_target" == -* ) && "$(pwd -P)" == "$ROOT/tools" ]]; then
    selected="$SOLUTION"
  fi
  case "$selected" in
    "$SOLUTION")
      solution_text="$(< "$SOLUTION")"
      if ! solution_has_project "$ENGINEERING_TEST" || ! solution_has_project "$EVIDENCE_TEST"; then
        published_solution=true
      fi
      ;;
    "$ROOT/$ENGINEERING_TEST"|"$ROOT/$EVIDENCE_TEST")
      solution_text="$(< "$SOLUTION")"
      if ! solution_has_project "${selected#"$ROOT/"}"; then
        published_project="${selected#"$ROOT/"}"
      fi
      ;;
  esac
fi

run_admission() (
  profile="$ROOT/Meta/admission-solution-projects"
  if [[ ! -e "$ROOT/Meta/tools-release.json" && ! -e "$profile" && ! -L "$profile" ]]; then
    profile="$ROOT/.github/admission-projects"
  fi
  if [[ ! -f "$profile/mise.toml" ]]; then
    printf 'Missing Admission project-test profile: %s\n' "$profile/mise.toml" >&2
    exit 2
  fi

  # Use the selected pin in isolation from ancestor and user tool declarations.
  # Invoke the installed binary directly so it runs in the original directory.
  export MISE_CEILING_PATHS="${profile%/*}" MISE_OVERRIDE_CONFIG_FILENAMES=mise.toml
  export MISE_GLOBAL_CONFIG_FILE="$profile/mise.toml" MISE_SYSTEM_CONFIG_FILE="$profile/mise.toml"
  tool=http:trureturing-admission
  selected_version="$(mise --quiet -C "$profile" current "$tool")"
  if [[ -z "$selected_version" ]]; then
    printf 'Admission project-test profile does not select %s: %s\n' "$tool" "$profile/mise.toml" >&2
    exit 2
  fi
  mise --quiet -C "$profile" install "$tool"
  install_directory="$(mise --quiet -C "$profile" where "$tool")"
  exec "$install_directory/trureturing-admission" "$@"
)

if [[ -n "$published_project" ]]; then
  if [[ ${#other_args[@]} -gt 0 ]]; then
    printf 'Unsupported option for a published project test: %s\n' "${other_args[0]}" >&2
    exit 2
  fi
  run_admission project-test "$published_project" ${filter_args[@]+"${filter_args[@]}"}
  exit 0
fi

if [[ -n "${TEST_RESULTS_DIRECTORY:-}" ]]; then
  mkdir -p "$TEST_RESULTS_DIRECTORY"
  RESULTS_DIRECTORY="$(mktemp -d "$TEST_RESULTS_DIRECTORY/invocation.XXXXXXXX")"
else
  RESULTS_DIRECTORY="$(mktemp -d "${TMPDIR:-/tmp}/stratalint-test-results.XXXXXXXX")"
fi
completed=0

finish() {
  local rc="$1"
  # Bash 3.2 reports zero to an EXIT trap after a nounset expansion error. The
  # completion marker keeps that shell-level failure fail-closed.
  if [[ "$rc" -eq 0 && "$completed" -ne 1 ]]; then
    rc=1
  fi
  trap - EXIT
  if [[ -z "${TEST_RESULTS_DIRECTORY:-}" ]]; then rm -rf -- "$RESULTS_DIRECTORY"; fi
  exit "$rc"
}
trap 'finish "$?"' EXIT

dotnet test "$@" ${restore_args[@]+"${restore_args[@]}"} --configuration Release --verbosity normal -p:RestoreLockedMode=true -nr:false \
  --logger 'trx;LogFilePrefix=canonical' --results-directory "$RESULTS_DIRECTORY"

if [[ "$published_solution" == true ]]; then
  run_admission solution-project-tests --results-directory "$RESULTS_DIRECTORY" --candidate-products "$ROOT/tools/StrataLint.TestEvidence/bin/Release/net10.0" ${filter_args[@]+"${filter_args[@]}"}
fi

# The selected test project may not build the evidence validator. A caller that
# already built the complete solution can carry that fact across project runs.
if [[ "$evidence_prepared" != 1 ]]; then
  dotnet build "$ROOT/tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj" --configuration Release \
    ${restore_args[@]+"${restore_args[@]}"} -p:RestoreLockedMode=true -nr:false -nologo --verbosity quiet
fi

OWNER_ASSEMBLY_ARGS=()
if [[ "$project_identity" == true ]]; then
  # The standalone producer has no consumer engineering-project registry.
  owner_assembly="$(dotnet msbuild "$test_target" -nologo -p:Configuration=Release -getProperty:AssemblyName)"
  [[ -n "$owner_assembly" ]] || { echo "test project has no assembly identity" >&2; exit 2; }
  OWNER_ASSEMBLY_ARGS=(--required-assembly "$owner_assembly")
else
  owner_assemblies="$(dotnet run \
    --project "$ROOT/tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj" \
    --configuration Release --no-build --no-launch-profile -- \
    list-test-owner-assemblies --repository "$ROOT" --target "$test_target" --filtered "$filtered")"
  while IFS= read -r owner_assembly; do
    [[ -n "$owner_assembly" ]] || continue
    OWNER_ASSEMBLY_ARGS+=(--required-assembly "$owner_assembly")
  done <<< "$owner_assemblies"
fi

dotnet run \
  --project "$ROOT/tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj" \
  --configuration Release --no-build --no-launch-profile -- \
  verify-trx --results-directory "$RESULTS_DIRECTORY" \
  ${OWNER_ASSEMBLY_ARGS[@]+"${OWNER_ASSEMBLY_ARGS[@]}"}

completed=1
