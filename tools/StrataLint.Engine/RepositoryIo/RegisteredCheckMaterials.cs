using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StrataLint.Engine;

// Engine predicates consume the explicit material declaration.
// This projection reads no program, report or inventory fields and invents no inputs.
internal static class RegisteredCheckMaterials
{
    internal const string ManifestPath = "Meta/ci-checks.json";
    private const string ReleaseManifestPath = "tools/ci/ci-checks.json";
    private const string AnalyzerManifestPath = "Meta/ReportProducers/managed-analyzer-inputs.json";
    private static readonly ImmutableDictionary<string, string> AnalyzerMembers =
        ImmutableDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, string>
        {
            ["tools/Architecture/BannedSymbols.txt"] = "BannedSymbols.txt",
            ["tools/Architecture/BannedSymbols.Determinism.txt"] = "BannedSymbols.Determinism.txt",
            ["tools/Architecture/BannedSymbols.Guid.txt"] = "BannedSymbols.Guid.txt",
        });
    private sealed record Manifest(string Schema, MaterialDeclaration[] Checks);
    private sealed record MaterialDeclaration(string Id, string[] Materials, string[] MaterialExcludes);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
    };

    internal static string PathIn(RepositorySnapshot snapshot) =>
        !snapshot.TryGetFile(ManifestPath, out _) && snapshot.TryGetFile(ReleaseManifestPath, out _)
            ? ReleaseManifestPath : ManifestPath;

    internal static RepositoryFile[] Read(RepositorySnapshot snapshot, string id) =>
        Read(snapshot, id, AppContext.BaseDirectory);

    internal static RepositoryFile[] Read(RepositorySnapshot snapshot, string id, string applicationDirectory)
    {
        var path = PathIn(snapshot);
        if (!snapshot.TryGetFile(path, out var file))
            throw new InvalidDataException($"missing check material registration: {path}: {id}");
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(file.Text, Options);
            if (manifest is null || manifest.Schema != "ci-check-input-registration-v2"
                || manifest.Checks is null || manifest.Checks.Any(check => check is null || string.IsNullOrWhiteSpace(check.Id))
                || manifest.Checks.Select(check => check.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Checks.Length)
                throw new InvalidDataException($"invalid check material registration: {path}: {id}");
            var check = manifest.Checks.SingleOrDefault(check => check.Id == id)
                ?? throw new InvalidDataException($"missing check material registration: {path}: {id}");
            EngineeringProjectRegistry.ValidateMaterials(check.Materials, check.MaterialExcludes, id);
            var published = ReadPublishedAnalyzers(snapshot, check.Materials, id, applicationDirectory);
            var materials = EngineeringProjectRegistry.ExpandInputs(
                snapshot.Files.Keys.Select(path => path.Value).Concat(published.Keys),
                check.Materials, check.MaterialExcludes, id);
            return materials.Select(material => snapshot.TryGetFile(material, out var tracked)
                ? tracked : published[material]).ToArray();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidDataException)
        {
            throw new InvalidDataException($"invalid check material registration: {path}: {id}: {exception.Message}", exception);
        }
    }

    private static Dictionary<string, RepositoryFile> ReadPublishedAnalyzers(
        RepositorySnapshot snapshot, string[] materials, string id, string applicationDirectory)
    {
        var published = new Dictionary<string, RepositoryFile>(StringComparer.Ordinal);
        if (!materials.Any(AnalyzerMembers.ContainsKey)
            || snapshot.TryGetFile("Meta/tools-release.json", out _)
            || AnalyzerMembers.Keys.Any(path => snapshot.TryGetFile(path, out _))
            || (!snapshot.PathInventory.IsDefaultOrEmpty
                && snapshot.PathInventory.Any(entry => AnalyzerMembers.ContainsKey(entry.Path)))
            || !snapshot.TryGetFile(AnalyzerManifestPath, out var declaration))
            return published;

        Dictionary<string, string>? hashes = null;
        // Resolve required literals in declaration order, just as ExpandInputs does.
        foreach (var material in materials.Where(pattern => !pattern.Contains('*')))
        {
            if (snapshot.TryGetFile(material, out _)) continue;
            if (!AnalyzerMembers.TryGetValue(material, out var member))
                throw new InvalidDataException($"registered input is absent: {id}: {material}");
            hashes ??= ReadAnalyzerDeclaration(declaration);
            published.Add(material, ReadAnalyzerMember(applicationDirectory, material, member, hashes[material]));
        }
        return published;
    }

    private static Dictionary<string, string> ReadAnalyzerDeclaration(RepositoryFile declaration)
    {
        try
        {
            using var document = JsonDocument.Parse(declaration.Text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(["files", "schema"])
                || root.GetProperty("schema").ValueKind != JsonValueKind.String
                || root.GetProperty("schema").GetString() != "managed-analyzer-inputs-v1"
                || root.GetProperty("files").ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("expected managed-analyzer-inputs-v1 with files");

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in root.GetProperty("files").EnumerateObject())
            {
                if (!AnalyzerMembers.ContainsKey(property.Name)
                    || property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() is not { Length: 64 } hash
                    || hash.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                    || !hashes.TryAdd(property.Name, hash))
                    throw new InvalidDataException($"invalid or duplicate analyzer digest: {property.Name}");
            }
            if (hashes.Count != AnalyzerMembers.Count)
                throw new InvalidDataException("expected all three analyzer digests");
            return hashes;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"invalid analyzer declaration: {AnalyzerManifestPath}: {exception.Message}", exception);
        }
    }

    private static RepositoryFile ReadAnalyzerMember(string applicationDirectory, string material, string member, string hash)
    {
        try
        {
            if (!Path.IsPathFullyQualified(applicationDirectory))
                throw new InvalidDataException("application directory must be absolute");
            var directory = new DirectoryInfo(Path.Combine(applicationDirectory, "Scripting"));
            var file = new FileInfo(Path.Combine(directory.FullName, member));
            // The three published inputs are nonempty. Reject zero-length entries before
            // opening them, since Unix special files may have ordinary file attributes.
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || file.Length == 0)
                throw new InvalidDataException("missing, empty or non-regular published member");
            var bytes = File.ReadAllBytes(file.FullName).ToImmutableArray();
            if (Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())) != hash)
                throw new InvalidDataException("published member SHA-256 mismatch");
            _ = new UTF8Encoding(false, true).GetCharCount(bytes.AsSpan());
            return new RepositoryFile(RepoPath.CreateKnown(material), bytes, isOpaque: false, gitBlobOid: null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException or InvalidDataException)
        {
            throw new InvalidDataException($"invalid published analyzer material: {material}: {exception.Message}", exception);
        }
    }
}
