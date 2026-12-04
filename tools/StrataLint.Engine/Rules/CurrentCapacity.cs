using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private sealed record CapacityCount(string Path, int Count);
    private sealed record CurrentCapacityFinding(string Path, string Message, bool Observe);
    private static readonly JsonSerializerOptions CapacityJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
    };

    private static ImmutableArray<RuleFinding> CurrentCapacity(CurrentRuleContext context) =>
        CurrentCapacity(context.Current);

    internal static ImmutableArray<RuleFinding> CurrentCapacity(RepositorySnapshot current)
    {
        string[] materials;
        try { materials = RegisteredCheckMaterials.Read(current, "SL-003"); }
        catch (InvalidDataException exception)
        {
            return [new RuleFinding(RegisteredCheckMaterials.PathIn(current), exception.Message)];
        }
        var artifacts = materials.Where(static path => !IsArtifactLineCapacityExcluded(path))
            .Select(path => new CapacityCount(path, CountArtifactLines(current.Files[RepoPath.CreateKnown(path)].Text)));
        var directories = CapacityPathsByDirectory(current.Files.Keys)
            .Select(pair => new CapacityCount(pair.Key, pair.Value.Count));
        var component = Environment.GetEnvironmentVariable("TRURETURING_CURRENT_CAPACITY");
        if (!string.IsNullOrEmpty(component))
            return ReadCapacityFindings(component, artifacts, directories);

        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, count) in artifacts)
        {
            if (count > ArtifactHardLineLimit)
                findings.Add(new(path, $"artifact exceeds {ArtifactHardLineLimit} lines"));
            else if (count > ArtifactSoftLineLimit)
                findings.Add(new(path, $"artifact spans {count} lines (soft limit {ArtifactSoftLineLimit}, hard limit {ArtifactHardLineLimit})", AdmissionEffect.Observe));
        }
        foreach (var (directory, count) in directories)
            if (count > DirectoryToleranceLimit)
                findings.Add(new(directory, $"directory contains {count} files (repository tolerance {DirectoryToleranceLimit})"));
        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> ReadCapacityFindings(
        string component, IEnumerable<CapacityCount> artifacts, IEnumerable<CapacityCount> directories)
    {
        if (!Path.IsPathFullyQualified(component))
            throw new InvalidOperationException("current capacity requires an absolute component path");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            soft = ArtifactSoftLineLimit, hard = ArtifactHardLineLimit, tolerance = DirectoryToleranceLimit,
            artifacts, directories,
        }, CapacityJson);
        var process = BoundedProcessRunner.Run(component, ["current-capacity"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, payload);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"current capacity component failed ({process.ExitCode}): {Encoding.UTF8.GetString(process.StandardError).TrimEnd()}");
        var rows = JsonSerializer.Deserialize<CurrentCapacityFinding[]>(process.StandardOutput, CapacityJson);
        if (rows is null || rows.Any(row => row is null || row.Path is null || string.IsNullOrEmpty(row.Message)))
            throw new InvalidOperationException("current capacity component returned invalid findings");
        return rows.Select(row => new RuleFinding(row.Path, row.Message, row.Observe ? AdmissionEffect.Observe : null))
            .ToImmutableArray();
    }
}
