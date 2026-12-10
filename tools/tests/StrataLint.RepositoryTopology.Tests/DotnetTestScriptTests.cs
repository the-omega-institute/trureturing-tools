using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static StrataLint.TestSupport.TestExecutable;

namespace StrataLint.RepositoryTopology.Tests;

public sealed class DotnetTestScriptTests
{
    private static string? EvidenceAssembly => TopologyCheckout.Admission is { } admission && !TopologyCheckout.UsesArchive
        ? Path.Combine(Path.GetDirectoryName(admission)!, "managed/StrataLint.TestEvidence.dll") : null;

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string[] DotnetEnvironment(string root, string realDotnet, string fixture)
    {
        if (EvidenceAssembly is null)
            return [$"REAL_DOTNET={realDotnet}"];

        var adapter = Path.Combine(fixture, "prepared-dotnet");
        WriteExecutable(adapter, """
            #!/bin/bash
            set -euo pipefail
            if [[ "${1:-}" == run ]]; then
              [[ "$2" == --project && "$3" == "$TOPOLOGY_EVIDENCE_PROJECT" &&
                 "$4" == --configuration && "$5" == Release && "$6" == --no-build &&
                 "$7" == --no-launch-profile && "$8" == -- ]] || exit 2
              shift 8
              exec "$TOPOLOGY_DOTNET" "$TOPOLOGY_EVIDENCE_DLL" "$@"
            fi
            exec "$TOPOLOGY_DOTNET" "$@"
            """);
        return [
            "CI_DOTNET_EVIDENCE_PREPARED=1",
            $"TOPOLOGY_EVIDENCE_DLL={EvidenceAssembly}",
            $"TOPOLOGY_DOTNET={realDotnet}",
            $"TOPOLOGY_EVIDENCE_PROJECT={Path.Combine(root, "tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj")}",
            $"REAL_DOTNET={adapter}",
        ];
    }

    private static string ScriptRoot(TemporaryDirectory scratch)
    {
        if (EvidenceAssembly is null)
            return TopologyCheckout.Root;

        // The script derives its root with pwd -P. Compare scopes in the same namespace
        // when a platform's temporary directory contains symlinks.
        var physical = TestProcessRunner.CaptureText("/bin/pwd", ["-P"], scratch.Path,
            TestBudgets.ScriptProcessHangGuard, 4096);
        Assert.True(physical.ExitCode == 0, physical.Error);
        var root = physical.Output.TrimEnd('\r', '\n');
        foreach (var path in new[] { "tools/Makefile", "tools/scripts/dotnet-test.sh" })
        {
            var destination = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = typeof(DotnetTestScriptTests).Assembly.GetManifestResourceStream(path)
                ?? throw new FileNotFoundException("Missing script under test", path);
            using var output = File.Create(destination);
            source.CopyTo(output);
        }
        Directory.CreateDirectory(Path.Combine(root, "Meta"));
        const string registration = "Meta/engineering-projects.json";
        File.Copy(Path.Combine(TopologyCheckout.Root, registration), Path.Combine(root, registration));
        File.Copy(Path.Combine(TopologyCheckout.Root, "global.json"), Path.Combine(root, "global.json"));
        return root;
    }

