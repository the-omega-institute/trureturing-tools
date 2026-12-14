using StrataLint.Runtime;
using static StrataLint.TestSupport.TestExecutable;
using System.Text.RegularExpressions;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.WorkflowScript.Tests;

public sealed partial class MakeWorkflowTests
{
    [Theory]
    [InlineData("\t", false, 2)]
    [InlineData("\t\t", false, 2)]
    [InlineData("\t", true, 1)]
    [InlineData("\t\t", true, 1)]
    public void ThinDispatchCountsCommandsByContinuation(string indentation, bool continued, int expected)
    {
        var makefile = "help:\n\t@printf '%s\\n' 'first'" + (continued ? " \\" : string.Empty)
            + "\n" + indentation + "'second'\n\nnext:\n\t@true\n";

        Assert.Equal(expected, RecipeCount(makefile, "help"));
    }

    [Fact]
    public void ThinDispatchCountsAnIndependentCommandAfterTheCurrentHelpContinuation()
    {
        var makefile = File.ReadAllText(Path.Combine(TestRepositoryLayout.FindRoot(), "Makefile"));
        var count = makefile.Contains("make tools-help", StringComparison.Ordinal) ? 3 : 1;
        Assert.Equal(count, RecipeCount(makefile, "help"));
        Assert.Contains("\\\n\t\t", makefile, StringComparison.Ordinal);

        Assert.Equal(count + 1, RecipeCount(makefile.Replace("\\\n\t\t", "\n\t\t", StringComparison.Ordinal), "help"));
    }

