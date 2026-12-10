using System.Text.Json;

namespace StrataLint.ArchitectureTests;

internal static class RepositoryLayout
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> SourceFiles = new(() =>
    {
        var manifest = Environment.GetEnvironmentVariable("TRURETURING_ARCHITECTURE_TEST_SOURCES");
        if (manifest is null)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        using var stream = File.OpenRead(manifest);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidDataException("Missing architecture source map.");
    });

    internal static IReadOnlyDictionary<string, string> RegisteredSources => SourceFiles.Value;

    internal static string FilePath(string relativePath) =>
        RegisteredSources.TryGetValue(relativePath, out var issued)
            ? issued
            : Path.Combine(FindRoot(), relativePath);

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
