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
        var result = RunContract(testName, TestBudgets.LongWorkflowProcessHangGuard);
        Assert.True(result.Exit == 0,
            result.Text);
    }

    public static IEnumerable<object[]> ReleaseCases()
    {
        var result = RunContract("--list", TestBudgets.ScriptProcessHangGuard);
        if (result.Exit != 0)
            throw new InvalidOperationException("Release fixture case discovery failed:\n" + result.Text);

        foreach (var name in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return ["TransportTests." + name];
    }

    private static (int Exit, string Text) RunContract(string argument, TimeSpan hangGuard)
    {
        var command = Environment.GetEnvironmentVariable("TRURETURING_CACHE_TEST_CONTRACTS");
        var checkout = Environment.GetEnvironmentVariable("TRURETURING_CACHE_TEST_INPUTS");
        if (command is null)
        {
            var root = checkout ?? TestRepositoryLayout.FindRoot();
            var fixture = Path.Combine(root, "tools/tests/StrataLint.ScriptTests/Fixtures/lean_seed_contract.py");
            return EngineeringProcess.Process(root, "python3", ["-B", fixture, argument],
                hangGuard: hangGuard, maximumOutputBytes: 1024 * 1024);
        }

        var inputs = checkout
            ?? throw new DirectoryNotFoundException("Missing cache release test inputs");
        return EngineeringProcess.Process(inputs, command, ["release", "--repository", inputs, argument],
            hangGuard: hangGuard, maximumOutputBytes: 1024 * 1024);
    }
}
