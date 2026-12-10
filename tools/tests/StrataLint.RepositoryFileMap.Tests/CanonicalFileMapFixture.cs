using System.Collections.Immutable;
using System.Text.Json;
using StrataLint.FileMap;
using StrataLint.EngineeringScope;

namespace StrataLint.RepositoryFileMap.Tests;

[CollectionDefinition(nameof(CanonicalFileMapCollection))]
public sealed class CanonicalFileMapCollection : ICollectionFixture<CanonicalFileMapFixture>;

public sealed class CanonicalFileMapFixture
{
    // The test host reads one fixed repository. Synthetic mutation fixtures keep
    // their own inputs; only these canonical-source assertions share the result.
    // These assertions consume registry references, data-verifier entries,
    // and the Blueprint Markdown pattern. Keep the complete path index and
    // global registry/actor/inventory checks without reading unrelated bodies.
    private readonly Lazy<ImmutableArray<FileMapFinding>> findings = new(() =>
        Inspect(new FileMapInspectionScope(
            ["Blueprint/D5/S0/Carrier/Ring.md", "Meta/ci-cache-paths.json", "Meta/ci-checks.json",
             "Meta/ci-units.json", "Meta/engineering-projects.json", "lean-report-inputs.json"],
            Actors: true, Inventory: true)));

    internal ImmutableArray<FileMapFinding> Findings => findings.Value;

    internal static ImmutableArray<FileMapFinding> Inspect(FileMapInspectionScope? scope = null)
    {
        var root = TestRepositoryLayout.FindFileMapRoot();
        if (Environment.GetEnvironmentVariable("TRURETURING_FILEMAP_TEST_CHECKOUT") is null
            || File.Exists(Path.Combine(root, "Meta", "tools-release.json"))
            || Directory.Exists(Path.Combine(root, "tools")))
            return FileMapPolicy.InspectRepository(root, scope: scope).ToImmutableArray();

        // An archive-free consumer resolves actor implementations through its
        // pinned FILEMAP command. Give it the same paths, actor and inventory scope.
        var arguments = new List<string> { "--silent", "--no-print-directory", "filemap-conform" };
        string? scopeFile = null;
        try
        {
            if (scope is not null)
            {
                scopeFile = Path.GetTempFileName();
                File.WriteAllText(scopeFile, JsonSerializer.Serialize(scope,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
                arguments.Add("FILEMAP_SCOPE=" + scopeFile);
            }
            var (exit, output, error) = TestProcessRunner.CaptureText("make", arguments, root,
                TimeSpan.FromMinutes(15), 16 * 1024 * 1024);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (scope is not null)
            {
                Assert.Equal(FileMapConformCommand.DescribeScope(scope).TrimEnd(), lines.FirstOrDefault());
                lines = lines[1..];
            }
            // Make returns 2 for both a policy finding and a broken invocation.
            // A broken invocation cannot stand in for a completed inspection.
            Assert.DoesNotContain("INFRASTRUCTURE_FAILURE", output + error, StringComparison.Ordinal);
            Assert.True(exit == (lines.Length == 0 ? 0 : 2), $"FILEMAP exit {exit}: {output}\n{error}");
            return lines.Select(line =>
            {
                var space = line.IndexOf(' ');
                var separator = line.IndexOf(": ", StringComparison.Ordinal);
                if (!line.StartsWith("FILEMAP-", StringComparison.Ordinal) || space < 8 || separator <= space)
                    throw new InvalidDataException("Unexpected FILEMAP output: " + line);
                return new FileMapFinding(line[..space], line[(space + 1)..separator], line[(separator + 2)..]);
            }).ToImmutableArray();
        }
        finally
        {
            if (scopeFile is not null) File.Delete(scopeFile);
        }
    }
}
