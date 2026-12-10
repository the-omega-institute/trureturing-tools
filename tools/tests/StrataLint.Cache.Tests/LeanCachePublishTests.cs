using StrataLint.TestSupport;
using Xunit;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace StrataLint.Cache.Tests;

public sealed class LeanCachePublishTests
{
    [Fact]
    public void PrPreparationActivatesOnlyForSourceHeadOrActualMerge() =>
        Run("pr", "pr_cache_contract.py");

    [Fact]
    public void ActionsSeedsValidateRestoreAndSnapshotMaterial() =>
        Run("snapshot", "cache_snapshot_contract.py", "SnapshotContracts");

    [Fact]
    public void ActionsInputPartitionUsesPinnedGenerationAndElanKey() =>
        Run("partition", "lean_input_contract.py", "PartitionTests");

    private static void Run(string suite, string fixture, params string[] arguments)
    {
        if (OperatingSystem.IsWindows()) return;
        var command = Environment.GetEnvironmentVariable("TRURETURING_CACHE_TEST_CONTRACTS");
        var root = command is null ? TestRepositoryLayout.FindRoot()
            : Environment.GetEnvironmentVariable("TRURETURING_CACHE_TEST_INPUTS")
                ?? throw new DirectoryNotFoundException("Missing cache publication test inputs");
        string[] args = command is null
            ? ["-B", Path.Combine(root, "tools/tests/StrataLint.ScriptTests/Fixtures", fixture), ..arguments]
            : [suite, "--repository", root];
        var result = EngineeringProcess.Process(root, command ?? "python3", args,
            hangGuard: TestBudgets.LongWorkflowProcessHangGuard, maximumOutputBytes: 1024 * 1024);
        Assert.True(result.Exit == 0, result.Text);
    }
}
