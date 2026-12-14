using System.Text.Json;
using StrataLint.Runtime;
using StrataLint.Cli;
using StrataLint.Engine;

namespace StrataLint.Tests;

[Collection("Lean cache environment")]
public sealed partial class WorktreeCommandTests
{
    [Fact]
    public void RootUsageListsWorktreeCommand()
    {
        var console = new BufferedConsole();

        var exitCode = CliApplication.Run(
            Array.Empty<string>(),
            new StubCliEnvironment(new AdmissionOutcome.InfrastructureFailure("unused")),
            console);

        Assert.Equal(2, exitCode);
        // usage 由 dispatch 表渲染,所以这里验「它列出了每一个实现着的动词」,而不是再抄
        // 一份会漂移的清单——原先那份手抄仍在点名早已删除的 golden-record。
        Assert.Contains("worktree", CliApplication.ImplementedCommands);
        Assert.All(
            CliApplication.ImplementedCommands,
            command => Assert.Contains(command, console.Error, StringComparison.Ordinal));
        Assert.DoesNotContain("|lean-cache|", console.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void CliDispatchesLeanCacheEnsureThroughWorktree()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        StampCache(repository.Path);
        var console = new BufferedConsole();

        var exitCode = CliApplication.Run(
            ["worktree", "ensure-cache"],
            new ProductionCliEnvironment(repository.Path),
            console);

        Assert.Equal(0, exitCode);
        Assert.Contains("present", console.Output, StringComparison.Ordinal);
        Assert.Empty(console.Error);
    }

    [Fact]
    public void WriterEntryConvergesBeforeStartingLakeBuild()
    {
        using var repository = new TemporaryDirectory();
        using var sharedCache = new MathlibCacheFixture();
        using var environment = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        MathlibProjectionFixture.Write(Path.Combine(repository.Path, ".lake"));
        _ = ProjectOleanFixture.Write(repository.Path, "ExistingProject");
        var lake = Path.Combine(environment.Path, "toolchain", "lake");
        Directory.CreateDirectory(Path.GetDirectoryName(lake)!);
        File.WriteAllText(lake, "fake lake\n");
        var runner = new RecordingWorktreeProcessRunner { LakeFileName = lake };

        WithLakeResolutionEnvironment(
            path: environment.Path,
            home: environment.Path,
            action: () =>
            {
                var result = WorktreeCommand.Run(
                    repository.Path,
                    ["with-cache-writer", "--", lake, "build"],
                    runner);

                Assert.True(result.Success, result.Error);
                using var receipt = ParseReceipt(result.Output);
                Assert.Equal(0, receipt.RootElement.GetProperty("mathlib_missing_olean_files").GetInt32());
            });

        Assert.Equal(
            [lake, lake],
            runner.Invocations
                .Where(invocation => invocation.FileName == lake)
                .Select(static invocation => invocation.FileName)
                .ToArray());
        Assert.Equal(
            ["get", "build"],
            runner.Invocations
                .Where(invocation => invocation.FileName == lake)
                .Select(static invocation => invocation.Arguments.Last())
                .ToArray());
        Assert.True(LeanCacheStamp.Matches(
            Path.Combine(repository.Path, ".lake"),
            ReadPins(repository.Path),
            out _));
    }

    [Fact]
    public void WriterEntryReportsMissingMathlibOleansAndContinuesWhenProjectIsWarm()
    {
        using var repository = new TemporaryDirectory();
        using var sharedCache = new MathlibCacheFixture();
        InitializeRepository(repository.Path);
        _ = ProjectOleanFixture.Write(repository.Path, "ExistingProject");
        var runner = new RecordingWorktreeProcessRunner { OmitMathlibOleans = true };

        var result = WorktreeCommand.Run(
            repository.Path,
            ["with-cache-writer", "--", "lake", "build"],
            runner);

        Assert.True(result.Success, result.Error);
        Assert.Contains(
            runner.Invocations,
            static call => call.FileName == "lake" && call.Arguments.SequenceEqual(["build"]));
        Assert.True(Directory.Exists(Path.Combine(repository.Path, ".lake")));
        Assert.True(File.Exists(LeanCacheStamp.PathFor(Path.Combine(repository.Path, ".lake"))));
        using var receipt = ParseReceipt(result.Output);
        Assert.Equal(
            MathlibProjectionFixture.ModuleCount,
            receipt.RootElement.GetProperty("mathlib_missing_olean_files").GetInt32());
        Assert.Contains(
            receipt.RootElement.GetProperty("mathlib_missing_olean_samples").EnumerateArray(),
            sample => sample.GetString() == MathlibProjectionFixture.FirstModule);
    }

    [Fact]
    public void WriterEntryReportsStampedCacheMissingOleansAndStartsCommand()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        StampCache(repository.Path);
        MathlibProjectionFixture.RemoveAllOleans(Path.Combine(repository.Path, ".lake"));
        _ = ProjectOleanFixture.Write(repository.Path, "ExistingProject");
        var runner = new RecordingWorktreeProcessRunner();

        var result = WorktreeCommand.Run(
            repository.Path,
            ["with-cache-writer", "--", "lake", "build"],
            runner);

        Assert.True(result.Success, result.Error);
        Assert.Contains(
            runner.Invocations,
            static call => call.FileName == "lake" && call.Arguments.SequenceEqual(["build"]));
        using var receipt = ParseReceipt(result.Output);
        Assert.Equal(
            MathlibProjectionFixture.ModuleCount,
            receipt.RootElement.GetProperty("mathlib_missing_olean_files").GetInt32());
    }

