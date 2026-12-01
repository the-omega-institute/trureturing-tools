using StrataLint.TestSupport;

namespace StrataLint.Tests;

public sealed partial class TruthReleaseCommandTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NativeExporterMatchesManagedBundleAndDag(bool annotated, bool paired)
    {
        var exporter = Environment.GetEnvironmentVariable("TRUTH_RELEASE_NATIVE_EXPORTER");
        Skip.If(string.IsNullOrEmpty(exporter), "This integration test requires the published Scribe exporter.");
        using var fixture = CreateFixture(annotatedFrozenState: annotated, pairedFrozenState: paired);
        using var original = new TemporaryDirectory();
        using var migrated = new TemporaryDirectory();
        using var dags = new TemporaryDirectory();
        var originalDag = Path.Combine(dags.Path, "original.md");
        var migratedDag = Path.Combine(dags.Path, "migrated.md");

        var baseline = Run(fixture, original.Path, [.. GreenTrustArguments(), "--dag-output", originalDag]);
        var native = Run(fixture, migrated.Path, [.. GreenTrustArguments(), "--dag-output", migratedDag,
            "--native-exporter", exporter!]);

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
