namespace StrataLint.TestSupport;

public readonly record struct RepositoryRelativePath
{
    private RepositoryRelativePath(string value) => Value = value;

    public string Value { get; }

    public static RepositoryRelativePath Create(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || Path.IsPathRooted(value)
            || value.Split('/', '\\').Any(static segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException(
                "repository path must be a normalized relative path",
                nameof(value));
        }

        return new RepositoryRelativePath(value.Replace('\\', '/'));
    }
}

public static class TestRepositoryLayout
{
    public static string ReadAllText(RepositoryRelativePath path) => File.ReadAllText(
        Path.Combine(FindRoot(), path.Value.Replace('/', Path.DirectorySeparatorChar)));

    public static string FindFileMapRoot() =>
        Environment.GetEnvironmentVariable("TRURETURING_FILEMAP_TEST_CHECKOUT") ?? FindRoot();

    public static string FindWorkflowScriptRoot()
    {
        var checkout = Environment.GetEnvironmentVariable("TRURETURING_WORKFLOW_SCRIPT_TEST_CHECKOUT");
        if (checkout is null)
            return FindRoot();

        if (!Path.IsPathFullyQualified(checkout) || !Directory.Exists(checkout))
            throw new DirectoryNotFoundException($"Expected an absolute workflow test checkout at '{checkout}'.");

        return checkout;
    }

    public static string FindRoot()
    {
        var checkout = Environment.GetEnvironmentVariable("TRURETURING_TEST_CHECKOUT");
        if (checkout is not null)
        {
            if (!Path.IsPathFullyQualified(checkout) || !Directory.Exists(checkout))
                throw new DirectoryNotFoundException($"Expected an absolute test checkout at '{checkout}'.");
            return checkout;
        }

        for (var current = new DirectoryInfo(AppContext.BaseDirectory);
             current is not null;
             current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "global.json"))
                && Directory.Exists(Path.Combine(current.FullName, "tools")))
            {
                return current.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
