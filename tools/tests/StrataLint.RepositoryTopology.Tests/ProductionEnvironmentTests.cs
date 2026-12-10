using StrataLint.Cli;
using StrataLint.Engine;

namespace StrataLint.RepositoryTopology.Tests;

internal static class TopologyCheckout
{
    internal static string? Admission => Environment.GetEnvironmentVariable("TRURETURING_REPOSITORY_TOPOLOGY_ADMISSION");
    internal static bool UsesArchive => File.Exists(Path.Combine(Root, "Meta/tools-release.json"))
        && (File.Exists(Path.Combine(Root, "tools/Makefile")) || File.Exists(Path.Combine(Root, "tools/scripts/dotnet-test.sh")));
    internal static string Root => Environment.GetEnvironmentVariable("TRURETURING_REPOSITORY_TOPOLOGY_CHECKOUT")
        ?? TestRepositoryLayout.FindRoot();
}

public sealed class ProductionEnvironmentTests
{
    [Fact]
    public void SelfTestIsByteStableAcrossTwoPasses()
    {
        var repositoryRoot = TopologyCheckout.Root;
        if (TopologyCheckout.Admission is { } admission && !TopologyCheckout.UsesArchive)
        {
            (int ExitCode, string Output, string Error) Run() => TestProcessRunner.CaptureText(
                admission, ["selftest"], repositoryRoot, TestBudgets.WorkflowProcessHangGuard, 64 * 1024);
            var installed = Run();
            var repeated = Run();
            Assert.True(installed.ExitCode == 0, installed.Error);
            Assert.True(repeated.ExitCode == 0, repeated.Error);
            CheckOutput(installed.Output, repeated.Output);
            return;
        }

        var environment = new ProductionCliEnvironment(
            repositoryRoot,
            new FakeRepositoryGateway(RawChangeSet.Create(Array.Empty<string>()), null, null),
            new FakeLeanReportSource(null));

        var first = environment.SelfTest(Array.Empty<string>());
        var second = environment.SelfTest(Array.Empty<string>());

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        CheckOutput(first.Output, second.Output);
    }

    private static void CheckOutput(string first, string second)
    {
        Assert.Equal(first, second);
        Assert.Contains("SELFTEST PASS", first, StringComparison.Ordinal);
        Assert.Contains("SL-032", first, StringComparison.Ordinal);
        Assert.DoesNotContain("SL-033", first, StringComparison.Ordinal);
        Assert.Contains("SL-034", first, StringComparison.Ordinal);
    }
}
