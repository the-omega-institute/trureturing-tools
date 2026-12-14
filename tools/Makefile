SHELL := /bin/bash
.DEFAULT_GOAL := help

# Remove Make's leading list separator without collapsing spaces in the source path.
tools_makefile_hash := \#
HERE := $(shell tools_makefile="$(MAKEFILE_LIST)"; cd "$$(dirname "$${tools_makefile$(tools_makefile_hash) }")" && pwd -P)
BASE ?= origin/dev
REPOSITORY ?= $(HERE)/..
CLEAN_MIN_AGE_HOURS ?= 24
CLEAN_CODEX_HOME ?= $(if $(CODEX_HOME),$(CODEX_HOME),$(HOME)/.codex)
CLEAN_SSHX_HOME ?= $(if $(SSHX_HOME),$(SSHX_HOME),$(HOME)/.sshx)
CLEAN_TMP_ROOT ?=
FORCE ?= 0
VERBOSE ?= 0
# .NET processes started from these targets create no diagnostic pipes or sockets.
export DOTNET_EnableDiagnostics ?= 0
TEST_PROJECT ?= $(HERE)/StrataLint.sln
SELECTED_TEST_PROJECT = $(if $(filter tools/%,$(TEST_PROJECT)),$(HERE)/../$(TEST_PROJECT),$(TEST_PROJECT))
CI_NO_RESTORE = $(if $(filter 1,$(CI_DOTNET_PREPARED)),--no-restore,)
TEST_FILTER ?=
FILEMAP_SCOPE ?=
FILEMAP_PRODUCER ?=
SEED_EXPORT ?= automatic
INHERITED_DOTNET_ROOT := $(DOTNET_ROOT)
RESOLVED_DOTNET_ROOT = $(if $(strip $(INHERITED_DOTNET_ROOT)),$(INHERITED_DOTNET_ROOT),$(shell export DOTNET_EnableDiagnostics="$(DOTNET_EnableDiagnostics)"; sdk_version="$$(cd "$(REPOSITORY)" && dotnet --version)"; dotnet --list-sdks | awk -v version="$$sdk_version" '$$1 == version { path = $$0; sub(/^[^[]*\[/, "", path); sub(/\]$$/, "", path); sub(/\/sdk$$/, "", path); print path; exit }'))
CHECK_FAST_FILTER := FullyQualifiedName~StrataLint.Tests.CapacityAuditCommandTests|FullyQualifiedName~StrataLint.ArchitectureTests.RepositoryIoAccessPolicyTests|FullyQualifiedName~StrataLint.ArchitectureTests.BannedApiCoverageTests|FullyQualifiedName=StrataLint.WorkflowScript.Tests.MakeWorkflowTests.CheckFastFilterIsNonEmptyAndPinsRequiredRepositoryChecks
.PHONY: research-readouts research-readouts-test compiled-dependencies compiled-dependencies-test help dotnet check-fast test selftest compiled-judge-test compile-proof filemap-conform capacity-audit update-renderer-contract clean-lanes clean-all worktree-maintenance-install worktree-maintenance-uninstall worktree-maintenance-notify worktree-maintenance-run worktree-maintenance-status

worktree-maintenance-install:
	@python3 -B "$(HERE)/scripts/worktree/worktree_maintenance.py" --source "$(REPOSITORY)" $(patsubst worktree-maintenance-%,%,$@)

worktree-maintenance-uninstall:
	@python3 -B "$(HERE)/scripts/worktree/worktree_maintenance.py" --source "$(REPOSITORY)" $(patsubst worktree-maintenance-%,%,$@)

worktree-maintenance-notify:
	@python3 -B "$(HERE)/scripts/worktree/worktree_maintenance.py" --source "$(REPOSITORY)" $(patsubst worktree-maintenance-%,%,$@)

worktree-maintenance-run:
	@python3 -B "$(HERE)/scripts/worktree/worktree_maintenance.py" --source "$(REPOSITORY)" $(patsubst worktree-maintenance-%,%,$@)

