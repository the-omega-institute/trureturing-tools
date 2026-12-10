namespace StrataLint.TestSupport;

/// <summary>Candidate SDK configuration copied into synthetic Scribe repositories.</summary>
public static class ScribeSdkFixtureInputs
{
    public static IReadOnlyDictionary<string, string> Read()
    {
        var checkout = Environment.GetEnvironmentVariable("TRURETURING_CLI_TEST_CHECKOUT")
            ?? TestRepositoryLayout.FindRoot();
        var analyzerDirectory = Environment.GetEnvironmentVariable("TRURETURING_CLI_TEST_ANALYZERS")
            ?? Path.Combine(checkout, "tools", "Architecture");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "global.json", ".editorconfig", "Directory.Build.props", "Directory.Packages.props" })
            files.Add(name, File.ReadAllText(Path.Combine(checkout, name)));
        foreach (var name in new[] { "BannedSymbols.txt", "BannedSymbols.Determinism.txt", "BannedSymbols.Guid.txt" })
            files.Add("tools/Architecture/" + name, File.ReadAllText(Path.Combine(analyzerDirectory, name)));
        return files;
    }

    public static void Write(string root)
    {
        foreach (var (path, text) in Read())
        {
            var destination = Path.Combine(root, path);
            TemporaryFileSystem.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            TemporaryFileSystem.File.WriteAllText(destination, text);
        }
        TemporaryFileSystem.File.WriteAllText(Path.Combine(root, "NuGet.Config"),
            "<configuration><packageSources><clear /></packageSources></configuration>");
    }
}
