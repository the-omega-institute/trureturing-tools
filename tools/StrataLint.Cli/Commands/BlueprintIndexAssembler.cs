using System.Collections.Immutable;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;
using StrataLint.Scribe;
using Trureturing.Truth;

namespace StrataLint.Cli;

internal static class BlueprintIndexAssembler
{
    private const string SourcePrefix = "Blueprint/";
    private const string SourceSuffix = ".scribe.cs";
    private const string ProjectionSuffix = ".md";

    internal static ImmutableArray<byte> Assemble(RepositorySnapshot snapshot, TruthReleaseBase? prior = null,
        string? nativeReuse = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Dictionary<string, JsonElement>? reusable = null;
        var plan = prior is not null && nativeReuse is not null ? ReadPlan(nativeReuse, prior.Changes) : null;
        if (prior is not null && (plan is null ? !prior.Changes.Any(FileMapDocuments.IsPolicyPath) : plan.Mode != "rebuild"))
        {
            var bytes = File.ReadAllBytes(Path.Combine(prior.DirectoryPath, TruthReleaseBundleWriter.BlueprintIndexFileName));
            if (plan is null ? !prior.Changes.Any(IsBlueprintInput) : plan.Mode == "reuse")
                return ImmutableArray.Create(bytes);
            using var index = JsonDocument.Parse(bytes);
            reusable = index.RootElement.GetProperty("entries").EnumerateArray()
                .ToDictionary(entry => entry.GetProperty("gid").GetString()!, entry => entry.Clone(), StringComparer.Ordinal);
        }
        var fileMap = FileMapLoader.LoadSnapshot(snapshot);
        var sources = snapshot.Files.Values
            .Where(static file => file.Path.Value.StartsWith(SourcePrefix, StringComparison.Ordinal)
                && file.Path.Value.EndsWith(SourceSuffix, StringComparison.Ordinal))
            .OrderBy(static file => file.Path.Value, StringComparer.Ordinal)
            .ToArray();
        if (sources.Length == 0)
        {
            throw new FormatException("immutable revision contains no Blueprint .scribe.cs sources.");
        }

        var sourcePaths = sources.Select(static file => file.Path.Value).ToHashSet(StringComparer.Ordinal);
        var projectionPaths = snapshot.Files.Values
            .Where(static file => file.Path.Value.StartsWith(SourcePrefix, StringComparison.Ordinal)
                && file.Path.Value.EndsWith(ProjectionSuffix, StringComparison.Ordinal))
            .Select(static file => file.Path.Value)
            .ToHashSet(StringComparer.Ordinal);
        var expectedProjectionPaths = sourcePaths
            .Select(static path => path[..^SourceSuffix.Length] + ProjectionSuffix)
            .ToHashSet(StringComparer.Ordinal);
        if (!projectionPaths.SetEquals(expectedProjectionPaths))
        {
            throw new FormatException("Blueprint .scribe.cs sources and .md projections are not paired.");
        }

        var gids = new HashSet<string>(StringComparer.Ordinal);
        var entries = sources.Select(source =>
        {
            var sourcePath = source.Path.Value;
            var projectionPath = sourcePath[..^SourceSuffix.Length] + ProjectionSuffix;
            var gid = sourcePath[SourcePrefix.Length..^SourceSuffix.Length];
            if (!Gid.TryParse(gid, out _) || !gids.Add(gid))
            {
                throw new FormatException($"Blueprint source has invalid or duplicate gid: {gid}");
            }

            if (reusable is not null && (plan is null
                    ? !prior!.Changes.Contains(sourcePath) && !prior.Changes.Contains(projectionPath)
                    : !plan.Affected.Contains(gid))
                && reusable.TryGetValue(gid, out var previous))
                return previous;
            var projection = RequiredFile(snapshot, projectionPath);
            return JsonSerializer.SerializeToElement(new
            {
                gid,
                source = Artifact(source),
                projection = Artifact(projection),
                filemap = new
                {
                    source = Metadata(UniqueMatch(fileMap, sourcePath)),
                    projection = Metadata(UniqueMatch(fileMap, projectionPath)),
                },
            });
        }).OrderBy(static entry => entry.GetProperty("gid").GetString(), StringComparer.Ordinal).ToArray();

        var element = JsonSerializer.SerializeToElement(new
        {
            schema = "blueprint-index.v1",
            entries,
        });
        return StructuredCanonicalWriter.WriteJson(element);
    }

    private sealed record ReusePlan(string Mode, HashSet<string> Affected);

    private static ReusePlan ReadPlan(string reader, IReadOnlySet<string> changes)
    {
        try
        {
            var result = BoundedProcessRunner.Run(Path.GetFullPath(reader), ["index-reuse"], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, JsonSerializer.SerializeToUtf8Bytes(changes));
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Blueprint reuse selector exited with {result.ExitCode}.");
            var plan = JsonSerializer.Deserialize<ReusePlan>(result.StandardOutput, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false,
            });
            if (plan?.Affected is null || plan.Mode is not ("rebuild" or "entries" or "reuse")
                || (plan.Mode == "entries") != (plan.Affected.Count > 0) || plan.Affected.Contains(null!))
                throw new FormatException("Invalid Blueprint reuse plan.");
            return plan;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not execute the selected Blueprint reuse selector.", error);
        }
    }

    private static bool IsBlueprintInput(string path) =>
        path.StartsWith(SourcePrefix, StringComparison.Ordinal)
        && (path.EndsWith(SourceSuffix, StringComparison.Ordinal) || path.EndsWith(ProjectionSuffix, StringComparison.Ordinal));

    private static object Artifact(RepositoryFile file) => new
    {
        path = file.Path.Value,
        sha256 = "sha256:" + Sha256Sums.HashHex(file.RawBytes.AsSpan()),
    };

    private static object Metadata(FileMapEntry entry) => new
    {
        pattern = entry.Pattern,
        kind = entry.Kind.ToString().ToLowerInvariant(),
        produced_by = entry.ProducedBy,
        consumed_by = entry.ConsumedBy,
        verified_by = entry.VerifiedBy,
        artifact_id = entry.ArtifactId,
        runtime_disposition = entry.RuntimeDisposition,
    };

    private static FileMapEntry UniqueMatch(FileMapManifest fileMap, string path)
    {
        var matches = fileMap.Match(path);
        return matches.Length == 1
            ? matches[0]
            : throw new FormatException(
                $"FILEMAP must classify Blueprint path exactly once: {path} (matches={matches.Length}).");
    }

    private static RepositoryFile RequiredFile(RepositorySnapshot snapshot, string path) =>
        snapshot.TryGetFile(path, out var file)
            ? file
            : throw new FormatException($"immutable revision is missing {path}.");
}
