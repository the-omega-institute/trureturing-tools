using StrataLint.Runtime;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed class StandaloneLeanBootstrapScriptTests
{
    [Fact]
    public void StandaloneTargetBuildsMissingProducerAndRefreshesChangedSource()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new BootstrapFixture();

        const int makeCalls = 3;
        var lakeCalls = new[] { "--log-level=error build", fixture.InspectorBuild, fixture.RegInspectorBuild };
        fixture.AssertSuccess(fixture.Make());
        Assert.Equal(Enumerable.Repeat("candidate-first", makeCalls), fixture.CliCalls);
        Assert.Equal(makeCalls, fixture.BuildCalls.Length);
        Assert.Equal(lakeCalls, fixture.LakeCalls);

        fixture.ChangeSource("candidate-second");
        fixture.AssertSuccess(fixture.Make());
        Assert.Equal(Enumerable.Repeat("candidate-first", makeCalls)
            .Concat(Enumerable.Repeat("candidate-second", makeCalls)), fixture.CliCalls);
        Assert.Equal(2 * makeCalls, fixture.BuildCalls.Length);
        Assert.Equal(lakeCalls.Concat(lakeCalls), fixture.LakeCalls);
    }

    [Fact]
    public void StandaloneTargetPropagatesRealCompilationFailure()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new BootstrapFixture();
        fixture.BreakSource();

        var result = fixture.Make();

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("error CS0103", fixture.Text(result), StringComparison.Ordinal);
        Assert.Empty(fixture.CliCalls);
        Assert.Empty(fixture.LakeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WrapperPreservesProducerFailureAndPrebuiltDispatchDoesNotBuild(bool prebuilt)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new BootstrapFixture();
        if (prebuilt) fixture.AssertSuccess(fixture.Make());
        var builds = fixture.BuildCalls.Length;

        var result = fixture.Wrapper(prebuilt, producerExit: 23);

        Assert.True(result.ExitCode == 23, fixture.Text(result));
        Assert.Equal(builds + (prebuilt ? 0 : 1), fixture.BuildCalls.Length);
        Assert.Equal(prebuilt ? 4 : 1, fixture.CliCalls.Length);
        Assert.Equal(prebuilt
            ? new[] { "--log-level=error build", fixture.InspectorBuild, fixture.RegInspectorBuild, "build" }
            : new[] { "build" }, fixture.LakeCalls);
    }

    [Fact]
    public void MissingExplicitPrebuiltProducerFailsWithoutBootstrapping()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new BootstrapFixture();

        var result = fixture.Wrapper(prebuilt: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(fixture.BuildCalls);
        Assert.Empty(fixture.CliCalls);
        Assert.Empty(fixture.LakeCalls);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private sealed class BootstrapFixture : IDisposable
    {
        private readonly string projectDirectory;
        private readonly string producerDll;
        private readonly string producerVariable;
        private readonly TemporaryDirectory temporary = new();
        private readonly string root;
        private readonly string bin;

        internal BootstrapFixture()
        {
            const string projectName = "StrataLint.Lean";
            const string assemblyName = projectName;
            projectDirectory = "tools/" + projectName;
            producerDll = projectDirectory + "/bin/Release/net10.0/" + assemblyName + ".dll";
            producerVariable = "STRATALINT_LEAN_PRODUCER_DLL";
            root = Path.Combine(temporary.Path, "candidate with spaces");
            bin = Path.Combine(temporary.Path, "bin");
            ScriptHarnessScratch.EnsureDirectory(bin);
            foreach (var path in new[] { "Makefile", WrapperPath,
                "tools/scripts/worktree/lean-git/git" })
                ScriptHarnessScratch.CopyScriptInto(Path.Combine(TestRepositoryLayout.FindRoot(), path), Path.Combine(root, path));
            var physicalRoot = TestProcessRunner.Run("/bin/pwd", ["-P"], root,
                TestBudgets.ScriptProcessHangGuard, 1024);
            AssertSuccess(physicalRoot);
            root = Encoding.UTF8.GetString(physicalRoot.StandardOutput).Trim();
            AssertSuccess(TestProcessRunner.Run("git", ["init", "--quiet", root], root,
                TestBudgets.ScriptProcessHangGuard, 1024));
            Write(projectDirectory + "/" + projectName + ".csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <AssemblyName>{{assemblyName}}</AssemblyName>
                    <EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>
                  </PropertyGroup>
                  <Target Name="RecordBootstrap" BeforeTargets="Build">
                    <WriteLinesToFile File="$(MSBuildProjectDirectory)/../../bootstrap.log" Lines="build" Overwrite="false" />
                  </Target>
                </Project>
                """);
            ChangeSource("candidate-first");
            WriteExecutable(Path.Combine(bin, "lake"), """
                printf '%s\n' "$*" >> "$LEAN_BOOTSTRAP_ROOT/lake.log"
                exit "$LEAN_BOOTSTRAP_PRODUCER_EXIT"
                """);
            WriteExecutable(Path.Combine(bin, "gh"), "exit 97");
        }

        internal string[] CliCalls => Calls("cli.log");
        internal string[] BuildCalls => Calls("bootstrap.log");
        internal string[] LakeCalls => Calls("lake.log");
        internal string InspectorBuild => $"--log-level=error -d {root}/tools/lean-inspector build";
        internal string RegInspectorBuild => $"--log-level=error -d {root}/tools/lean-inspector-reg build";

        internal void ChangeSource(string marker) => Write(projectDirectory + "/Program.cs", $$"""
            using System;
            using System.Diagnostics;
            using System.IO;
            var root = Environment.GetEnvironmentVariable("LEAN_BOOTSTRAP_ROOT");
            File.AppendAllText(Path.Combine(root, "cli.log"), "{{marker}}\n");
            if (args.Length < 3 || args[0] != "with-cache-reader" || args[1] != "--") return 92;
            var start = new ProcessStartInfo(args[2]) { UseShellExecute = false };
            foreach (var argument in args[3..]) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            process.WaitForExit();
            return process.ExitCode;
            """);

        internal void BreakSource() => Write(projectDirectory + "/Program.cs", "return MissingBootstrapSymbol;\n");

        internal ProcessOutput Make() => Run(false, 0, "make", "-o", "install-tools",
            "-o", "install-reg-interface", "-C", root, "lean", "FULL_BUILD=1");

        internal ProcessOutput Wrapper(bool prebuilt, int producerExit = 0) => Run(prebuilt, producerExit,
            "/bin/bash", Path.Combine(root, WrapperPath), "lake", "build");

        internal string Text(ProcessOutput result) => Encoding.UTF8.GetString(result.StandardOutput) + Encoding.UTF8.GetString(result.StandardError);
        internal void AssertSuccess(ProcessOutput result) => Assert.True(result.ExitCode == 0, Text(result));

        private ProcessOutput Run(bool prebuilt, int producerExit, params string[] command) => TestProcessRunner.Run("/usr/bin/env",
            new[]
            {
                $"PATH={bin}:{Environment.GetEnvironmentVariable("PATH")}",
                $"LEAN_BOOTSTRAP_ROOT={root}",
                $"LEAN_BOOTSTRAP_PRODUCER_EXIT={producerExit}",
                $"{producerVariable}={(prebuilt ? Path.Combine(root, producerDll) : "")}",
                "FULL_BUILD=1",
                "DOTNET_CLI_UI_LANGUAGE=en-US",
            }.Concat(command), temporary.Path, TestBudgets.LongWorkflowProcessHangGuard, 1024 * 1024);

        private string[] Calls(string name) => ScriptHarnessScratch.ReadRecordedCalls(Path.Combine(root, name));
        private const string WrapperPath = "tools/scripts/worktree/lean-cache-run.sh";

        private void Write(string path, string content)
        {
            var full = Path.Combine(root, path);
            ScriptHarnessScratch.EnsureDirectory(Path.GetDirectoryName(full)!);
            ScriptHarnessScratch.WriteScratchText(full, content);
        }

        private static void WriteExecutable(string path, string body)
        {
            // Process.Start requires a BOM-free shebang for direct script execution.
            ScriptHarnessScratch.WriteScratchText(path, "#!/bin/bash\nset -euo pipefail\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => temporary.Dispose();
    }
}
