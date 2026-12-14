using StrataLint.TestSupport;
using Xunit;
using TheoryAttribute = Xunit.SkippableTheoryAttribute;

namespace StrataLint.Cache.Release.Tests;

public sealed class LeanCachePublishTests
{
    [Theory]
    [MemberData(nameof(ReleaseCases))]
    public void ReleaseSeedsUsePartitionAndAtomicPublication(string testName)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestRepositoryLayout.FindRoot();
        var result = EngineeringProcess.Process(root, "mise", Arguments(root, testName),
            hangGuard: TestBudgets.LongWorkflowProcessHangGuard, maximumOutputBytes: 1024 * 1024);
        Assert.True(result.Exit == 0,
            result.Text);
    }

    public static IEnumerable<object[]> ReleaseCases()
    {
        var root = TestRepositoryLayout.FindRoot();
        var result = EngineeringProcess.Capture(root, "mise", Arguments(root, "--list"),
            hangGuard: TestBudgets.LongWorkflowProcessHangGuard, maximumOutputBytes: 1024 * 1024);
        if (result.Exit != 0)
            throw new InvalidOperationException("Release fixture case discovery failed:\n" + result.StandardError + result.StandardOutput);

        foreach (var name in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return ["TransportTests." + name];
    }

    private static string[] Arguments(string root, string action) =>
        ["-C", Path.Combine(root, "Meta/cache-publish-contracts"), "exec", "http:trureturing-cache-publish-contracts", "--",
         "trureturing-cache-publish-contracts", "release", "--repository", root, action];
}
