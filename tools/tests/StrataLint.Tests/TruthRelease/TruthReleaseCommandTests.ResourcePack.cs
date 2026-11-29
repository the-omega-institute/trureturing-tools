using System.Text.Json;
using StrataLint.Engine;
using Trureturing.Truth;

namespace StrataLint.Tests;

public sealed partial class TruthReleaseCommandTests
{
    [Theory]
    [InlineData("digest", "scribe pack digest mismatch")]
    [InlineData("missing", "scribe resource pack could not be read")]
    [InlineData("malformed", "scribe resource pack could not be read")]
    public void ResourcePackRejectsInvalidInputWithoutWritingBundle(string input, string diagnostic)
    {
        using var fixture = CreateFixture();
        using var resources = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, [SimpleDefinition(BlueprintGid)]).TotalSha256;
        if (input == "digest") digest = new string('0', 64);
        if (input == "missing") File.Delete(packPath);
        if (input == "malformed") File.WriteAllBytes(packPath, [0xff]);

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest));

        Assert.Equal(2, exitCode);
        Assert.Contains("TRUTH_RELEASE_INVALID", console.Error, StringComparison.Ordinal);
        Assert.Contains(diagnostic, console.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(output.Path));
    }

    [Theory]
    [InlineData("--scribe-pack", "resources.zip")]
    [InlineData("--scribe-pack-digest", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ResourcePackOptionsMustBePaired(string option, string value)
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();
        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), [option, value]);

        Assert.Equal(2, exitCode);
        Assert.Contains(PackUsage, console.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(output.Path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("aaaa")]
    [InlineData("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void ResourcePackRejectsInvalidDigestSyntax(string digest)
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();
        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments("resources.zip", digest));

        Assert.Equal(1, exitCode);
        Assert.Contains(PackUsage, console.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(output.Path));
    }

    [Fact]
    public void ResourcePackMatchesAssemblyBundleByteForByte()
    {
        using var fixture = CreateFixture();
        using var resources = new TemporaryDirectory();
        using var reference = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var (referenceExit, referenceConsole) = Run(fixture, reference.Path, GreenTrustArguments());
        Assert.True(referenceExit == 0, referenceConsole.Error);
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, PackDefinitions(fixture)).TotalSha256;

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest.ToUpperInvariant()));

        Assert.True(exitCode == 0, console.Error);
        var expectedFiles = Directory.GetFiles(reference.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedFiles, Directory.GetFiles(output.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var file in expectedFiles)
            Assert.Equal(File.ReadAllBytes(Path.Combine(reference.Path, file!)), File.ReadAllBytes(Path.Combine(output.Path, file!)));
    }

    [Fact]
    public void ResourcePackUsesPackDocumentContentInsteadOfAssemblyContent()
    {
        using var fixture = CreateFixture();
        using var resources = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, [SimpleDefinition(BlueprintGid)]).TotalSha256;

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest));

        Assert.True(exitCode == 0, console.Error);
        using var graph = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output.Path, "truth-graph.v1.json")));
        Assert.Empty(graph.RootElement.GetProperty("documents").GetProperty("describe_nodes").EnumerateArray());
        Assert.Equal(BlueprintGid, Assert.Single(
            graph.RootElement.GetProperty("documents").GetProperty("document_nodes").EnumerateArray()).GetProperty("gid").GetString());
    }

    [Fact]
    public void ProtectedPublisherAndFullReaderProduceIdenticalBundles()
    {
        using var fixture = CreateFixture();
        using var resources = new TemporaryDirectory();
        using var full = new TemporaryDirectory();
        using var published = new TemporaryDirectory();
        var script = ScribeScriptHost.Execute(fixture.RepositoryRoot, $"Blueprint/{BlueprintGid}.scribe.cs");
        Assert.True(script.IsSuccess, script.Failure?.ToString());
        var other = SimpleDefinition("D5/S0/Carrier/Dependency");
        var path = Path.Combine(resources.Path, "pack.zip");
        var digest = ScribeResourcePack.Write(path, [script.Definition!, other]).TotalSha256;
        var args = PackArguments(path, digest);
        var (fullCode, fullConsole) = Run(fixture, full.Path, GreenTrustArguments(), args);
        Assert.True(fullCode == 0, fullConsole.Error);
        Assert.Contains("scribe_definitions_decoded=2", fullConsole.Output);
        args[0] = "--repository-scribe-pack";
        var (protectedCode, protectedConsole) = Run(fixture, published.Path, GreenTrustArguments(), args);
        Assert.True(protectedCode == 0, protectedConsole.Error);
        Assert.Contains("scribe_definitions_decoded=0", protectedConsole.Output);
        foreach (var file in Directory.GetFiles(full.Path))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(published.Path, Path.GetFileName(file))));
        Assert.Equal(1, Run(fixture, published.Path, ["--commit-on-protected-dev", "false"], args).ExitCode);
    }

    private const string PackUsage = "--scribe-pack FILE --scribe-pack-digest HEX64";

    [Fact]
    public void PublicationReadsPackDefinitionsWithoutAssemblyDiscovery()
    {
        using var fixture = CreateFixture(productionVerifier: true);
        using var resources = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, [SimpleDefinition(BlueprintGid)]).TotalSha256;

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest));

        Assert.True(exitCode == 0, console.Error);
        var verified = TruthReleaseVerification.Verify(output.Path, Assert.Single(
            console.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            part => part.StartsWith("release_digest=", StringComparison.Ordinal))["release_digest=".Length..]);
        Assert.Empty(verified.ReadTruthGraph().Documents.DescribeNodes);
    }

    [Fact]
    public void PublicationProjectsPackWithAnExternalLiteratureReference()
    {
        using var fixture = CreateFixture(productionVerifier: true);
        using var resources = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var definition = DocumentDefinition.Create(ScribeDocument.Create(
            DefinitionDsl.Header(BlueprintGid, "Resource fixture", Anchor.ParseCanonical("lit/fixture2000reference")),
            Heading.Create("Resource fixture"),
            DefinitionDsl.Blocks(DefinitionDsl.Paragraph(DefinitionDsl.Text("Body")))),
            "Blueprint/" + BlueprintGid + ".scribe.cs");
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, [definition]).TotalSha256;

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest));

        Assert.True(exitCode == 0, console.Error);
        Assert.True(File.Exists(Path.Combine(output.Path, TruthReleaseBundleWriter.TruthGraphFileName)));
    }

    [Fact]
    public void PublicationUsesPackDocumentsWhenAdditionalLocalScribeSourcesExist()
    {
        using var fixture = CreateFixture(productionVerifier: true, additionalLocalSource: true);
        using var resources = new TemporaryDirectory();
        using var output = new TemporaryDirectory();
        var packPath = Path.Combine(resources.Path, "resources.zip");
        var digest = ScribeResourcePack.Write(packPath, [SimpleDefinition(BlueprintGid)]).TotalSha256;

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), PackArguments(packPath, digest));

        Assert.True(exitCode == 0, console.Error);
        Assert.Single(TruthReleaseVerification.Verify(output.Path,
            console.Output.Split(' ').Single(part => part.StartsWith("release_digest=", StringComparison.Ordinal))
                ["release_digest=".Length..]).ReadTruthGraph().Documents.Nodes);
    }

    private static string[] PackArguments(string path, string digest) =>
        ["--scribe-pack", path, "--scribe-pack-digest", digest];

    private static DocumentDefinition[] PackDefinitions(Fixture fixture) =>
        [SimpleDefinition(BlueprintGid)];

    private static DocumentDefinition SimpleDefinition(string gid) => DocumentDefinition.Create(
        ScribeDocument.Create(DefinitionDsl.Header(gid, "Resource fixture"), Heading.Create("Resource fixture"),
            DefinitionDsl.Blocks(DefinitionDsl.Paragraph(DefinitionDsl.Text("Body")))),
        "Blueprint/" + gid + ".scribe.cs");
}