    [Theory]
    [InlineData("project", "selected", false, 0)]
    [InlineData("relative-project", "selected", false, 0)]
    [InlineData("repository-relative-project", "selected", false, 0)]
    [InlineData("project", "other", false, 2)]
    [InlineData("project", "hang-guard", false, 2)]
    [InlineData("project", "selected", true, 0)]
    [InlineData("project", "other", true, 2)]
    [InlineData("unknown", "all-owners", false, 2)]
    [InlineData("unknown", "all-owners", true, 2)]
    [InlineData("outside", "all-owners", false, 2)]
    [InlineData("production", "all-owners", true, 2)]
    [InlineData("solution", "all-owners", false, 0)]
    [InlineData("solution", "selected", false, 2)]
    [InlineData("solution", "selected", true, 0)]
    [InlineData("solution", "zero", true, 2)]
    public void DotnetTestBindsEvidenceToTheCurrentInvocationAndRegisteredTarget(string scope, string evidence, bool filtered, int expectedExit)
    {
        if (OperatingSystem.IsWindows()) return;
        using var scriptCheckout = new TemporaryDirectory();
        var root = ScriptRoot(scriptCheckout);
        const string selectedProject = "tools/tests/StrataLint.RepositoryTopology.Tests/StrataLint.RepositoryTopology.Tests.csproj";
        using var registration = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Meta/engineering-projects.json")));
        var projects = registration.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        var selectedAssembly = projects.Single(project => project.GetProperty("path").GetString() == selectedProject)
            .GetProperty("assembly").GetString()!;
        var owners = projects.Where(project => project.GetProperty("role").GetString() == "owned-test")
            .Select(project => project.GetProperty("assembly").GetString()!).Order(StringComparer.Ordinal).ToArray();
        var otherAssembly = owners.First(assembly => assembly != selectedAssembly);
        var emitted = evidence switch
        {
            "all-owners" => owners,
            "selected" or "hang-guard" => [selectedAssembly],
            "other" => new[] { otherAssembly },
            "zero" => [],
            _ => throw new ArgumentException("unknown fixture evidence", nameof(evidence)),
        };
        using var fixture = new TemporaryDirectory();
        var results = Path.Combine(fixture.Path, "retained results");
        Directory.CreateDirectory(results);
        var priorResult = Path.Combine(results, "prior.trx");
        const string priorFailure = "<TestRun><Results><UnitTestResult outcome=\"Failed\" /></Results></TestRun>";
        File.WriteAllText(priorResult, priorFailure);
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var trx = Path.Combine(fixture.Path, "fixture.trx");
        var log = Path.Combine(fixture.Path, "dotnet.log");
        Directory.CreateDirectory(binDirectory);
        new XDocument(new XElement("TestRun",
            new XElement("Results", emitted.Select((assembly, index) => new XElement("UnitTestResult",
                new XAttribute("testId", index), new XAttribute("testName", assembly + ".Runs"), new XAttribute("outcome", "Passed")))),
            new XElement("TestDefinitions", emitted.Select((assembly, index) => new XElement("UnitTest",
                new XAttribute("id", index), new XAttribute("storage", assembly + ".dll"),
                new XElement("TestMethod", new XAttribute("className", assembly + ".Fixture"), new XAttribute("name", "Runs"))))),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"), new XElement("Counters",
                new XAttribute("executed", emitted.Length), new XAttribute("passed", emitted.Length))))).Save(trx);
        if (evidence == "hang-guard")
        {
            var document = XDocument.Load(trx);
            document.Root!.Element("Results")!.Add(new XElement("UnitTestResult",
                new XAttribute("testId", "hang"), new XAttribute("testName", "Fixture.Hangs"), new XAttribute("outcome", "NotExecuted"),
                new XElement("Output", new XElement("ErrorInfo", new XElement("Message", "infrastructure-hang-guard expired: fixture")))));
            document.Root.Element("TestDefinitions")!.Add(new XElement("UnitTest", new XAttribute("id", "hang")));
            document.Save(trx);
        }
        WriteExecutable(Path.Combine(binDirectory, "dotnet"),
            """
            #!/bin/bash
            set -euo pipefail
            printf '%s\n' "$*" >> "$DOTNET_TEST_LOG"
            if [[ "${1:-}" == test ]]; then
              while [[ $# -gt 0 ]]; do
                if [[ "$1" == --results-directory ]]; then
                  mkdir -p "$2"
                  cp "$DOTNET_TEST_FIXTURE_TRX" "$2/selected.trx"
                  exit 0
                fi
                shift
              done
              exit 2
            fi
            exec "$REAL_DOTNET" "$@"
            """);
        var dotnetPath = TestProcessRunner.Run("/bin/bash", ["-c", "command -v dotnet"],
            root, TestBudgets.ScriptProcessHangGuard, 4096);
        Assert.Equal(0, dotnetPath.ExitCode);
        var target = scope switch
        {
            "solution" => Path.Combine(root, "tools/StrataLint.sln"),
            "project" => Path.Combine(root, selectedProject),
            "relative-project" => selectedProject["tools/".Length..],
            "repository-relative-project" => selectedProject,
            "unknown" => Path.Combine(root, "tools/tests/Unregistered/Unregistered.csproj"),
            "outside" => Path.Combine(fixture.Path, "Outside.csproj"),
            "production" => Path.Combine(root, "tools/StrataLint.Engine/StrataLint.Engine.csproj"),
            _ => throw new ArgumentException("unknown fixture scope", nameof(scope)),
        };
        var realDotnet = Encoding.UTF8.GetString(dotnetPath.StandardOutput).Trim();
        var result = TestProcessRunner.Run("env",
            ["-u", "MAKEFLAGS", "-u", "MAKEOVERRIDES", "-u", "TEST_PROJECT", "-u", "TEST_FILTER",
                .. DotnetEnvironment(root, realDotnet, fixture.Path),
                $"PATH={binDirectory}:/usr/bin:/bin",
                $"DOTNET_TEST_LOG={log}", $"DOTNET_TEST_FIXTURE_TRX={trx}",
                $"TEST_RESULTS_DIRECTORY={results}",
                "make", "--no-print-directory", "-C", "tools", "test", $"TEST_PROJECT={target}",
                $"TEST_FILTER={(filtered ? "FullyQualifiedName~Fixture" : "")}"],
            // This invokes the complete make -> dotnet-test -> TRX verification
            // workflow; the timeout is infrastructure-only and must cover the
            // workflow under the full parallel suite.
            root, TestBudgets.WorkflowProcessHangGuard, 64 * 1024);
        var output = Encoding.UTF8.GetString(result.StandardOutput);
        var error = Encoding.UTF8.GetString(result.StandardError);
        Assert.True(result.ExitCode == expectedExit, $"expected exit {expectedExit}, actual {result.ExitCode}\n{output}\n{error}");
        Assert.Equal(priorFailure, File.ReadAllText(priorResult));
        Assert.Single(File.ReadAllLines(log), line => line.StartsWith("test ", StringComparison.Ordinal));
        var invocations = File.ReadAllLines(log);
        var evidenceProject = Path.Combine(root, "tools/StrataLint.TestEvidence/StrataLint.TestEvidence.csproj");
        Assert.All(invocations.Where(line => line.StartsWith("run ", StringComparison.Ordinal)),
            line => Assert.StartsWith("run --project " + evidenceProject + " ", line));
        if (EvidenceAssembly is null)
            Assert.StartsWith("build " + evidenceProject + " ",
                Assert.Single(invocations, line => line.StartsWith("build ", StringComparison.Ordinal)), StringComparison.Ordinal);
        else
            Assert.DoesNotContain(invocations, line => line.StartsWith("build ", StringComparison.Ordinal));
        if (expectedExit == 0 && (!filtered || scope != "solution"))
        {
            var required = scope == "solution" ? owners : [selectedAssembly];
            foreach (var assembly in required)
                Assert.Contains($"TEST_ASSEMBLY_EVIDENCE_ACCEPTED assembly={assembly} evidence=trx executed=1", output, StringComparison.Ordinal);
            Assert.Equal(required.Length, output.Split('\n').Count(line => line.StartsWith("TEST_ASSEMBLY_EVIDENCE_ACCEPTED ", StringComparison.Ordinal)));
        }
        else if (scope is "unknown" or "outside" or "production")
        {
            Assert.Contains("ENGINEERING_TEST_PLAN_FAILED " + (scope == "outside"
                ? "test target is outside repository" : "test target is not a registered test project"), error, StringComparison.Ordinal);
        }
        else if (expectedExit != 0)
        {
            var failure = evidence == "hang-guard" ? "INFRASTRUCTURE_UNRESOLVED"
                : evidence == "zero" ? "dotnet test executed zero tests"
                : "TRX has no executed identity from required assembly " + (scope == "solution" ? otherAssembly : selectedAssembly);
            Assert.Contains("TEST_EVIDENCE_FAILED " + failure, error, StringComparison.Ordinal);
        }
    }

    [Fact(DisplayName = "dotnet-test rejects a zero-match filter on Bash 3.2")]
    public void DotnetTestRejectsZeroMatchFilterOnBash32()
    {
        if (OperatingSystem.IsWindows()) return;

        using var scriptCheckout = new TemporaryDirectory();
        var root = ScriptRoot(scriptCheckout);
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var fakeDotnet = Path.Combine(binDirectory, "dotnet");
        var log = Path.Combine(fixture.Path, "dotnet.log");
        Directory.CreateDirectory(binDirectory);
        WriteExecutable(
            fakeDotnet,
            """
            #!/bin/bash
            printf '%s\n' "$*" >> "$DOTNET_TEST_LOG"
            if [[ "${1:-}" == test ]]; then
              results=""
              while [[ $# -gt 0 ]]; do
                if [[ "$1" == --results-directory ]]; then results="$2"; break; fi
                shift
              done
              mkdir -p "$results"
              printf '<TestRun><ResultSummary outcome="Completed"><Counters executed="%s" /></ResultSummary></TestRun>\n' "$TRX_EXECUTED" > "$results/fake.trx"
              exit 0
            fi
            if [[ "$*" == *"verify-trx"* ]]; then exec "$REAL_DOTNET" "$@"; fi
            exit 0
            """);

        var dotnetPath = TestProcessRunner.Run(
            "/bin/bash",
            ["-c", "command -v dotnet"],
            root,
            TestBudgets.ScriptProcessHangGuard,
            4096);
        Assert.Equal(0, dotnetPath.ExitCode);
        var realDotnet = Encoding.UTF8.GetString(dotnetPath.StandardOutput).Trim();
        var result = TestProcessRunner.Run(
            "env",
            [
                .. DotnetEnvironment(root, realDotnet, fixture.Path),
                $"PATH={binDirectory}:/usr/bin:/bin",
                $"TRX_EXECUTED=0",
                $"DOTNET_TEST_LOG={log}",
                $"TEST_RESULTS_DIRECTORY={Path.Combine(fixture.Path, "results")}",
                "/bin/bash",
                Path.Combine(root, "tools/scripts/dotnet-test.sh"),
                "--filter", "FullyQualifiedName=No.Such.Test",
            ],
            root,
            TestBudgets.ScriptProcessHangGuard,
            64 * 1024);

        Assert.NotEqual(0, result.ExitCode);
        var invocations = File.ReadAllLines(log);
        Assert.Contains(invocations, line => line.StartsWith("test ", StringComparison.Ordinal));
        Assert.Contains(invocations, line => line.Contains("verify-trx", StringComparison.Ordinal));
        Assert.Contains(
            "TEST_EVIDENCE_FAILED dotnet test executed zero tests",
            Encoding.UTF8.GetString(result.StandardError),
            StringComparison.Ordinal);
    }

    [Fact(DisplayName = "dotnet-test safely verifies an empty owner-argument array")]
    public void DotnetTestSafelyVerifiesEmptyOwnerArgumentArray()
    {
        if (OperatingSystem.IsWindows()) return;

        using var scriptCheckout = new TemporaryDirectory();
        var root = ScriptRoot(scriptCheckout);
        using var fixture = new TemporaryDirectory();
        var binDirectory = Path.Combine(fixture.Path, "bin");
        var fakeDotnet = Path.Combine(binDirectory, "dotnet");
        var log = Path.Combine(fixture.Path, "dotnet.log");
        Directory.CreateDirectory(binDirectory);
        WriteExecutable(
            fakeDotnet,
            """
            #!/bin/bash
            printf '%s\n' "$*" >> "$DOTNET_TEST_LOG"
            if [[ "${1:-}" == test ]]; then
              results=""
              while [[ $# -gt 0 ]]; do
                if [[ "$1" == --results-directory ]]; then results="$2"; break; fi
                shift
              done
              mkdir -p "$results"
              printf '<TestRun><Results><UnitTestResult testId="one" testName="Fixture.Runs" outcome="Passed" /></Results><TestDefinitions><UnitTest id="one" storage="Fixture.dll"><TestMethod className="Fixture" name="Runs" /></UnitTest></TestDefinitions><ResultSummary outcome="Completed"><Counters executed="1" passed="1" /></ResultSummary></TestRun>\n' > "$results/fake.trx"
              exit 0
            fi
            if [[ "$*" == *"verify-trx"* ]]; then exec "$REAL_DOTNET" "$@"; fi
            exit 0
            """);

        var dotnetPath = TestProcessRunner.Run(
            "/bin/bash",
            ["-c", "command -v dotnet"],
            root,
            TestBudgets.ScriptProcessHangGuard,
            4096);
        Assert.Equal(0, dotnetPath.ExitCode);
        var realDotnet = Encoding.UTF8.GetString(dotnetPath.StandardOutput).Trim();
        var result = TestProcessRunner.Run(
            "env",
            [
                .. DotnetEnvironment(root, realDotnet, fixture.Path),
                $"PATH={binDirectory}:/usr/bin:/bin",
                $"DOTNET_TEST_LOG={log}",
                $"TEST_RESULTS_DIRECTORY={Path.Combine(fixture.Path, "results")}",
                "/bin/bash",
                Path.Combine(root, "tools/scripts/dotnet-test.sh"),
                "--filter", "FullyQualifiedName=Existing.Test",
            ],
            root,
            TestBudgets.ScriptProcessHangGuard,
            64 * 1024);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            "TEST_EVIDENCE_ACCEPTED evidence=trx executed=1",
            Encoding.UTF8.GetString(result.StandardOutput),
            StringComparison.Ordinal);
        Assert.Contains(
            File.ReadAllLines(log),
            line => line.Contains("verify-trx", StringComparison.Ordinal));
    }

}
