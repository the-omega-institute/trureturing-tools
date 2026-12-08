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
    public void HistoricalProjectionSkipsOnlyUnconsumedFields()
    {
        var manifest = JsonNode.Parse(Manifest())!;
        manifest["projects"]![0]!["ci"] = true;
        var historical = EngineeringProjectSchema.ParseBase(manifest.ToJsonString());
        Assert.Single(historical.Projects);
        Assert.Empty(historical.ExternalOwnedTests);
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
        manifest["projects"]![0]!.AsObject().Remove("assembly");
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.ParseBase(manifest.ToJsonString()));
    }

    [Theory]
    [InlineData("duplicate-path")]
    [InlineData("duplicate-assembly")]
    [InlineData("duplicate-partition")]
    [InlineData("duplicate-external")]
    [InlineData("historical-owner")]
    [InlineData("wrong-owner-path")]
    [InlineData("wrong-owner-assembly")]
    [InlineData("wrong-test-assembly")]
    [InlineData("missing-partition")]
    public void ExternalIdentityRequiresAUniqueRegistrationAndMatchingCurrentOwner(string defect)
    {
        const string product = "odd/Program.csproj";
        var manifest = JsonNode.Parse(EngineeringRegistrationFixture.Manifest(
            new EngineeringProjectFixture(product, "Program", "production", [], OwnedTestAssembly: "Published.Tests"),
            new EngineeringProjectFixture("checks/Local.csproj", "Local.Tests", "cross-cutting-test", [], TestPartition: "local")))!;
        var test = JsonNode.Parse("""
            {"path":"checks/Published.csproj","assembly":"Published.Tests","test_partition":"published",
             "owner":{"path":"odd/Program.csproj","assembly":"Program"}}
            """)!.AsObject();
        manifest["external_owned_tests"] = new JsonArray(test);
        switch (defect)
        {
            case "duplicate-path": test["path"] = "checks/Local.csproj"; break;
            case "duplicate-assembly": test["assembly"] = "local.tests"; break;
            case "duplicate-partition": test["test_partition"] = "local"; break;
            case "duplicate-external": manifest["external_owned_tests"]!.AsArray().Add(test.DeepClone()); break;
            case "historical-owner":
                var projects = manifest["projects"]!.AsArray();
                manifest["historical_projects"]!.AsArray().Add(projects[0]!.DeepClone());
                projects.RemoveAt(0);
                break;
            case "wrong-owner-path": test["owner"]!["path"] = "checks/Local.csproj"; break;
            case "wrong-owner-assembly": test["owner"]!["assembly"] = "Different"; break;
            case "wrong-test-assembly": test["assembly"] = "Different.Tests"; break;
            case "missing-partition": test.Remove("test_partition"); break;
        }
        Assert.Throws<InvalidDataException>(() => EngineeringProjectSchema.Parse(manifest.ToJsonString()));
    }
}