    [Fact]
    public void WriterEntryContinuesToLakeBuildWhenCacheGetFails()
    {
        using var repository = new TemporaryDirectory();
        using var sharedCache = new MathlibCacheFixture();
        InitializeRepository(repository.Path);
        _ = ProjectOleanFixture.Write(repository.Path, "ExistingProject");
        var runner = new RecordingWorktreeProcessRunner { FailLake = true };

        var result = WorktreeCommand.Run(
            repository.Path,
            ["with-cache-writer", "--", "lake", "build"],
            runner);

        Assert.True(result.Success, result.Error);
        Assert.Contains(
            runner.Invocations,
            static call => call.FileName == "lake" && call.Arguments.SequenceEqual(["build"]));
        using var receipt = ParseReceipt(result.Output);
        Assert.Equal("degraded", receipt.RootElement.GetProperty("status").GetString());
        Assert.Contains(
            "cache get failed",
            receipt.RootElement.GetProperty("reason").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureCacheFailsClosedWhenLakeCannotBeResolved()
    {
        using var repository = new TemporaryDirectory();
        using var environment = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        var runner = new RecordingWorktreeProcessRunner();
        MathlibProjectionFixture.Write(Path.Combine(repository.Path, ".lake"));
        WithLakeResolutionEnvironment(
            path: environment.Path,
            home: environment.Path,
            action: () =>
            {
                var result = WorktreeCommand.Run(repository.Path, ["ensure-cache"], runner);

                Assert.False(result.Success);
                Assert.Empty(result.Output);
                using var receipt = ParseReceipt(result.Error);
                var reason = receipt.RootElement.GetProperty("reason").GetString()!;
                Assert.Contains("LAKE_BIN", reason, StringComparison.Ordinal);
                Assert.Contains(Path.Combine(environment.Path, "lake"), reason, StringComparison.Ordinal);
                Assert.Contains(
                    Path.Combine(environment.Path, ".elan", "bin", "lake"),
                    reason,
                    StringComparison.Ordinal);
            });
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData("--kind")]
    [InlineData("remove")]
    [InlineData("pending")]
    [InlineData("checkpoint")]
    [InlineData("publish")]
    [InlineData("finalize")]
    [InlineData("return")]
    [InlineData("stale")]
    [InlineData("with")]
    [InlineData("validate-branch")]
    public void RetiredWorktreeOperationsDoNotStartAProcess(string verb)
    {
        using var repository = new TemporaryDirectory();
        var result = WorktreeCommand.Run(repository.Path, [verb]);
        Assert.False(result.Success);
        Assert.Equal(64, result.ExitCode);
        Assert.Contains("Chrono", result.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(repository.Path));
    }

    [Fact]
    public void CliDoesNotEmbedTheRetiredWorktreeProtocol()
    {
        Assert.DoesNotContain("clean-lanes", CliApplication.ImplementedCommands);
        Assert.DoesNotContain(typeof(WorktreeCommand).Assembly.GetManifestResourceNames(),
            name => name.StartsWith("WorktreeProtocol.", StringComparison.Ordinal));
    }

    private static void InitializeRepository(string root)
    {
        TestGit.Run(root, "init", "--initial-branch=dev");
        TestGit.Run(root, "config", "user.email", "stratalint@example.invalid");
        TestGit.Run(root, "config", "user.name", "StrataLint Tests");
        File.WriteAllText(Path.Combine(root, "README.md"), "# worktree fixture\n");
        File.WriteAllText(Path.Combine(root, "lean-toolchain"), "leanprover/lean4:v4.31.0\n");
        File.WriteAllText(Path.Combine(root, "lake-manifest.json"), LeanCacheFixtureFile.Manifest());
        StrataLint.TestSupport.RegPackageFixture.Write(root);
        TestGit.Run(root, "add", "README.md", "lean-toolchain", "lake-manifest.json", "Reg", "tools/lean-inspector-reg");
        TestGit.Run(root, "commit", "-m", "fixture baseline");
    }

    private static void StampCache(string root)
    {
        var lake = Path.Combine(root, ".lake");
        Directory.CreateDirectory(lake);
        MathlibProjectionFixture.Write(lake);
        LeanCacheStamp.Write(lake, ReadPins(root));
    }

    private static void WithLakeResolutionEnvironment(string path, string home, Action action)
    {
        var previousLake = Environment.GetEnvironmentVariable("LAKE_BIN");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("LAKE_BIN", null);
            Environment.SetEnvironmentVariable("PATH", path);
            Environment.SetEnvironmentVariable("HOME", home);
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable("LAKE_BIN", previousLake);
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }
    }

    private static LeanPinSet ReadPins(string root) =>
        LeanPinSet.TryReadWorktree(root, out var reason)
        ?? throw new InvalidOperationException(reason);

    private static System.Text.Json.JsonDocument ParseReceipt(string output) =>
        System.Text.Json.JsonDocument.Parse(output["LEAN_CACHE ".Length..]);
}