worktree-maintenance-status:
	@python3 -B "$(HERE)/scripts/worktree/worktree_maintenance.py" --source "$(REPOSITORY)" $(patsubst worktree-maintenance-%,%,$@)

help:
	@printf '%s\n' 'make -C tools worktree-maintenance-install  Install one clone-local launchd/systemd user maintenance service' 'make -C tools worktree-maintenance-notify   Queue a maintenance event without waiting' 'make -C tools worktree-maintenance-run      Run one exclusive maintenance sweep' 'make -C tools worktree-maintenance-status   Read service, result and pending-event state' 'make -C tools worktree-maintenance-uninstall  Remove the clone-local user service' 'make -C tools help                         Show this target list' 'make -C tools compiled-dependencies <request.json  Build and read a finite compiled declaration domain; DEPENDENCY_NO_BUILD=1 reports unverified/missing artifacts' 'make -C tools compiled-dependencies-test   Finite dependency graph and missing-state protocol tests' 'make -C tools research-readouts AS_OF=UTC [ISSUES="N N"]  Recompute issue-backed research readings; stdin snapshots when ISSUES is absent' 'make -C tools research-readouts-test       Strict preregistration, score and five-mode tests' 'make -C tools filemap-conform [FILEMAP_SCOPE=path | FILEMAP_PRODUCER=name]  Build and run standalone FileMap' 'make -C tools dotnet [DOTNET_PROJECT=tools/path.csproj]  Restore and build the selected project or full solution with warnings as errors' 'make -C tools compiled-judge-test          Run the compiled judge regressions in a consumer checkout' 'make -C tools check-fast                   Run the required fast repository structure checks' 'make -C tools test                         Run the full .NET harness test suite' 'make -C tools compile-proof PROOF=capability-proof|banned-api-proof  Verify one expected compiler rejection' 'make -C tools selftest                     Run deterministic StrataLint selftest' 'make -C tools capacity-audit [REPOSITORY=path]  Audit the current git index against repository capacity limits' 'make -C tools update-renderer-contract     Update the fixed synthetic renderer contract' 'make -C tools clean-lanes [BASE=origin/dev] [FORCE=1]  Preview (dry-run) registered worktrees older than 6h by HEAD committer time; FORCE=1 executes. Strictly newer/equal trees are retained; dirty or unfinished bytes may be discarded by native forced removal and branch refs remain. Main and identity protection stay in force.' 'make -C tools clean-all [FORCE=1] [CLEAN_MIN_AGE_HOURS=24] [VERBOSE=1]  Preview Codex, sshx, temporary artifacts and sibling worktree remnants (24h default), plus registered worktrees (HEAD commit age strictly greater than 6h); FORCE=1 deletes; optional CLEAN_CODEX_HOME, CLEAN_SSHX_HOME, CLEAN_TMP_ROOT'

dotnet:
	@/bin/bash "$(HERE)/scripts/dotnet-build.sh" "$${DOTNET_PROJECT}"
dotnet: export DOTNET_PROJECT := $(value DOTNET_PROJECT)

filemap-conform:
	@set -e; cd "$(REPOSITORY)"; dotnet build "$(HERE)/StrataLint.FileMap/StrataLint.FileMap.csproj" $(CI_NO_RESTORE) --configuration Release -p:RestoreLockedMode=true -nr:false -nologo --verbosity quiet; args=(); if test -n "$$FILEMAP_SCOPE"; then args+=(--scope "$$FILEMAP_SCOPE"); fi; if test -n "$$FILEMAP_PRODUCER"; then args+=(--producer-write-set "$$FILEMAP_PRODUCER"); fi; dotnet "$(HERE)/StrataLint.FileMap/bin/Release/net10.0/StrataLint.FileMap.dll" "$${args[@]}"
filemap-conform: export FILEMAP_SCOPE := $(value FILEMAP_SCOPE)
filemap-conform: export FILEMAP_PRODUCER := $(value FILEMAP_PRODUCER)

check-fast:
	@/bin/bash "$(HERE)/scripts/dotnet-test.sh" "$(HERE)/StrataLint.sln" --filter "$(CHECK_FAST_FILTER)"

