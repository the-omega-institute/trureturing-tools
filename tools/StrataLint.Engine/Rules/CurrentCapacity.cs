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
        {
            if (IssuedCapacity.Paired(evaluator))
                return InstalledCapacity(evaluator, "current-capacity",
                    () => IssuedCapacity.CurrentRequest(current, materials));
            return InstalledCapacity(evaluator, "current-capacity", new
            {
                soft = ArtifactSoftLineLimit,
                hard = ArtifactHardLineLimit,
                tolerance = DirectoryToleranceLimit,
                artifacts = selected.Select(file => new { path = file.Path.Value, count = CountArtifactLines(file.Text) }),
                directories = IssuedCoordinates.Enabled
                    ? IssuedCapacity.Directories(current.Files.Keys.Select(path => path.Value))
                        .Select(row => new { path = row.Path, count = row.Count })
                    : CapacityPathsByDirectory(current.Files.Keys)
                        .Select(item => new { path = item.Key, count = item.Value.Count }),
            });
        }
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

    private static object DeltaDirectories(RepositorySnapshot current, RepositorySnapshot baseline)
    {
        if (IssuedCoordinates.Enabled)
            return IssuedCapacity.Directories(current.Files.Keys.Select(path => path.Value),
                baseline.Files.Keys.Select(path => path.Value))
                .Select(row => new { path = row.Path, present = row.Present });

        var directories = CapacityPathsByDirectory(current.Files.Keys);
        var baselineDirectories = CapacityPathsByDirectory(baseline.Files.Keys);
        return directories.Select(item =>
        {
            var baselinePaths = baselineDirectories.GetValueOrDefault(item.Key);
            return new { path = item.Key, present = item.Value.Select(path => baselinePaths?.Contains(path) ?? false) };
        });
    }

    private sealed record CapacityResult(
        [property: JsonRequired] string Path,
        [property: JsonRequired] string Message,
        [property: JsonRequired] bool Observe);

    private static byte[] RunCapacity(string evaluator, string command, Func<byte[]> encode)
    {
        if (!Path.IsPathFullyQualified(evaluator) || !File.Exists(evaluator))
            throw new InvalidDataException($"missing installed {command} evaluator");
        var request = encode();
        var result = BoundedProcessRunner.Run(evaluator, [command], Environment.CurrentDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException($"installed {command} evaluation failed");
        return result.StandardOutput;
    }

    internal static int[] SourceStages(bool hasChanges, bool recheck, bool changed, bool affected)
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_CURRENT_CAPACITY") is not { } evaluator)
            return hasChanges && (recheck && changed || affected) ? [1, 2] : [2];
        var request = new { @protected = hasChanges, recheck, changed, affected };
        var stages = JsonSerializer.Deserialize<int[]>(RunCapacity(evaluator, "source-stages",
            () => JsonSerializer.SerializeToUtf8Bytes(request)));
        if (stages is not [2] && !(hasChanges && stages is [1, 2]))
            throw new InvalidDataException("invalid installed source stages");
        return stages;
    }

    internal static ImmutableArray<RuleFinding> InstalledCapacity(string evaluator, string command, object facts) =>
        InstalledCapacity(evaluator, command, () => JsonSerializer.SerializeToUtf8Bytes(facts));

    private static ImmutableArray<RuleFinding> InstalledCapacity(string evaluator, string command, Func<byte[]> encode)
    {
        var rows = JsonSerializer.Deserialize<CapacityResult[]>(RunCapacity(evaluator, command, encode));
        if (rows is null || rows.Any(row => row is null || string.IsNullOrEmpty(row.Path) || string.IsNullOrEmpty(row.Message)))
            throw new InvalidDataException($"invalid {command} diagnostics");
        return [.. rows.Select(row => new RuleFinding(row.Path, row.Message,
            row.Observe ? AdmissionEffect.Observe : null))];
    }
}
