namespace StrataLint.DeclaredTemplate.Tests;

internal static class DeclaredTemplateInputs
{
    private static string? SelectedCheckout =>
        Environment.GetEnvironmentVariable("TRURETURING_DECLARED_TEMPLATE_TEST_CHECKOUT");

    internal static string Repository => SelectedCheckout ?? TestRepositoryLayout.FindRoot();

    internal static bool UsesInstalledProject => SelectedCheckout is not null
        && !File.Exists(Path.Combine(Repository,
            "tools/tests/StrataLint.DeclaredTemplate.Tests/StrataLint.DeclaredTemplate.Tests.csproj"));

    internal static Stream Open(string path)
    {
        if (!UsesInstalledProject)
            return File.OpenRead(Path.Combine(Repository, path));

        var resource = Path.GetFileName(path);
        return typeof(DeclaredTemplateInputs).Assembly.GetManifestResourceStream(resource)
            ?? throw new FileNotFoundException("Missing embedded DeclaredTemplate test input", resource);
    }

    internal static string ReadWire(string filename)
    {
        using var stream = Open("tools/lean-inspector/LeanInformationAuditRegTests/" + filename);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
