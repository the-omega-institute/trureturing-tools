using System.Text;

namespace StrataLint.Tests;

public sealed class ContributionQueueScriptTests
{
    [Fact]
    public void ReadOnlyQueueHonorsOwnerAndCiBoundaries()
    {
        var root = TestRepositoryLayout.FindRoot();
        var profile = Path.Combine(root, "Meta", "contribution-queue-contract");
        Assert.True(File.Exists(Path.Combine(profile, "mise.toml")), "Missing contribution queue contract profile");
        using var directory = new TemporaryDirectory();
        var result = TestProcessRunner.Run("mise",
            ["-C", profile, "run", "verify"],
            directory.Path, TestBudgets.LongWorkflowProcessHangGuard, 1024 * 1024);
        var output = Encoding.UTF8.GetString(result.StandardOutput);
        Assert.True(result.ExitCode == 0, output + Encoding.UTF8.GetString(result.StandardError));
        Assert.Contains("75 chrono-pr contribution queue CLI scenarios passed", output);
    }
}
