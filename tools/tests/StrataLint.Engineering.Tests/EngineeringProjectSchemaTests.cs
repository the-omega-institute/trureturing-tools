using System.Text.Json.Nodes;
using StrataLint.Engineering;
using StrataLint.TestSupport;
using Xunit;

namespace StrataLint.Engineering.Tests;

public sealed class EngineeringProjectSchemaTests
{
    private static string Manifest() => EngineeringRegistrationFixture.Manifest(
        new EngineeringProjectFixture("odd/Program.csproj", "Explicit.Checks", "cross-cutting-test", ["missing/Source.cs"],
            References: ["unavailable/Dependency.csproj"]));

    [Fact]
    public void IdentityDecodeRequiresNoSourceInventoryOrDependencyGraph()
    {
        var declaration = Assert.Single(EngineeringProjectSchema.Parse(Manifest()).Projects);
        Assert.Equal("Explicit.Checks", declaration.Assembly);
        Assert.True(declaration.IsTest);
        Assert.Equal(["unavailable/Dependency.csproj"], declaration.References);
    }

    [Theory]
    [InlineData("assembly", "null")]
    [InlineData("assembly", "\" \"")]
    [InlineData("path", "\"../Outside.csproj\"")]
    [InlineData("role", "\"test\"")]
    [InlineData("references", "[\"a.csproj\",\"a.csproj\"]")]
    [InlineData("owner", "{\"path\":\"p.csproj\",\"assembly\":\"P\"}")]
    [InlineData("test_partition", "null")]
    public void MalformedConsumedIdentityFails(string field, string value)
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["projects"]![0]![field] = JsonNode.Parse(value);
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
    }

    [Theory]
    [InlineData("assembly")]
    [InlineData("references")]
    [InlineData("root_namespace")]
    public void EveryRequiredWireFieldRemainsRequired(string field)
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["projects"]![0]!.AsObject().Remove(field);
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
    }

    [Fact]
    public void DuplicateAndUnknownWirePropertiesReject()
    {
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(
            Manifest().Replace("\"assembly\":", "\"assembly\":\"Other\",\"assembly\":", StringComparison.Ordinal)));
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["discovery"] = true;
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
    }

    [Fact]
    public void RepositoryPathsRetainEmbeddedCodeUnitsAndSegmentBoundaries()
    {
        foreach (var path in new[] { "", "/", "/a", "a/", ".", "..", "a//b", "a/./b", "a/..", "x\\y", "a\0b" })
            Assert.False(RepositoryPathSyntax.IsValid(path), path);
        foreach (var path in new[] { "a", "...", "a/.b/c", "a/\U0001f680", "\ud800" })
            Assert.True(RepositoryPathSyntax.IsValid(path), path);
    }

    [Fact]
    public void DuplicateHistoricalProjectPreservesTheOffendingPath()
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["historical_projects"] = manifest["projects"]!.DeepClone();
        var error = Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
        Assert.Equal("invalid or duplicate engineering project registration: odd/Program.csproj", error.Message);
    }

    [Fact]
    public void RuleInputsRequireUniquePrintableRelativePaths()
    {
        EngineeringProjectSchema.ValidateInputPaths(["a.cs", "A.cs"], "fixture");
        foreach (var input in new[] { "a?", "b*", "../a", "a\tb", " a", "a ", "a:b", "a.cs" })
            Assert.Throws<InvalidDataException>(() =>
                EngineeringProjectSchema.ValidateInputPaths(["a.cs", input], "fixture"));
    }

    [Fact]
    public void HistoricalProjectionSkipsOnlyUnconsumedFields()
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["projects"]![0]!["ci"] = true;
        Assert.Single(EngineeringProjectSchema.ParseBase(manifest.ToJsonString()));
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
        manifest["projects"]![0]!.AsObject().Remove("assembly");
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.ParseBase(manifest.ToJsonString()));
    }
}