test:
	@/bin/bash "$(HERE)/scripts/dotnet-test.sh" "$(SELECTED_TEST_PROJECT)" $(if $(TEST_FILTER),--filter "$(TEST_FILTER)",)
test: export DOTNET_ROOT := $(RESOLVED_DOTNET_ROOT)

compiled-judge-test:
	@cd "$(REPOSITORY)" && /bin/bash "$(HERE)/scripts/compiled-judge-test.sh"

compile-proof:
	@test "$(PROOF)" = capability-proof -o "$(PROOF)" = banned-api-proof || { echo "PROOF must be capability-proof or banned-api-proof" >&2; exit 2; }; cd "$(REPOSITORY)" && dotnet build "$(HERE)/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj" $(CI_NO_RESTORE) --configuration Release -p:RestoreLockedMode=true -nr:false -nologo --verbosity quiet && dotnet "$(HERE)/StrataLint.TestEvidence/bin/Release/net10.0/StrataLint.TestEvidence.dll" compile-proof "$(PROOF)"

selftest:
	@/bin/bash "$(HERE)/scripts/stratalint-selftest.sh"

capacity-audit: export CAPACITY_AUDIT_REPOSITORY := $(REPOSITORY)
capacity-audit: export CAPACITY_AUDIT_HERE := $(HERE)
capacity-audit:
	@set -u; result() { printf 'CAPACITY_AUDIT_RESULT exit=%s reason=%s\n' "$$1" "$$2"; exit "$$1"; }; repository="$${CAPACITY_AUDIT_REPOSITORY-}"; project="$${CAPACITY_AUDIT_HERE-}/StrataLint.Cli/StrataLint.Cli.csproj"; test -n "$$repository" || result 2 missing-repository; test -f "$$project" || result 2 missing-cli-project; git -C "$$repository" rev-parse --is-inside-work-tree >/dev/null 2>&1 || result 2 invalid-repository; cd "$$repository" || result 2 repository-unavailable; build_status=0; build_output="$$(dotnet build "$$project" --configuration Release --nologo 2>&1)" || build_status=$$?; if test "$$build_status" -ne 0; then printf '%s\n' "$$build_output"; result 2 build-failed; fi; audit_status=0; audit_output="$$(dotnet run --project "$$project" --configuration Release --no-build --no-restore --no-launch-profile -- capacity-audit 2>&1)" || audit_status=$$?; test -z "$$audit_output" || printf '%s\n' "$$audit_output"; case "$$audit_status" in 0) result 0 clean ;; 1) printf '%s\n' "$$audit_output" | grep -q '^CAPACITY_AUDIT ' && result 1 capacity-violation; result 2 unattributed-policy-exit ;; 2) printf '%s\n' "$$audit_output" | grep -q '^INFRASTRUCTURE_FAILURE capacity-audit:' && result 2 cli-infrastructure-failure; result 2 launcher-failed ;; *) result 2 launcher-failed ;; esac

update-renderer-contract:
	@/bin/bash "$(HERE)/scripts/update-renderer-contract.sh"

clean-lanes: export CLEAN_LANES_BASE := $(value BASE)
clean-lanes: export CLEAN_LANES_FORCE := $(if $(filter command line,$(origin FORCE)),$(value FORCE),0)
clean-lanes: export CLEAN_LANES_MAKE := $(MAKE)
clean-lanes:
	@cd "$(HERE)/.." || exit 1; \
	test -s Meta/clean-lanes/mise.toml || { echo 'missing Meta/clean-lanes/mise.toml' >&2; exit 2; }; \
	args=(--host-root "$$PWD" --base refs/remotes/origin/dev --report-base "$$CLEAN_LANES_BASE"); \
	case "$$CLEAN_LANES_FORCE" in 0) ;; 1) args+=(--force);; *) echo 'FORCE must be 0 or 1' >&2; exit 2;; esac; \
	status=0; mise --quiet -C Meta/clean-lanes exec cargo:chrono-harness/chrono-harness-worktree -- chrono-worktree clean-lanes "$${args[@]}" || status=$$?; \
	"$$CLEAN_LANES_MAKE" --no-print-directory worktree-pending >/dev/null || :; \
	exit "$$status"

