namespace StrataLint.ArchitectureTests;

internal static class RepositoryLayout
{
    internal static string FindRoot()
    {
        var checkout = Environment.GetEnvironmentVariable("TRURETURING_ARCHITECTURE_TEST_CHECKOUT");
        if (checkout is null)
            return TestRepositoryLayout.FindRoot();

        if (!Path.IsPathFullyQualified(checkout) || !Directory.Exists(checkout))
            throw new DirectoryNotFoundException($"Expected an absolute architecture test checkout at '{checkout}'.");

        return checkout;
    }
}
