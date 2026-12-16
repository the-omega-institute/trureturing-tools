using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private static ImmutableArray<RuleFinding> CurrentCapacity(CurrentRuleContext context) =>
        CurrentCapacity(context.Current);

    internal static ImmutableArray<RuleFinding> CurrentCapacity(RepositorySnapshot current) =>
        CurrentCapacity(current, AppContext.BaseDirectory);

    internal static ImmutableArray<RuleFinding> CurrentCapacity(RepositorySnapshot current, string applicationDirectory)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        RepositoryFile[] materials;
        try { materials = RegisteredCheckMaterials.Read(current, "SL-003", applicationDirectory); }
        catch (InvalidDataException exception)
        {
            return [new RuleFinding(RegisteredCheckMaterials.PathIn(current), exception.Message)];
        }
        var selected = materials.Where(static file => !IsArtifactLineCapacityExcluded(file.Path.Value));
        if (Environment.GetEnvironmentVariable("TRURETURING_CURRENT_CAPACITY") is { } evaluator)
            return InstalledCapacity(evaluator, selected, CapacityPathsByDirectory(current.Files.Keys));
        foreach (var material in selected)
        {
            var path = material.Path;
            var count = CountArtifactLines(material.Text);
            if (count > ArtifactHardLineLimit)
                findings.Add(new(path.Value, $"artifact exceeds {ArtifactHardLineLimit} lines"));
            else if (count > ArtifactSoftLineLimit)
                findings.Add(new(path.Value, $"artifact spans {count} lines (soft limit {ArtifactSoftLineLimit}, hard limit {ArtifactHardLineLimit})", AdmissionEffect.Observe));
        }
        foreach (var (directory, paths) in CapacityPathsByDirectory(current.Files.Keys))
            if (paths.Count > DirectoryToleranceLimit)
                findings.Add(new(directory, $"directory contains {paths.Count} files (repository tolerance {DirectoryToleranceLimit})"));
        return findings.ToImmutable();
    }

    private sealed record CapacityResult(
        [property: JsonRequired] string Path,
        [property: JsonRequired] string Message,
        [property: JsonRequired] bool Observe);

    private static ImmutableArray<RuleFinding> InstalledCapacity(string evaluator, IEnumerable<RepositoryFile> files,
        Dictionary<string, HashSet<string>> directories)
    {
        if (!Path.IsPathFullyQualified(evaluator) || !File.Exists(evaluator))
            throw new InvalidDataException("missing installed current capacity evaluator");
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            soft = ArtifactSoftLineLimit,
            hard = ArtifactHardLineLimit,
            tolerance = DirectoryToleranceLimit,
            artifacts = files.Select(file => new { path = file.Path.Value, count = CountArtifactLines(file.Text) }),
            directories = directories.Select(item => new { path = item.Key, count = item.Value.Count }),
        });
        var result = BoundedProcessRunner.Run(evaluator, ["current-capacity"], Environment.CurrentDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException("installed current capacity evaluation failed");
        var rows = JsonSerializer.Deserialize<CapacityResult[]>(result.StandardOutput);
        if (rows is null || rows.Any(row => row is null || string.IsNullOrEmpty(row.Path) || string.IsNullOrEmpty(row.Message)))
            throw new InvalidDataException("invalid current capacity diagnostics");
        return [.. rows.Select(row => new RuleFinding(row.Path, row.Message,
            row.Observe ? AdmissionEffect.Observe : null))];
    }
}
