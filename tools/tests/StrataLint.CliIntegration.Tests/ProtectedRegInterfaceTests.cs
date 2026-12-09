using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.CliIntegration.Tests;

public sealed class ProtectedRegInterfaceTests
{
    [Fact]
    public void HistoricalGitInventoryRejectsAChangedReader()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "different inventory");
            var error = Assert.Throws<InvalidDataException>(() => HistoricalRegGitInventory.Verify(path));
            Assert.Contains("differs from the issued executable", error.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("git")]
    [InlineData("path")]
    public void ProtectedPackageRequiresAnExactInventoryVersion(string kind)
    {
        var manifest = $$"""{"packages":[{"name":"leanInspectorInterface","type":"{{kind}}"}]}""";
        var raw = RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText(".config/mise/conf.d/reg-interface.toml", "[tools]"),
            RawRepositoryEntry.FromText("Reg/lakefile.toml", "name = \"reg\""),
            RawRepositoryEntry.FromText("Reg/lake-manifest.json", manifest),
            RawRepositoryEntry.FromText("lake-manifest.json", "{}"),
            RawRepositoryEntry.FromText("Meta/inspector-manifests/mise.toml", "[tools]"),
        ]);
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;

        var failure = Assert.Throws<InvalidDataException>(() => CurrentRegInterface.ReadProtected(snapshot));
        Assert.Contains("expected an exact Reg interface inventory version", failure.Message);
    }
}
