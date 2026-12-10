using StrataLint.Runtime;
using StrataLint.Engine;

namespace StrataLint.LeanReportScript.Tests;

public sealed class LeanInspectorScriptTests
{
    [Fact]
    public void RecordsInvocationLocalBuildWork()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestRepositoryLayout.FindRoot();
        var result = TestProcessRunner.Run("mise",
            ["-C", Path.Combine(root, "Meta/cache-publish-contracts"), "exec", "http:trureturing-cache-publish-contracts", "--",
             "trureturing-cache-publish-contracts", "build-work", "--repository", root], root,
            BoundedProcessRunner.HangDetectionBudget, 1024 * 1024);
        Assert.True(result.ExitCode == 0, System.Text.Encoding.UTF8.GetString(result.StandardOutput) +
            System.Text.Encoding.UTF8.GetString(result.StandardError));
    }

    [Fact]
    public void JudgeProducerReuseRequiresARunnableBundleAndPreservesFallback()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestRepositoryLayout.FindRoot();
        var result = TestProcessRunner.Run("mise",
            ["-C", Path.Combine(root, "Meta/cache-publish-contracts"), "exec", "http:trureturing-cache-publish-contracts", "--",
             "trureturing-cache-publish-contracts", "judge-producer", "--repository", root], root,
            BoundedProcessRunner.HangDetectionBudget, 1024 * 1024);
        Assert.True(result.ExitCode == 0, System.Text.Encoding.UTF8.GetString(result.StandardOutput) +
            System.Text.Encoding.UTF8.GetString(result.StandardError));
    }

}
