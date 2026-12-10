namespace StrataLint.Engine.Tests;

internal static class CheckMaterialFixture
{
    // The publication tests compare the producer's original bytes with a temporary package.
    private static Stream Open(string repositoryPath) =>
        typeof(CheckMaterialFixture).Assembly.GetManifestResourceStream(repositoryPath)
        ?? throw new FileNotFoundException("Missing embedded check material", repositoryPath);

    internal static string ReadText(string repositoryPath)
    {
        using var reader = new StreamReader(Open(repositoryPath));
        return reader.ReadToEnd();
    }

    internal static byte[] Read(string repositoryPath)
    {
        using var input = Open(repositoryPath);
        using var contents = new MemoryStream();
        input.CopyTo(contents);
        return contents.ToArray();
    }
}
