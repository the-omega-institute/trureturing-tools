namespace StrataLint.ArchitectureTests;

internal static class GitIndexRepositoryFiles
{
    internal static IReadOnlyList<(string RelativePath, string FullPath)> Enumerate(
        string repositoryRoot)
    {
        var files = StrataLint.Engine.GitRepositorySnapshotReader
            .ReadCurrentProjection(repositoryRoot, static _ => false).PathInventory
            .Where(static entry => entry.EffectiveMode is not null)
            .Select(entry => (RelativePath: entry.Path,
                FullPath: Path.Combine(repositoryRoot, entry.Path.Replace('/', Path.DirectorySeparatorChar))))
            .Where(static file => File.Exists(file.FullPath));

        if (repositoryRoot == Environment.GetEnvironmentVariable("TRURETURING_ARCHITECTURE_TEST_CHECKOUT"))
            files = files.Concat(RepositoryLayout.RegisteredSources.Select(file =>
                (RelativePath: file.Key, FullPath: file.Value))).DistinctBy(file => file.RelativePath, StringComparer.Ordinal);

        return files.ToArray();
    }

    /// <summary>
    /// Returns candidate files under <paramref name="declaredPrefix"/>.
    /// </summary>
    internal static IReadOnlyList<(string RelativePath, string FullPath)> EnumerateDeclared(
        string repositoryRoot,
        string declaredPrefix) =>
        Enumerate(repositoryRoot)
            .Where(file => file.RelativePath.StartsWith(declaredPrefix + "/", StringComparison.Ordinal))
            .ToArray();
}
