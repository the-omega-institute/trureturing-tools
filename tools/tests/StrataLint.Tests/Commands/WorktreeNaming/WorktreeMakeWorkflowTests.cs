using StrataLint.Runtime;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed class WorktreeMakeWorkflowTests
{
    private const string WorktreeInitScriptPath = "tools/scripts/worktree-init.sh";

    [Theory]
    [InlineData("target")]
    [InlineData("target with spaces")]
    public void MakePassesStructuredCreationInputsToChronoAllocator(string targetName)
    {
        if (OperatingSystem.IsWindows()) return;

        using var fixture = new TemporaryDirectory();
        var marker = PrepareFixture(fixture.Path);
        var target = Path.Combine(fixture.Path, targetName);

        var result = RunMake(
            fixture.Path,
            marker,
            "worktree",
            "KIND=sentinel-kind",
            "NAME=w99-foo",
            $"DEST={target}",
            "BASE=HEAD");

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(marker));
        Assert.False(Directory.Exists(target));
        var arguments = System.Text.Encoding.UTF8.GetString(result.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var kindFlag = Array.IndexOf(arguments, "--kind");
        Assert.True(kindFlag >= 0, "worktree adapter must pass --kind");
        Assert.Equal("sentinel-kind", arguments[kindFlag + 1]);
        var nameFlag = Array.IndexOf(arguments, "--name");
        Assert.True(nameFlag >= 0, "worktree adapter must pass --name");
        Assert.Equal("w99-foo", arguments[nameFlag + 1]);
        Assert.DoesNotContain("--branch", arguments);
        var pathFlag = Array.IndexOf(arguments, "--path");
        Assert.True(pathFlag >= 0, "worktree adapter must pass --path");
        Assert.Equal(target, arguments[pathFlag + 1]);
        Assert.Contains("allocate", arguments);
        var selection = Array.IndexOf(arguments, "--selection");
        Assert.True(selection >= 0);
        Assert.Equal("exact", arguments[selection + 1]);
    }

    [Fact]
    public void MakeAllowsAgeBasedReuseSelectionWhenDestinationIsOmitted()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new TemporaryDirectory();
        var marker = PrepareFixture(fixture.Path);

        var result = RunMake(fixture.Path, marker, "worktree", "KIND=math", "NAME=implicit", "BASE=HEAD");

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(marker));
        var arguments = System.Text.Encoding.UTF8.GetString(result.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("allocate", arguments);
        var selection = Array.IndexOf(arguments, "--selection");
        Assert.True(selection >= 0);
        Assert.Equal("any", arguments[selection + 1]);
        var pathFlag = Array.IndexOf(arguments, "--path");
        Assert.True(pathFlag >= 0, "worktree adapter must pass --path");
        Assert.False(Directory.Exists(arguments[pathFlag + 1]));
    }

    [Fact]
    public void ScriptPassesChronoAllocatorErrorAndExitCodeThroughUnchanged()
    {
        if (OperatingSystem.IsWindows()) return;

        using var fixture = new TemporaryDirectory();
        var marker = PrepareFixture(fixture.Path);

        var result = RunScript(
            fixture.Path,
            marker,
            "canonical failure");

        Assert.Equal(23, result.ExitCode);
        Assert.Equal(
            "canonical failure\n",
            System.Text.Encoding.UTF8.GetString(result.StandardError));
        Assert.True(File.Exists(marker));
    }

    private static string PrepareFixture(string fixtureRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("worktree make fixtures require a Unix shell");
        }

        var root = TestRepositoryLayout.FindRoot();
        var scriptDirectory = Path.Combine(fixtureRoot, "tools", "scripts");
        var binDirectory = Path.Combine(fixtureRoot, "bin");
        Directory.CreateDirectory(scriptDirectory);
        Directory.CreateDirectory(binDirectory);
        File.Copy(Path.Combine(root, "Makefile"), Path.Combine(fixtureRoot, "Makefile"));
        File.Copy(
            Path.Combine(root, WorktreeInitScriptPath),
            Path.Combine(fixtureRoot, WorktreeInitScriptPath));
        var profile = Path.Combine(fixtureRoot, "Meta", "worktree-allocator");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "mise.toml"), "[tools]\n");
        var mise = Path.Combine(binDirectory, "mise");
        File.WriteAllText(
            mise,
            "#!/usr/bin/env bash\nprintf 'called\\n' > \"$MISE_TEST_MARKER\"\nprintf '%s\\n' \"$@\"\nif [[ -n \"${MISE_TEST_STDERR:-}\" ]]; then printf '%s\\n' \"$MISE_TEST_STDERR\" >&2; fi\nexit \"${MISE_TEST_EXIT:-0}\"\n");
        File.SetUnixFileMode(
            mise,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        TestGit.Run(fixtureRoot, "init", "--initial-branch=dev");
        return Path.Combine(fixtureRoot, "mise-called");
    }

    private static ProcessOutput RunMake(
        string fixtureRoot,
        string marker,
        params string[] arguments)
    {
        var binDirectory = Path.Combine(fixtureRoot, "bin");
        var commandArguments = new List<string>
        {
            "-c",
            "export PATH=\"$1:/usr/bin:/bin\"; export MISE_TEST_MARKER=\"$2\"; shift 2; exec make --no-print-directory -o install-tools \"$@\"",
            "worktree-make",
            binDirectory,
            marker,
        };
        commandArguments.AddRange(arguments);
        return TestProcessRunner.Run(
            "/bin/bash",
            commandArguments,
            fixtureRoot,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);
    }

    private static ProcessOutput RunScript(
        string fixtureRoot,
        string marker,
        string error)
    {
        var binDirectory = Path.Combine(fixtureRoot, "bin");
        return TestProcessRunner.Run(
            "/bin/bash",
            [
                "-c",
                "export PATH=\"$1:/usr/bin:/bin\"; export MISE_TEST_MARKER=\"$2\"; export MISE_TEST_EXIT=23; export MISE_TEST_STDERR=\"$3\"; exec /bin/bash tools/scripts/worktree-init.sh missing task target HEAD",
                "worktree-script",
                binDirectory,
                marker,
                error,
            ],
            fixtureRoot,
            BoundedProcessRunner.HangDetectionBudget,
            64 * 1024);
    }
}
