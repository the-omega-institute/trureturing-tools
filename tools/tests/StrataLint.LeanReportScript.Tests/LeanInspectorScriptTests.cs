using StrataLint.Runtime;

namespace StrataLint.LeanReportScript.Tests;

public sealed class LeanInspectorScriptTests
{
    [Fact]
    public void RecordsInvocationLocalBuildWork() => RunContract("build-work", "build_work_contract.py");

    [Fact]
    public void JudgeProducerReuseRequiresARunnableBundleAndPreservesFallback() =>
        RunContract("judge-producer", "judge_producer_contract.py");

    private static void RunContract(string suite, string fixture)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = LeanReportScriptInputs.Root;
        var command = Environment.GetEnvironmentVariable("TRURETURING_CACHE_TEST_CONTRACTS");
        string[] arguments = command is null
            ? ["-B", Path.Combine(root, "tools/tests/StrataLint.ScriptTests/Fixtures", fixture)]
            : [suite, "--repository", root];
        var result = TestProcessRunner.Run(command ?? "python3", arguments, root,
            BoundedProcessRunner.HangDetectionBudget, 1024 * 1024);
        Assert.True(result.ExitCode == 0, System.Text.Encoding.UTF8.GetString(result.StandardOutput) +
            System.Text.Encoding.UTF8.GetString(result.StandardError));
    }
}
