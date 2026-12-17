using StrataLint.Engine;
using StrataLint.TestSupport;

namespace StrataLint.Tests;

public sealed partial class TruthReleaseCommandTests
{
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeTopologyMatchesEveryManagedArtifact(bool annotated, bool paired)
    {
        var program = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_TOPOLOGY");
        Skip.If(string.IsNullOrEmpty(program), "This integration test needs the Scribe topology command.");
        CompareBundleAndDag(annotated, paired, "--native-topology", program!, "--native-graph", program!,
            "--native-snapshot", program!, "--native-exporter", program!, "--native-bundler", program!);
    }

    [Fact]
    public void NativeTopologyRejectsDifferentInput()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = CreateFixture();
        using var executable = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var program = Path.Combine(executable.Path, "selector");
        File.WriteAllText(program, "#!/bin/sh\ncat >/dev/null\nprintf '%s' '{\"request\":\"wrong\"}'\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var failed = Run(fixture, output.Path, [.. GreenTrustArguments(), "--native-topology", program]);
        Assert.Equal(2, failed.ExitCode);
        Assert.Contains("different report projection", failed.Console.Error);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeGraphMatchesEveryManagedArtifact(bool annotated, bool paired)
    {
        var writer = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_GRAPH");
        Skip.If(string.IsNullOrEmpty(writer), "This integration test needs the Scribe graph writer.");
        CompareBundleAndDag(annotated, paired, "--native-graph", writer!, "--native-snapshot", writer!,
            "--native-bundler", writer!);
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeSnapshotMatchesEveryManagedArtifact(bool annotated, bool paired)
    {
        var writer = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_SNAPSHOT");
        Skip.If(string.IsNullOrEmpty(writer), "This integration test needs the Scribe snapshot writer.");
        CompareBundleAndDag(annotated, paired, "--native-snapshot", writer!, "--native-bundler", writer!);
    }

    [SkippableTheory]
    [InlineData("", null)]
    [InlineData("lean\nsecond", null)]
    [InlineData(null, "{")]
    [InlineData(null, "{\"packages\":[]}")]
    [InlineData(null, "{\"packages\":[{\"name\":\"mathlib\",\"rev\":\"a\"},{\"name\":\"mathlib\"}]}")]
    public void NativeSnapshotPreservesRejection(string? toolchain, string? manifest)
    {
        var writer = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_SNAPSHOT");
        Skip.If(string.IsNullOrEmpty(writer), "This integration test needs the Scribe snapshot writer.");
        using var fixture = CreateFixture(snapshotToolchain: toolchain, snapshotManifest: manifest);
        using var output = new TemporaryDirectory();
        var baseline = Run(fixture, output.Path, GreenTrustArguments());
        var native = Run(fixture, output.Path, [.. GreenTrustArguments(), "--native-snapshot", writer!]);
        Assert.Equal(2, baseline.ExitCode);
        Assert.Equal(baseline.ExitCode, native.ExitCode);
        Assert.Equal(baseline.Console.Error, native.Console.Error);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeBundlerMatchesEveryManagedArtifact(bool annotated, bool paired)
    {
        var bundler = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_BUNDLER");
        Skip.If(string.IsNullOrEmpty(bundler), "This integration test needs the Scribe bundle writer.");
        CompareBundleAndDag(annotated, paired, "--native-bundler", bundler!);
    }

    [Fact]
    public void SelectedSnapshotRejectsDifferentPublicationInput()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = CreateFixture();
        using var baseline = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var original = Run(fixture, baseline.Path, GreenTrustArguments());
        Assert.True(original.ExitCode == 0, original.Console.Error);
        var source = File.ReadAllText(Path.Combine(baseline.Path, "source-snapshot.v1.json"));
        var mixed = source.Replace(ProducerCommit, new string('d', 40), StringComparison.Ordinal);
        Assert.NotEqual(source, mixed);
        var writer = Path.Combine(baseline.Path, "writer");
        File.WriteAllText(writer, "#!/bin/sh\ncat >/dev/null\ncat <<'END'\n" + mixed + "\nEND\n");
        File.SetUnixFileMode(writer, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var failed = Run(fixture, output.Path, [.. GreenTrustArguments(), "--native-snapshot", writer]);
        Assert.Equal(2, failed.ExitCode);
        Assert.Contains("different source or payload", failed.Console.Error);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [Fact]
    public void SelectedBundlerMustProduceARelease()
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();
        foreach (var bundler in new[] { Path.Combine(output.Path, "absent"), "/usr/bin/true" })
        {
            var failed = Run(fixture, output.Path, [.. GreenTrustArguments(), "--native-bundler", bundler]);
            Assert.Equal(2, failed.ExitCode);
            Assert.Empty(Directory.EnumerateFiles(output.Path));
        }
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativePublicationMatchesManagedBundleAndDag(bool annotated, bool paired)
    {
        var checker = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_CLOSURE");
        var exporter = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_EXPORTER");
        var bundler = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_BUNDLER");
        Skip.If(string.IsNullOrEmpty(checker) || string.IsNullOrEmpty(exporter) || string.IsNullOrEmpty(bundler),
            "This integration test requires the closure checker, exporter and bundle writer.");
        CompareBundleAndDag(annotated, paired, "--native-closure", checker!, "--native-exporter", exporter!,
            "--native-bundler", bundler!);
    }

    [Fact]
    public void PublicationStatesRequireExactlyTheRequestedModulesAndKnownStates()
    {
        var first = RepoPath.CreateKnown("D5/A.lean");
        var second = RepoPath.CreateKnown("D5/B.lean");
        const string a = """{"path":"D5/A.lean","state":"Open"}""";
        const string b = """{"path":"D5/B.lean","state":"Tail"}""";
        var states = LeanClosureValidator.ReadPublicationStates([first, second], $"[{a},{b}]");
        Assert.Equal(TruthState.Open, states[first]);
        Assert.Equal(TruthState.Tail, states[second]);
        foreach (var invalid in new[] { "[]", $"[{a}]", $"[{a},{a}]", $"[{b},{a}]", $"[{a},{b},{a}]",
            $"[{a},{b.Replace("Tail", "Semantic", StringComparison.Ordinal)}]" })
            Assert.Throws<InvalidOperationException>(
                () => LeanClosureValidator.ReadPublicationStates([first, second], invalid));
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeClosureMatchesManagedBundleAndDag(bool annotated, bool paired)
    {
        var checker = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_CLOSURE");
        Skip.If(string.IsNullOrEmpty(checker), "This integration test requires the issued Lean closure checker.");
        CompareBundleAndDag(annotated, paired, "--native-closure", checker!);
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeClosureAndExporterMatchManagedBundleAndDag(bool annotated, bool paired)
    {
        var checker = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_CLOSURE");
        var exporter = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_EXPORTER");
        Skip.If(string.IsNullOrEmpty(checker) || string.IsNullOrEmpty(exporter),
            "This integration test requires both published programs.");
        CompareBundleAndDag(annotated, paired, "--native-closure", checker!, "--native-exporter", exporter!);
    }

    [Fact]
    public void SelectedClosureMustStartAndAcknowledgeBeforePublication()
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();
        foreach (var checker in new[] { Path.Combine(output.Path, "absent"), "/usr/bin/true" })
        {
            var failed = Run(fixture, output.Path, [.. GreenTrustArguments(), "--native-closure", checker]);
            Assert.Equal(2, failed.ExitCode);
            Assert.Contains("closure", failed.Console.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(output.Path));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeExporterMatchesManagedBundleAndDag(bool annotated, bool paired)
    {
        var exporter = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_EXPORTER");
        Skip.If(string.IsNullOrEmpty(exporter), "This integration test requires the published Scribe exporter.");
        CompareBundleAndDag(annotated, paired, "--native-exporter", exporter!);
    }

    private static void CompareBundleAndDag(bool annotated, bool paired, params string[] programs)
    {
        using var fixture = CreateFixture(annotatedFrozenState: annotated, pairedFrozenState: paired);
        using var original = new TemporaryDirectory();
        using var migrated = new TemporaryDirectory();
        using var dags = new TemporaryDirectory();
        var originalDag = Path.Combine(dags.Path, "original.md");
        var migratedDag = Path.Combine(dags.Path, "migrated.md");

        var baseline = Run(fixture, original.Path, [.. GreenTrustArguments(), "--dag-output", originalDag]);
        var native = Run(fixture, migrated.Path, [.. GreenTrustArguments(), "--dag-output", migratedDag,
            .. programs]);

        Assert.True(baseline.ExitCode == 0, baseline.Console.Error);
        Assert.True(native.ExitCode == 0, native.Console.Error);
        var files = Directory.GetFiles(original.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(files, Directory.GetFiles(migrated.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var file in files)
            Assert.Equal(File.ReadAllBytes(Path.Combine(original.Path, file!)),
                File.ReadAllBytes(Path.Combine(migrated.Path, file!)));
        Assert.Equal(File.ReadAllBytes(originalDag), File.ReadAllBytes(migratedDag));
    }
}
