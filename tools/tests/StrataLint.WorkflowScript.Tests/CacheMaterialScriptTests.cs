using System.Text;

namespace StrataLint.WorkflowScript.Tests;

public sealed class CacheMaterialScriptTests
{
    [Fact]
    public void ParallelValidationPreservesCompleteMaterialAndRollback()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestRepositoryLayout.FindRoot();
        var result = TestProcessRunner.Run("mise",
            ["-C", Path.Combine(root, "Meta/cache-publish-contracts"), "exec", "http:trureturing-cache-publish-contracts", "--",
             "trureturing-cache-publish-contracts", "material", "--repository", root],
            root, TestBudgets.LongWorkflowProcessHangGuard, 1024 * 1024);
        Assert.True(result.ExitCode == 0,
            Encoding.UTF8.GetString(result.StandardOutput) + Encoding.UTF8.GetString(result.StandardError));
    }
}