clean-all:
	@args=(clean --repository "$$HOST_CLEAN_REPOSITORY" --base "$$HOST_CLEAN_BASE" --min-age-hours "$$HOST_CLEAN_MIN_AGE_HOURS" --codex-home "$$HOST_CLEAN_CODEX_HOME" --sshx-home "$$HOST_CLEAN_SSHX_HOME"); case "$$HOST_CLEAN_FORCE" in 0) ;; 1) args+=(--delete);; *) echo 'FORCE must be 0 or 1' >&2; exit 64;; esac; case "$$HOST_CLEAN_VERBOSE" in 0) ;; 1) args+=(--verbose);; *) echo 'VERBOSE must be 0 or 1' >&2; exit 64;; esac; if test -n "$$HOST_CLEAN_TMP_ROOT"; then args+=(--tmp-root "$$HOST_CLEAN_TMP_ROOT"); fi; exec python3 -B "$(HERE)/scripts/host-cleanup.py" "$${args[@]}"
clean-all: export HOST_CLEAN_REPOSITORY := $(REPOSITORY)
clean-all: export HOST_CLEAN_BASE := $(value BASE)
clean-all: export HOST_CLEAN_MIN_AGE_HOURS := $(value CLEAN_MIN_AGE_HOURS)
clean-all: export HOST_CLEAN_CODEX_HOME := $(CLEAN_CODEX_HOME)
clean-all: export HOST_CLEAN_SSHX_HOME := $(CLEAN_SSHX_HOME)
clean-all: export HOST_CLEAN_TMP_ROOT := $(value CLEAN_TMP_ROOT)
clean-all: export HOST_CLEAN_FORCE := $(value FORCE)
clean-all: export HOST_CLEAN_VERBOSE := $(value VERBOSE)

unexport REQUESTS

readouts_config := $(HERE)/consumer/research-readouts

research-readouts: export READOUT_AS_OF := $(value AS_OF)
research-readouts: export READOUT_ISSUES := $(value ISSUES)
research-readouts:
	@config="$(readouts_config)"; \
	if [[ -f "$(HERE)/../.config/mise/conf.d/research-readouts.toml" ]]; then config="$(HERE)/.."; fi; \
	exec mise -C "$$config" exec http:trureturing-research-readouts -- trureturing-research-readouts --as-of "$$READOUT_AS_OF"

# Older host pins provide only the product. The Tools release also pins its contract runner.
research-readouts-test:
	@mise -C "$(readouts_config)" exec http:trureturing-research-readouts -- trureturing-research-readouts-test

compiled_dependencies_config := $(HERE)/consumer/compiled-dependencies

compiled-dependencies: export DEPENDENCY_NO_BUILD := $(if $(value DEPENDENCY_NO_BUILD),$(value DEPENDENCY_NO_BUILD),0)
compiled-dependencies:
	@args=(); \
	case "$${DEPENDENCY_NO_BUILD}" in 0) ;; 1) args+=(--no-build);; *) echo 'DEPENDENCY_NO_BUILD must be 0 or 1' >&2; exit 2;; esac; \
	config="$(compiled_dependencies_config)"; \
	if [[ -f "$(HERE)/../.config/mise/conf.d/compiled-dependencies.toml" ]]; then config="$(HERE)/.."; fi; \
	exec mise -C "$$config" exec http:trureturing-compiled-dependencies -- trureturing-compiled-dependencies "$(HERE)/.." "$${args[@]}"

compiled-dependencies-test: export STRATALINT_NATIVE_SOURCE_ROOT := $(abspath $(HERE)/..)
compiled-dependencies-test: export DEPENDENCY_CASE := $(value DEPENDENCY_CASE)
compiled-dependencies-test:
	@args=(); if [[ -n "$$DEPENDENCY_CASE" ]]; then args+=("$$DEPENDENCY_CASE"); fi; \
	exec mise -C "$(compiled_dependencies_config)" exec http:trureturing-compiled-dependencies -- trureturing-compiled-dependencies-test "$${args[@]}"
