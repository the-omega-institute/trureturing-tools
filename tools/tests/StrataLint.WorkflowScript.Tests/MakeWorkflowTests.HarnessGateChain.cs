using StrataLint.Runtime;
using static StrataLint.TestSupport.TestExecutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.WorkflowScript.Tests;

public sealed partial class MakeWorkflowTests
{
    [Fact]
    public void ScribeContentChecksUseTheExplicitNonEmptyReport()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = TestRepositoryLayout.FindRoot();
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var explicitReport = Path.Combine(fixture.Path, "explicit-report.json");
        var ambientReport = Path.Combine(fixture.Path, "ambient-report.json");
        var scribe = Path.Combine(fixture.Path, "StrataLint.Scribe.dll");
        var paths = Path.Combine(fixture.Path, "scribe paths");
        var targets = Path.Combine(fixture.Path, "scribe targets");
        File.WriteAllText(targets, "D5/Probe.lean\0");
        var log = Path.Combine(fixture.Path, "scribe.log");
        Directory.CreateDirectory(binDirectory);
        File.WriteAllText(explicitReport, "explicit\n");
        File.WriteAllText(ambientReport, "ambient\n");
        File.WriteAllText(scribe, "fixture\n");
        File.WriteAllText(paths, "Blueprint/D5/Probe.scribe.cs\0");
        WriteExecutable(
            Path.Combine(binDirectory, "dotnet"),
            "#!/usr/bin/env bash\nprintf '%s|%s\\n' \"$STRATALINT_LEAN_REPORT\" \"$*\" >> \"$SCRIBE_LOG\"");
        var headResult = TestProcessRunner.Run(
            "git",
            ["rev-parse", "HEAD"],
            root,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);
        Assert.Equal(0, headResult.ExitCode);
        var baseRevision = Encoding.UTF8.GetString(headResult.StandardOutput).Trim();
        WriteExecutable(
            Path.Combine(binDirectory, "git"),
            $$"""
            #!/usr/bin/env bash
            if [[ "${1:-}" == -C ]]; then shift 2; fi
            case "$*" in
              "cat-file -e {{baseRevision}}^{commit}"|"ls-files --others --exclude-standard -z") exit 0 ;;
              "diff --name-only --no-renames -z {{baseRevision}} --") printf 'Blueprint/D5/Probe.scribe.cs\0' ;;
              *) echo "unexpected git invocation: $*" >&2; exit 90 ;;
            esac
            """);

        var result = TestProcessRunner.Run(
            "/bin/bash",
            [
                "-c",
                "TRURETURING_SCRIBE_CONTENT_ROOT=\"$PWD\" PATH=\"$1:/usr/bin:/bin\" STRATALINT_LEAN_REPORT=\"$2\" SCRIBE_LOG=\"$3\" "
                    + "exec /bin/bash \"$4\" \"$5\" \"$6\" \"$7\" \"$8\"",
                "scribe-content-checks",
                binDirectory,
                ambientReport,
                log,
                TestExecutable.ScribeContentChecks(root),
                explicitReport,
                scribe,
                paths,
                targets,
            ],
            root,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);

        Assert.True(
            result.ExitCode == 0,
            $"expected exit 0, actual {result.ExitCode}\nstdout:\n{Encoding.UTF8.GetString(result.StandardOutput)}\nstderr:\n{Encoding.UTF8.GetString(result.StandardError)}");
        var invocations = File.ReadAllLines(log);
        Assert.Single(invocations);
        Assert.All(invocations, line => Assert.StartsWith(explicitReport + "|", line, StringComparison.Ordinal));
        Assert.DoesNotContain(invocations, line => line.Contains(ambientReport, StringComparison.Ordinal));
        Assert.Contains(
            invocations,
            line => line.Contains(
                $" content-check --scoped --report {explicitReport} --targets-from {targets} --paths-from ",
                StringComparison.Ordinal));
    }

    [Fact]
    public void ScribeContentChecksRejectMissingAndEmptyReportsBeforeRunningScribe()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = TestRepositoryLayout.FindRoot();
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var emptyReport = Path.Combine(fixture.Path, "empty-report.json");
        var missingReport = Path.Combine(fixture.Path, "missing-report.json");
        var scribe = Path.Combine(fixture.Path, "StrataLint.Scribe.dll");
        var paths = Path.Combine(fixture.Path, "scribe paths");
        var targets = Path.Combine(fixture.Path, "scribe targets");
        File.WriteAllText(targets, "D5/Probe.lean\0");
        Directory.CreateDirectory(binDirectory);
        File.WriteAllText(emptyReport, string.Empty);
        File.WriteAllText(scribe, "fixture\n");
        File.WriteAllText(paths, string.Empty);
        WriteExecutable(Path.Combine(binDirectory, "dotnet"), "#!/usr/bin/env bash\nexit 0");

        foreach (var report in new[] { emptyReport, missingReport })
        {
            var result = TestProcessRunner.Run(
                "/bin/bash",
                [
                    "-c",
                    "TRURETURING_SCRIBE_CONTENT_ROOT=\"$PWD\" PATH=\"$1:/usr/bin:/bin\" exec /bin/bash \"$2\" \"$3\" \"$4\" \"$5\" \"$6\"",
                    "scribe-content-checks-invalid-report",
                    binDirectory,
                    TestExecutable.ScribeContentChecks(root),
                    report,
                    scribe,
                    paths,
                    targets,
                ],
                root,
                BoundedProcessRunner.HangDetectionBudget,
                64 * 1024);

            Assert.NotEqual(0, result.ExitCode);
        }
    }



}