    [Fact(DisplayName = "Makefile remains a thin complete dispatch table")]
    public void MakefileIsAThinCompleteDispatchTable()
    {
        var root = TestRepositoryLayout.FindRoot();
        var makefile = File.ReadAllText(Path.Combine(root, "Makefile"));

        Assert.Contains(".DEFAULT_GOAL := help", makefile, StringComparison.Ordinal);
        var targets = TestProcessRunner.Run("make", ["-pRn", "help"], root,
            BoundedProcessRunner.HangDetectionBudget, 1024 * 1024);
        Assert.Equal(0, targets.ExitCode);
        var declared = Assert.Single(Encoding.UTF8.GetString(targets.StandardOutput).Split('\n'),
            static line => line.StartsWith(".PHONY:", StringComparison.Ordinal));
        var expectedTargets = File.Exists(Path.Combine(root, "Meta", "tools-release.json"))
            ? RootTargets.Append("install-tools")
            : RootTargets;
        if (makefile.Contains("chrono-worktree remove-named", StringComparison.Ordinal))
        {
            string[] componentTargets = ["scribe-release-verify-publish", "research-readouts",
                "verify-omegamath-release", "install-reg-interface", "formalization-setup", "tools-help",
                "selftest", "compile-proof", "check-fast", "test-project", "research-ledger-add",
                "deposit-evidence-table", "deposit-proof-edges", "worktree-maintenance-status",
                "worktree-maintenance-run", "worktree-maintenance-install", "worktree-maintenance-notify",
                "worktree-maintenance-uninstall", "worktree-historical", "contribution-queue",
                "clean-all", "clean-lanes", "research-deposit"];
            if (makefile.Contains("trureturing-research-amend", StringComparison.Ordinal))
                expectedTargets = expectedTargets.Append("research-amend");
            if (makefile.Contains("research-ledger-repin: export", StringComparison.Ordinal))
                expectedTargets = expectedTargets.Append("research-ledger-repin");
            Assert.Equal(expectedTargets.Concat(componentTargets).Order(StringComparer.Ordinal),
                declared[".PHONY:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Order(StringComparer.Ordinal));
            var database = Encoding.UTF8.GetString(targets.StandardOutput);
            // Older dual-pin hosts intentionally selected the bundled script when Tools was installed.
            var bundledEnsure = makefile.Contains("ifneq ($(lean_cache_ensure_workspace),)", StringComparison.Ordinal)
                && File.Exists(Path.Combine(root, "Meta", "tools-release.json"));
            var installedEnsure = !bundledEnsure && File.Exists(Path.Combine(root, "Meta", "lean-cache-ensure", "mise.toml"));
            var ensureCommand = installedEnsure
                ? "trureturing-compiled-judge-runtime --host-root \"$(CURDIR)\" ensure-cache"
                : LeanCacheEnsureScriptPath;
            foreach (var (target, command) in new (string, string)[]
            {
                ("test", "trureturing-ci-check read-lean-plan"), ("build", "build: lean"),
                ("lean-cache-ensure", ensureCommand), ("warm-donor", "trureturing-lean-warm-donor --repository"),
                ("lean", "build $(LEAN_TARGETS)"), ("lean-cache-prepare", "prepare-cache"),
                ("emit", "trureturing-scribe emit"), ("scribe-release", "trureturing-scribe release"),
                ("scribe-release-publish", "trureturing-scribe-publish --release-page"),
                ("scribe-release-fetch", "trureturing-scribe-fetch \"$$DIGEST\""),
                ("worktree", "chrono-worktree allocate --host-root ."), ("worktree-clean", "$(worktree_sweep)"),
                ("worktree-remove", "$(worktree_remove)"), ("gate", "trureturing-ci-check local-gate"),
                ("filemap-conform", "trureturing-ci-check filemap-conform"),
                ("compiled-judge-test", "trureturing-compiled-judge-runtime"),
                ("research-readouts", "trureturing-research-readouts --as-of \"$$READOUT_AS_OF\"")
            })
            {
                var body = Regex.Match(database, $"(?m)^{Regex.Escape(target)}:.*(?:\\n[^\\n]+)*").Value;
                Assert.Contains(command, body, StringComparison.Ordinal);
                Assert.DoesNotContain("dotnet test", body, StringComparison.Ordinal);
                if (target == "lean-cache-ensure" && installedEnsure)
                {
                    Assert.Contains("mise -C Meta/lean-cache-ensure exec http:trureturing-compiled-judge-runtime", body, StringComparison.Ordinal);
                    Assert.DoesNotContain(LeanCacheEnsureScriptPath, body, StringComparison.Ordinal);
                }
                if (target == "worktree")
                    Assert.DoesNotContain("worktree-clean", body, StringComparison.Ordinal);
            }
            return;
        }
        Assert.Equal(expectedTargets.Order(StringComparer.Ordinal),
            declared[".PHONY:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Order(StringComparer.Ordinal));
        foreach (var target in expectedTargets)
        {
            Assert.Matches(new Regex($"(?m)^{Regex.Escape(target)}:", RegexOptions.CultureInvariant), makefile);
            Assert.InRange(RecipeCount(makefile, target), 0, target == "test" ? 2 : 1);
        }

        Assert.Contains("build: lean", makefile, StringComparison.Ordinal);
        Assert.Equal(0, RecipeCount(makefile, "build"));
        // `scribe-strip` is not a supported target or help entry.
        Assert.DoesNotContain("scribe-strip", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("strip-scribe-receipts", makefile, StringComparison.Ordinal);
        var mathematicalTestRecipe = string.Join('\n', RecipeLines(makefile, "test"));
        Assert.DoesNotContain("dotnet test", mathematicalTestRecipe, StringComparison.Ordinal);
        Assert.Contains("ci_pr_lean.py", mathematicalTestRecipe, StringComparison.Ordinal);
        Assert.Equal(
            $"\t@/bin/bash {LeanCacheEnsureScriptPath}",
            Recipe(makefile, "lean-cache-ensure"));
        Assert.Equal(
            $"\t@/bin/bash {WarmDonorScriptPath}",
            Recipe(makefile, "warm-donor"));
        var warmDonor = File.ReadAllText(Path.Combine(root, WarmDonorScriptPath));
        Assert.Contains("git pull --ff-only origin dev", warmDonor, StringComparison.Ordinal);
        Assert.Contains("make -C \"$ROOT\" lean", warmDonor, StringComparison.Ordinal);
        Assert.DoesNotContain("lsof", warmDonor, StringComparison.Ordinal);
        Assert.DoesNotContain("LeanCacheBusyProbe", warmDonor, StringComparison.Ordinal);
        foreach (var excludedCaller in new[]
        {
            WorktreeInitScriptPath,
            LeanCacheEnsureScriptPath,
        })
        {
            var excludedText = File.ReadAllText(Path.Combine(root, excludedCaller));
            Assert.DoesNotContain(
                WarmDonorScriptPath,
                excludedText,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "warm-donor",
                excludedText,
                StringComparison.Ordinal);
        }
        var leanRecipe = Recipe(makefile, "lean");
        Assert.Equal($"\t@/bin/bash {LeanCacheRunScriptPath} --build $(LEAN_TARGETS)", leanRecipe);
        Assert.Contains("build_inputs.py prepare-cache", Recipe(makefile, "lean-cache-prepare"), StringComparison.Ordinal);

        int EnsureDependency(string target)
        {
            var header = Assert.Single(
                makefile.Split('\n'),
                line => line.StartsWith(target + ":", StringComparison.Ordinal));
            return header[(target.Length + 1)..]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Count(static prerequisite => prerequisite == "lean-cache-ensure");
        }

        var leanCommands = Regex.Matches(
            Recipe(makefile, "lean"),
            Regex.Escape(LeanCacheRunScriptPath),
            RegexOptions.CultureInvariant).Count;
        var leanEnsures = EnsureDependency("lean") + leanCommands;
        var buildEnsures = EnsureDependency("build") + leanEnsures;

        Assert.Equal(1, leanCommands);
        Assert.Equal(1, leanEnsures);
        Assert.Equal(1, buildEnsures);
        var cacheEnsure = File.ReadAllText(Path.Combine(root, LeanCacheEnsureScriptPath));
        Assert.DoesNotContain("[[ -L", cacheEnsure, StringComparison.Ordinal);
        Assert.DoesNotContain("[[ -d", cacheEnsure, StringComparison.Ordinal);
        Assert.Contains(ScribeScriptPath + " emit", Recipe(makefile, "emit"), StringComparison.Ordinal);
        Assert.Equal($"\t@/bin/bash {ScribeReleaseScriptPath}", Recipe(makefile, "scribe-release"));
        Assert.Equal(
            $"\t@/bin/bash {ScribeReleaseScriptPath} publish --prefix \"$$PREFIX\" --target \"$$TARGET\"",
            Recipe(makefile, "scribe-release-publish"));
        Assert.Equal(
            $"\t@/bin/bash {ScribeReleaseScriptPath} fetch \"$$DIGEST\" --prefix \"$$PREFIX\"",
            Recipe(makefile, "scribe-release-fetch"));
        Assert.Contains(
            "scribe-release-publish scribe-release-fetch: export PREFIX ?= scribe-resources",
            makefile,
            StringComparison.Ordinal);
        Assert.Contains("scribe-release-publish: export TARGET ?=", makefile, StringComparison.Ordinal);
        Assert.Contains("scribe-release-fetch: export DIGEST ?=", makefile, StringComparison.Ordinal);
        var gateRecipe = string.Join('\n', RecipeLines(makefile, "gate"));
        Assert.Contains("tools/scripts/local-harness-gate.sh", gateRecipe, StringComparison.Ordinal);
        var worktreeRecipe = Recipe(makefile, "worktree");
        Assert.Contains(WorktreeInitScriptPath, worktreeRecipe, StringComparison.Ordinal);
        Assert.Contains("\"$(KIND)\" \"$(NAME)\"", worktreeRecipe, StringComparison.Ordinal);
        Assert.Contains("\"$(WORKTREE_DEST)\"", worktreeRecipe, StringComparison.Ordinal);
        // 回收不得是建树的前置:「已合并且干净」不能区分已完成与正在使用的 lane。
        // `--lanes-only` 只限定 lane 类型,不限定会话所有权。
        Assert.DoesNotContain("worktree: worktree-clean", makefile, StringComparison.Ordinal);
        // `worktree-clean` 是显式目标,建树不隐含回收。
        var worktreeCleanRecipe = Recipe(makefile, "worktree-clean");
        Assert.Contains(CleanLanesScriptPath, worktreeCleanRecipe, StringComparison.Ordinal);
        Assert.Contains("--lanes-only", worktreeCleanRecipe, StringComparison.Ordinal);
        Assert.Contains("--force", worktreeCleanRecipe, StringComparison.Ordinal);
        Assert.Contains("WORKTREE_DEST = $(if $(DEST)", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("$(origin PATH)", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("$(PATH)", makefile, StringComparison.Ordinal);
        Assert.Contains("--head \"$(HEAD)\"", Recipe(makefile, "pr-open"), StringComparison.Ordinal);
        Assert.DoesNotContain("pr-update", makefile, StringComparison.Ordinal);
        var forwarded = new[] { "filemap-conform", "compiled-judge-test" };
        foreach (var target in forwarded)
        {
            Assert.Contains($"$(MAKE) -C tools {target}", Recipe(makefile, target), StringComparison.Ordinal);
        }
        foreach (var removed in ToolsTargets.Except(forwarded.Concat(["help", "test"]), StringComparer.Ordinal))
        {
            Assert.DoesNotContain($"\n{removed}:", "\n" + makefile, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("\ntools-test:", "\n" + makefile, StringComparison.Ordinal);
    }

    [Fact]
    public void RootMakefileExposesOnlyThinPrOpenAndPrWatchDispatch()
    {
        var makefile = File.ReadAllText(Path.Combine(TestRepositoryLayout.FindRoot(), "Makefile"));
        if (makefile.Contains("chrono-pr pr-open", StringComparison.Ordinal))
        {
            var expanded = makefile.Replace("\\\n", " ", StringComparison.Ordinal);
            var open = Recipe(expanded, "pr-open");
            Assert.Contains("AUTO_MERGE ?= 1", makefile, StringComparison.Ordinal);
            Assert.Contains("pr: pr-open", makefile, StringComparison.Ordinal);
            Assert.Contains("chrono-pr pr-open --config", open, StringComparison.Ordinal);
            Assert.Contains("$(if $(filter 1,$(DRAFT)),--draft,$(if $(filter 1,$(AUTO_MERGE)),--auto-merge))", open, StringComparison.Ordinal);
            Assert.Contains("--head \"$$HEAD\" --message-file \"$$MESSAGE\"", open, StringComparison.Ordinal);
            var watches = expanded.Split('\n').Where(line => line.StartsWith('\t')
                && line.Contains("chrono-pr pr-watch ", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, watches.Length);
            foreach (var watch in watches)
                Assert.Contains("--pr \"$$WATCH_PR_NUMBER\" --head-sha \"$$WATCH_EXPECTED_HEAD\"", watch, StringComparison.Ordinal);
            foreach (var command in watches.Append(open))
            {
                Assert.Contains("--timeout-seconds", command, StringComparison.Ordinal);
                Assert.Contains("--interval-seconds", command, StringComparison.Ordinal);
                Assert.DoesNotContain("gh ", command, StringComparison.Ordinal);
                Assert.DoesNotContain("while", command, StringComparison.Ordinal);
                Assert.DoesNotContain("sleep", command, StringComparison.Ordinal);
            }
            return;
        }
        var openRecipe = Recipe(makefile, "pr-open");
        var watchRecipe = Recipe(makefile, "pr-watch");

        Assert.Contains("AUTO_MERGE ?= 1", makefile, StringComparison.Ordinal);
        Assert.Contains("pr: pr-open", makefile, StringComparison.Ordinal);
        Assert.Contains("$(if $(filter 1,$(DRAFT)),--draft,", openRecipe, StringComparison.Ordinal);
        Assert.Contains("$(if $(filter 1,$(AUTO_MERGE)),--auto-merge,)", openRecipe, StringComparison.Ordinal);
        Assert.Contains("--timeout-seconds \"$(WATCH_TIMEOUT_SECONDS)\"", openRecipe, StringComparison.Ordinal);
        Assert.Contains("--interval-seconds \"$(WATCH_INTERVAL_SECONDS)\"", openRecipe, StringComparison.Ordinal);
        Assert.Contains("--pr \"$(PR)\"", watchRecipe, StringComparison.Ordinal);
        Assert.Contains("--head-sha \"$(HEAD_SHA)\"", watchRecipe, StringComparison.Ordinal);
        Assert.Contains("--timeout-seconds \"$(WATCH_TIMEOUT_SECONDS)\"", watchRecipe, StringComparison.Ordinal);
        Assert.Contains("--interval-seconds \"$(WATCH_INTERVAL_SECONDS)\"", watchRecipe, StringComparison.Ordinal);
        foreach (var recipe in new[] { openRecipe, watchRecipe })
        {
            Assert.DoesNotContain("gh ", recipe, StringComparison.Ordinal);
            Assert.DoesNotContain("while", recipe, StringComparison.Ordinal);
            Assert.DoesNotContain("sleep", recipe, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CheckFastFilterIsNonEmptyAndPinsRequiredRepositoryChecks()
    {
        var makefile = File.ReadAllText(
            Path.Combine(TestRepositoryLayout.FindRoot(), "tools", "Makefile"));
        var filterLine = Assert.Single(
            makefile.Split('\n'),
            static line => line.StartsWith(CheckFastFilterVariable, StringComparison.Ordinal));
        var filter = filterLine[CheckFastFilterVariable.Length..].Trim();

        Assert.False(string.IsNullOrWhiteSpace(filter));
        Assert.Equal(
            [
                "FullyQualifiedName~StrataLint.Tests.CapacityAuditCommandTests",
                "FullyQualifiedName~StrataLint.ArchitectureTests.RepositoryIoAccessPolicyTests",
                "FullyQualifiedName~StrataLint.ArchitectureTests.BannedApiCoverageTests",
                "FullyQualifiedName=StrataLint.WorkflowScript.Tests.MakeWorkflowTests.CheckFastFilterIsNonEmptyAndPinsRequiredRepositoryChecks",
            ],
            filter.Split('|', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void ToolsMakefileIsAThinCompleteDispatchTable()
    {
        var root = TestRepositoryLayout.FindRoot();
        var makefile = File.ReadAllText(Path.Combine(root, ToolsMakefilePath));

        Assert.Contains(".DEFAULT_GOAL := help", makefile, StringComparison.Ordinal);
        Assert.Contains("""tools_makefile_hash := \#""", makefile, StringComparison.Ordinal);
        Assert.Contains(
            """HERE := $(shell tools_makefile="$(MAKEFILE_LIST)"; cd "$$(dirname "$${tools_makefile$(tools_makefile_hash) }")" && pwd -P)""",
            makefile,
            StringComparison.Ordinal);
        var phony = Assert.Single(
            makefile.Split('\n'),
            static line => line.StartsWith(".PHONY:", StringComparison.Ordinal));
        Assert.Equal(ToolsTargets.Order(StringComparer.Ordinal),
            phony[".PHONY:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        foreach (var target in ToolsTargets)
        {
            Assert.Matches(new Regex($"(?m)^{Regex.Escape(target)}:", RegexOptions.CultureInvariant), makefile);
            Assert.InRange(RecipeCount(makefile, target), 0, target == "test" ? 2 : 1);
        }

        Assert.Contains("$(HERE)/scripts/dotnet-build.sh", Recipe(makefile, "dotnet"), StringComparison.Ordinal);
        var testRecipe = Recipe(makefile, "test");
        Assert.Contains("TEST_PROJECT ?= $(HERE)/StrataLint.sln", makefile, StringComparison.Ordinal);
        Assert.Contains("scripts/dotnet-test.sh\" \"$(SELECTED_TEST_PROJECT)\"", testRecipe, StringComparison.Ordinal);
        Assert.Contains("$(if $(TEST_FILTER),--filter \"$(TEST_FILTER)\",)", testRecipe, StringComparison.Ordinal);
        foreach (var selected in OperatingSystem.IsWindows() ? Array.Empty<bool>() : new[] { false, true })
        {
            const string project = "selected tests/Probe.csproj";
            const string filter = "FullyQualifiedName=Probe.First|FullyQualifiedName=Probe.Second";
            var dispatch = TestProcessRunner.Run("/usr/bin/env",
                ["-u", "MAKEFLAGS", "-u", "MAKEOVERRIDES", "-u", "TEST_PROJECT", "-u", "TEST_FILTER",
                    "make", "--no-print-directory", "-n", "-C", "tools", "test", .. selected
                    ? new[] { $"TEST_PROJECT={project}", $"TEST_FILTER={filter}" }
                    : new[] { "TEST_FILTER=" }],
                root, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
            Assert.True(dispatch.ExitCode == 0, Encoding.UTF8.GetString(dispatch.StandardError));
            var expected = $"/bin/bash \"{root}/tools/scripts/dotnet-test.sh\" \"{(selected ? project : root + "/tools/StrataLint.sln")}\""
                + (selected ? $" --filter \"{filter}\"" : "");
            Assert.Equal(expected, Encoding.UTF8.GetString(dispatch.StandardOutput).Trim());
        }
        var dotnetTest = File.ReadAllText(Path.Combine(root, "tools", "scripts", "dotnet-test.sh"));
        Assert.Contains("tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj", dotnetTest, StringComparison.Ordinal);
        Assert.DoesNotContain("StrataLint.Cli", dotnetTest, StringComparison.Ordinal);
        var proofRecipe = Recipe(makefile, "compile-proof");
        Assert.Contains("StrataLint.TestEvidence/StrataLint.TestEvidence.csproj", proofRecipe, StringComparison.Ordinal);
        Assert.Contains("StrataLint.TestEvidence.dll\" compile-proof", proofRecipe, StringComparison.Ordinal);
        Assert.DoesNotContain("StrataLint.Cli", proofRecipe, StringComparison.Ordinal);
        Assert.Contains("dotnet test \"$@\"", dotnetTest, StringComparison.Ordinal);
        Assert.Contains(
            "list-test-owner-assemblies --repository \"$ROOT\"",
            dotnetTest,
            StringComparison.Ordinal);
        Assert.Contains(
            "OWNER_ASSEMBLY_ARGS+=(--required-assembly \"$owner_assembly\")",
            dotnetTest,
            StringComparison.Ordinal);
        Assert.Contains(
            "verify-trx --results-directory \"$RESULTS_DIRECTORY\"",
            dotnetTest,
            StringComparison.Ordinal);
        Assert.Contains(
            "${OWNER_ASSEMBLY_ARGS[@]+\"${OWNER_ASSEMBLY_ARGS[@]}\"}",
            dotnetTest,
            StringComparison.Ordinal);
        Assert.Contains("$(HERE)/scripts/stratalint-selftest.sh", Recipe(makefile, "selftest"), StringComparison.Ordinal);
        Assert.Contains(
            "$(HERE)/scripts/update-renderer-contract.sh",
            Recipe(makefile, "update-renderer-contract"),
            StringComparison.Ordinal);

        // The recipe assertion above only checks the Makefile text. A recipe naming a script
        // that does not exist is a dangling reference, so the entrypoint itself is checked here.
        Assert.True(
            File.Exists(Path.Combine(root, RendererContractUpdateScriptPath)),
            $"{RendererContractUpdateScriptPath} is named by the update-renderer-contract recipe but is absent");
        Assert.Contains("$(HERE)/scripts/clean-lanes.sh", Recipe(makefile, "clean-lanes"), StringComparison.Ordinal);
        Assert.DoesNotContain("refactor-p0-0-gate-authority", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("--old-build", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("OUT ?=", makefile, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "dotnet-test rejects a root discovery failure with stdout on Bash 3.2")]
    public void DotnetTestRejectsRootDiscoveryFailureWithStdoutOnBash32()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = TestRepositoryLayout.FindRoot();
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var fakeDirname = Path.Combine(binDirectory, "dirname");
        var fakeDotnet = Path.Combine(binDirectory, "dotnet");
        var invocationMarker = Path.Combine(fixture.Path, "dotnet-invoked");
        Directory.CreateDirectory(binDirectory);
        WriteExecutable(
            fakeDirname,
            """
            #!/bin/bash
            printf '%s\n' "$DOTNET_TEST_SCRIPT_DIRECTORY"
            exit 7
            """);
        WriteExecutable(
            fakeDotnet,
            """
            #!/bin/bash
            printf 'invoked\n' > "$DOTNET_TEST_INVOCATION_MARKER"
            if [[ "${1:-}" == test ]]; then
              results=""
              while [[ $# -gt 0 ]]; do
                if [[ "$1" == --results-directory ]]; then results="$2"; break; fi
                shift
              done
              mkdir -p "$results"
              printf '<TestRun><Results><UnitTestResult testId="one" testName="Fixture.Runs" outcome="Passed" /></Results><TestDefinitions><UnitTest id="one" storage="Fixture.dll"><TestMethod className="Fixture" name="Runs" /></UnitTest></TestDefinitions><ResultSummary outcome="Completed"><Counters executed="1" passed="1" /></ResultSummary></TestRun>\n' > "$results/fake.trx"
            fi
            exit 0
            """);

        var result = TestProcessRunner.Run(
            "env",
            [
                $"PATH={binDirectory}:/usr/bin:/bin",
                $"DOTNET_TEST_SCRIPT_DIRECTORY={Path.Combine(root, "tools", "scripts")}",
                $"DOTNET_TEST_INVOCATION_MARKER={invocationMarker}",
                $"TEST_RESULTS_DIRECTORY={Path.Combine(fixture.Path, "results")}",
                "/bin/bash",
                Path.Combine(root, "tools/scripts/dotnet-test.sh"),
                "--filter", "FullyQualifiedName=Root.Discovery.Probe",
            ],
            root,
            TestBudgets.ScriptProcessHangGuard,
            64 * 1024);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(
            File.Exists(invocationMarker),
            "root discovery must fail before dotnet executes");
    }

    [Fact(DisplayName = "dotnet-test rejects EXIT zero before its completion marker")]
    public void DotnetTestRejectsExitZeroBeforeCompletionMarker()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = TestRepositoryLayout.FindRoot();
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var fakeDotnet = Path.Combine(binDirectory, "dotnet");
        var bashEnvironment = Path.Combine(fixture.Path, "exit-before-completion.sh");
        var invocationMarker = Path.Combine(fixture.Path, "dotnet-invoked");
        Directory.CreateDirectory(binDirectory);
        WriteExecutable(
            fakeDotnet,
            """
            #!/bin/bash
            printf 'invoked\n' > "$DOTNET_TEST_INVOCATION_MARKER"
            exit 0
            """);
        File.WriteAllText(
            bashEnvironment,
            """
            trap 'case "$BASH_COMMAND" in dotnet\ test*) trap - DEBUG; exit 0 ;; esac' DEBUG
            """);

        var result = TestProcessRunner.Run(
            "env",
            [
                $"PATH={binDirectory}:/usr/bin:/bin",
                $"BASH_ENV={bashEnvironment}",
                $"DOTNET_TEST_INVOCATION_MARKER={invocationMarker}",
                $"TEST_RESULTS_DIRECTORY={Path.Combine(fixture.Path, "results")}",
                "/bin/bash",
                Path.Combine(root, "tools/scripts/dotnet-test.sh"),
                "--filter", "FullyQualifiedName=Completion.Probe",
            ],
            root,
            TestBudgets.ScriptProcessHangGuard,
            64 * 1024);

        Assert.False(
            File.Exists(invocationMarker),
            "the completion probe must exit before dotnet executes");
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public void HelpRunsAndNamesEveryTarget()
    {
        var root = TestRepositoryLayout.FindRoot();
        var rootResult = TestProcessRunner.Run(
            "make",
            ["help"],
            root,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);

        var toolsResult = TestProcessRunner.Run(
            "make",
            ["-C", "tools", "help"],
            root,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);
        var directToolsResult = TestProcessRunner.Run(
            "make",
            ["-f", "tools/Makefile", "help"],
            root,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);

        Assert.Equal(0, rootResult.ExitCode);
        var rootOutput = System.Text.Encoding.UTF8.GetString(rootResult.StandardOutput);
        Assert.Contains("make lean-cache-prepare FULL_BUILD=1", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make gate [BASE=origin/dev] [PURPOSE=pull-request|push]  Run all applicable shared CI checks", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make lean-report-scoped LEAN_TARGETS=", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make filemap  Render FILEMAP on demand from Meta/FILEMAP.toml", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make scribe-release  Rebuild and verify local Scribe release assets", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make scribe-release-publish TARGET=COMMIT [PREFIX=scribe-resources]", rootOutput, StringComparison.Ordinal);
        Assert.Contains("make scribe-release-fetch DIGEST=HEX64 [PREFIX=scribe-resources]", rootOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("make dotnet", rootOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("make tools-test", rootOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("pr-update", rootOutput, StringComparison.Ordinal);

        var makefile = File.ReadAllText(Path.Combine(root, "Makefile"));
        Assert.DoesNotContain("DIGEST", Recipe(makefile, "filemap"), StringComparison.Ordinal);
        Assert.DoesNotContain("scribe-release-fetch", Recipe(makefile, "filemap"), StringComparison.Ordinal);
        Assert.Matches(@"-- (?:trureturing-scribe )?filemap(?: |$)", Recipe(makefile, "filemap"));

        Assert.Equal(0, toolsResult.ExitCode);
        var toolsOutput = System.Text.Encoding.UTF8.GetString(toolsResult.StandardOutput);
        Assert.All(
            ToolsTargets,
            target => Assert.Contains($"make -C tools {target}", toolsOutput, StringComparison.Ordinal));
        Assert.Contains("dry-run", toolsOutput, StringComparison.Ordinal);
        Assert.Contains("FORCE=1", toolsOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("make -C tools lean", toolsOutput, StringComparison.Ordinal);
        Assert.Equal(0, directToolsResult.ExitCode);
        var directToolsOutput = System.Text.Encoding.UTF8.GetString(directToolsResult.StandardOutput);
        Assert.All(
            ToolsTargets,
            target => Assert.Contains($"make -C tools {target}", directToolsOutput, StringComparison.Ordinal));
    }
}
