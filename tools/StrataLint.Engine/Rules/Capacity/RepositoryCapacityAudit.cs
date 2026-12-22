namespace StrataLint.Engine;

internal sealed record RepositoryCapacityFinding(string Path, string Message);

internal static class RepositoryCapacityAudit
{
    internal static IReadOnlyList<RepositoryCapacityFinding> InspectFiles(
        IEnumerable<(string Path, string Text)> files)
    {
        var findings = new List<RepositoryCapacityFinding>();
        var evaluator = Environment.GetEnvironmentVariable("TRURETURING_CURRENT_CAPACITY");
        var artifacts = new List<Artifact>();
        var directories = new Dictionary<string, int>(StringComparer.Ordinal);
        List<string>? issuedPaths = evaluator is not null && IssuedCoordinates.Enabled ? [] : null;
        foreach (var (path, text) in files)
        {
            if (RepositoryRules.IsCapacityExcluded(path))
            {
                continue;
            }

            if (!RepositoryRules.IsArtifactLineCapacityExcluded(path))
            {
                var lineCount = RepositoryRules.CountArtifactLines(text);
                if (evaluator is not null)
                    artifacts.Add(new(path, lineCount));
                else if (lineCount > RepositoryRules.ArtifactHardLineLimit)
                {
                    findings.Add(new RepositoryCapacityFinding(
                        path,
                        $"artifact spans {lineCount} lines (hard limit "
                        + $"{RepositoryRules.ArtifactHardLineLimit})"));
                }
            }

            if (issuedPaths is not null)
            {
                issuedPaths.Add(path);
                continue;
            }

            if (RepositoryRules.IsDirectoryCapacityExcluded(path))
            {
                continue;
            }

            var slash = path.LastIndexOf('/');
            var directory = slash < 0 ? "." : path[..slash];
            directories[directory] = directories.GetValueOrDefault(directory) + 1;
        }

        if (evaluator is not null)
        {
            var rows = RepositoryRules.InstalledCapacity(evaluator, "audit-counts", new
            {
                hard = RepositoryRules.ArtifactHardLineLimit,
                limit = RepositoryRules.DirectoryFileLimit,
                tolerance = RepositoryRules.DirectoryToleranceLimit,
                artifacts = artifacts.Select(file => new { path = file.Path, count = file.Count }),
                directories = issuedPaths is not null
                    ? IssuedCapacity.Directories(issuedPaths, audit: true)
                        .Select(row => new { path = row.Path, count = row.Count })
                    : directories.OrderBy(item => item.Key, StringComparer.Ordinal)
                        .Select(item => new { path = item.Key, count = item.Value }),
            });
            return rows.Select(row => new RepositoryCapacityFinding(row.Path, row.Message)).ToArray();
        }

        findings.AddRange(directories
            .Where(item => item.Value > RepositoryRules.DirectoryToleranceLimit)
            .OrderBy(static item => item.Key, StringComparer.Ordinal)
            .Select(static item => new RepositoryCapacityFinding(
                item.Key,
                $"directory contains {item.Value} files (admission limit "
                + $"{RepositoryRules.DirectoryFileLimit}, repository tolerance "
                + $"{RepositoryRules.DirectoryToleranceLimit}; split per CLAUDE.md 8)")));
        return findings;
    }

    private sealed record Artifact(string Path, int Count);
}
