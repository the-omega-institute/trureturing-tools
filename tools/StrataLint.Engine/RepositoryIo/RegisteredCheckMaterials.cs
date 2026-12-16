using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrataLint.Runtime;

namespace StrataLint.Engine;

// Engine predicates consume the explicit material declaration.
// This projection reads no program, report or inventory fields and invents no inputs.
internal static class RegisteredCheckMaterials
{
    internal const string ManifestPath = "Meta/ci-checks.json";
    private const string ReleaseManifestPath = "tools/ci/ci-checks.json";
    private const string AnalyzerManifestPath = "Meta/ReportProducers/managed-analyzer-inputs.json";
    private const string PublishedMaterialsDirectory = "CheckMaterials";
    private static readonly ImmutableHashSet<string> PublishedMaterialPaths = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "tools/StrataLint.Cli/packages.lock.json",
        "tools/StrataLint.Engine/packages.lock.json",
        "tools/StrataLint.Lean/packages.lock.json",
        "tools/StrataLint.Scribe/packages.lock.json",
        "tools/Trureturing.Truth/packages.lock.json",
        "tools/TOWER.yaml");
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
            var check = ReadDeclaration(file, id);
            Dictionary<string, string>? publishedHashes = null;
            if (path == ManifestPath && id is ("SL-003" or "SL-015"))
                publishedHashes = PublishedHashes(snapshot, file, check);
            var published = ReadPublishedMembers(snapshot, check, publishedHashes, applicationDirectory);
            var paths = snapshot.Files.Keys.Select(path => path.Value).Concat(published.Keys);
            var selector = Environment.GetEnvironmentVariable("TRURETURING_CHECK_MATERIALS");
            var materials = string.IsNullOrEmpty(selector)
                ? EngineeringProjectRegistry.ExpandInputs(paths, check.Materials, check.MaterialExcludes, id)
                : SelectRegisteredMaterials(selector, paths, check);
            return materials.Select(material => snapshot.TryGetFile(material, out var tracked)
                ? tracked : published[material]).ToArray();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidDataException)
        {
            throw new InvalidDataException($"invalid check material registration: {path}: {id}: {exception.Message}", exception);
        }
    }

    private static string[] SelectRegisteredMaterials(string selector, IEnumerable<string> paths, MaterialDeclaration check)
    {
        if (!Path.IsPathFullyQualified(selector))
            throw new InvalidOperationException("registered check material selector needs an absolute executable path");
        var available = paths.ToHashSet(StringComparer.Ordinal);
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            paths = available,
            materials = check.Materials,
            material_excludes = check.MaterialExcludes
        });
        var result = BoundedProcessRunner.Run(selector, ["registered-check-materials", check.Id],
            AppContext.BaseDirectory, BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
        if (result.ExitCode == 1)
        {
            var finding = Encoding.UTF8.GetString(result.StandardError);
            throw new InvalidDataException(finding.EndsWith('\n') ? finding[..^1] : finding);
        }
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"registered check material selector failed ({result.ExitCode}): {Encoding.UTF8.GetString(result.StandardError).TrimEnd()}");
        try
        {
            var selected = JsonSerializer.Deserialize<string[]>(result.StandardOutput);
            if (selected is null)
                throw new InvalidOperationException("registered check material selector returned an invalid path array");
            string? previous = null;
            foreach (var path in selected)
            {
                if (!available.Contains(path) || string.CompareOrdinal(previous, path) >= 0)
                    throw new InvalidOperationException("registered check material selector returned an invalid path array");
                previous = path;
            }
            return selected;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("registered check material selector returned invalid JSON", exception);
        }
    }

    internal static RepositoryFile? TryReadPublishedTower(RepositorySnapshot snapshot, string applicationDirectory)
    {
        const string tower = RepositoryRules.TowerManifestPath;
        if (!snapshot.TryGetFile(ManifestPath, out var registration))
            return null;

        try
        {
            var check = ReadDeclaration(registration, "SL-015");
            if (!check.Materials.Contains(tower, StringComparer.Ordinal)
                || PublishedHashes(snapshot, registration, check) is not { } hashes
                || !hashes.TryGetValue(tower, out var hash))
                return null;
            if (SelectSources(snapshot, [tower], false, hashes)[0] != 2)
                return null;
            return ReadPublishedCheckMember(applicationDirectory, tower, hash);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidDataException)
        {
            // SL-015 reports registration and authentication failures for its required literal.
            return null;
        }
    }

    private static Dictionary<string, string>? PublishedHashes(RepositorySnapshot snapshot, RepositoryFile registration,
        MaterialDeclaration check)
    {
        const string tower = RepositoryRules.TowerManifestPath;
        if (!HasToolsReleasePin(snapshot)) return ReadPublishedMaterialHashes(registration.Text);
        if (check.Id != "SL-015" || !check.Materials.Contains(tower, StringComparer.Ordinal)
            || snapshot.TryGetFile(tower, out _) || !snapshot.TryGetFile(ToolsRelease.PinPath, out var pin)
            || !pin.ContentWasRead || Environment.GetEnvironmentVariable("TRURETURING_NATIVE_TOWER") != "1")
            return null;

        // Rust authenticates archive membership. The managed reader still checks
        // the registered literal, member type, SHA-256 and encoding for both rules.
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            pin = pin.Text,
            tracked = IsIndexed(snapshot, tower),
            observed = !snapshot.PathInventory.IsDefaultOrEmpty && snapshot.PathInventory.Any(item => item.Path == tower),
        });
        var selector = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        var result = BoundedProcessRunner.Run(selector, ["published-tower"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024, request);
        if (result.ExitCode != 0)
            throw new InvalidDataException("TOWER membership: " + Encoding.UTF8.GetString(result.StandardError).TrimEnd());
        if (!JsonSerializer.Deserialize<bool>(result.StandardOutput)
            || ReadPublishedMaterialHashes(registration.Text) is not { } hashes
            || !hashes.TryGetValue(tower, out var hash))
            return null;
        return new Dictionary<string, string>(StringComparer.Ordinal) { [tower] = hash };
    }

    private static MaterialDeclaration ReadDeclaration(RepositoryFile file, string id)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(file.Text, Options);
        if (manifest is null || manifest.Schema != "ci-check-input-registration-v2"
            || manifest.Checks is null || manifest.Checks.Any(check => check is null || string.IsNullOrWhiteSpace(check.Id))
            || manifest.Checks.Select(check => check.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Checks.Length)
            throw new InvalidDataException($"invalid check material registration: {file.Path.Value}: {id}");
        var check = manifest.Checks.SingleOrDefault(check => check.Id == id)
            ?? throw new InvalidDataException($"missing check material registration: {file.Path.Value}: {id}");
        EngineeringProjectRegistry.ValidateMaterials(check.Materials, check.MaterialExcludes, id);
        return check;
    }

    private static int[] SelectSources(RepositorySnapshot snapshot, string[] literals, bool analyzers,
        Dictionary<string, string>? hashes)
    {
        var indexed = snapshot.PathInventory.IsDefaultOrEmpty ? null : snapshot.PathInventory
            .Where(entry => entry.IndexMode is not null).Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        var rows = literals.Select(path => new
        {
            local = snapshot.TryGetFile(path, out _),
            indexed = indexed?.Contains(path) == true,
            analyzer = analyzers && AnalyzerMembers.ContainsKey(path),
            issued = hashes?.ContainsKey(path) == true,
        }).ToArray();
        if (Environment.GetEnvironmentVariable("TRURETURING_MATERIAL_SOURCES") is not { } selector)
            return rows.Select(row => row.local ? 0 : row.indexed ? 3 : row.analyzer ? 1 : row.issued ? 2 : 3).ToArray();
        if (!Path.IsPathFullyQualified(selector) || !File.Exists(selector))
            throw new InvalidOperationException("missing installed material source selector");
        var result = BoundedProcessRunner.Run(selector, ["material-sources"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, JsonSerializer.SerializeToUtf8Bytes(rows));
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidOperationException("installed material source selection failed");
        var choices = JsonSerializer.Deserialize<int[]>(result.StandardOutput);
        if (choices is null || choices.Length != rows.Length || choices.Any(choice => choice is < 0 or > 3))
            throw new InvalidOperationException("invalid installed material source selection");
        return choices;
    }

    private static Dictionary<string, RepositoryFile> ReadPublishedMembers(RepositorySnapshot snapshot,
        MaterialDeclaration check, Dictionary<string, string>? publishedHashes, string applicationDirectory)
    {
        var published = new Dictionary<string, RepositoryFile>(StringComparer.Ordinal);
        var analyzerDeclaration = FindAnalyzerDeclaration(snapshot, check.Materials);
        if (analyzerDeclaration is null && publishedHashes is not { Count: > 0 }) return published;

        Dictionary<string, string>? analyzerHashes = null;
        // Resolve required literals in declaration order, just as ExpandInputs does.
        var literals = check.Materials.Where(pattern => !pattern.Contains('*')).ToArray();
        var choices = SelectSources(snapshot, literals, analyzerDeclaration is not null, publishedHashes);
        for (var i = 0; i < literals.Length; i++)
        {
            var material = literals[i];
            if (choices[i] == 0) continue;
            if (choices[i] == 1)
            {
                analyzerHashes ??= ReadAnalyzerDeclaration(analyzerDeclaration!);
                published.Add(material, ReadPublishedMember(applicationDirectory, material, $"Scripting/{AnalyzerMembers[material]}",
                    analyzerHashes[material], "published analyzer material"));
            }
            else if (choices[i] == 2)
            {
                published.Add(material, ReadPublishedCheckMember(applicationDirectory, material, publishedHashes![material]));
            }
            else
            {
                throw new InvalidDataException($"registered input is absent: {check.Id}: {material}");
            }
        }
        return published;
    }

    private static RepositoryFile ReadPublishedCheckMember(string applicationDirectory, string material, string hash) =>
        ReadPublishedMember(applicationDirectory, material, $"{PublishedMaterialsDirectory}/{material}", hash, "published material");

    private static bool HasToolsReleasePin(RepositorySnapshot snapshot) =>
        snapshot.TryGetFile(ToolsRelease.PinPath, out _) || IsIndexed(snapshot, ToolsRelease.PinPath);

    private static bool IsIndexed(RepositorySnapshot snapshot, string path) =>
        !snapshot.PathInventory.IsDefaultOrEmpty
        && snapshot.PathInventory.Any(entry => entry.IndexMode is not null && entry.Path == path);

    internal static IEnumerable<RepositoryFile> ReadScribeSdkRules(RepositorySnapshot snapshot,
        RawChangeSet changes, string applicationDirectory)
    {
        if (snapshot.TryGetFile(ToolsRelease.PinPath, out _) || IsIndexed(snapshot, ToolsRelease.PinPath)
            || !snapshot.TryGetFile(AnalyzerManifestPath, out var declaration))
            yield break;

        Dictionary<string, string>? hashes = null;
        foreach (var (path, member) in AnalyzerMembers)
        {
            if (snapshot.TryGetFile(path, out _) || IsIndexed(snapshot, path) || changes.ContainsPath(path))
                continue;
            hashes ??= ReadAnalyzerDeclaration(declaration);
            yield return ReadPublishedMember(applicationDirectory, path, $"Scripting/{member}",
                hashes[path], "published analyzer material");
        }
    }

    private static RepositoryFile? FindAnalyzerDeclaration(RepositorySnapshot snapshot, string[] materials)
    {
        if (!materials.Any(AnalyzerMembers.ContainsKey)
            || snapshot.TryGetFile(ToolsRelease.PinPath, out _)
            || AnalyzerMembers.Keys.Any(path => snapshot.TryGetFile(path, out _))
            || (!snapshot.PathInventory.IsDefaultOrEmpty
                && snapshot.PathInventory.Any(entry => AnalyzerMembers.ContainsKey(entry.Path)))
            || !snapshot.TryGetFile(AnalyzerManifestPath, out var declaration))
            return null;
        return declaration;
    }

    private static Dictionary<string, string>? ReadPublishedMaterialHashes(string registration)
    {
        using var document = JsonDocument.Parse(registration);
        var root = document.RootElement;
        if (!root.TryGetProperty("published_materials", out var declaration)) return null;
        if (root.EnumerateObject().Count(property => property.NameEquals("published_materials")) != 1)
            throw new InvalidDataException("duplicate published_materials declaration");
        if (declaration.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("published_materials must be an object");

        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var property in declaration.EnumerateObject())
            {
                var path = property.Name;
                if (!PublishedMaterialPaths.Contains(path))
                    throw new InvalidDataException($"unknown published_materials path: {path}");
                if (ReadSha256(property.Value) is not { } hash || !hashes.TryAdd(path, hash))
                    throw new InvalidDataException($"invalid or duplicate published_materials digest: {path}");
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException($"invalid published_materials string: {exception.Message}", exception);
        }
        return hashes;
    }

    private static string? ReadSha256(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 64 } hash
        && hash.All(char.IsAsciiHexDigitLower) ? hash : null;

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
                    || ReadSha256(property.Value) is not { } hash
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

    private static RepositoryFile ReadPublishedMember(string applicationDirectory, string material, string relativePath,
        string hash, string description)
    {
        try
        {
            if (!Path.IsPathFullyQualified(applicationDirectory))
                throw new InvalidDataException("application directory must be absolute");
            var parts = relativePath.Split('/');
            var directory = applicationDirectory;
            foreach (var part in parts.SkipLast(1))
            {
                directory = Path.Combine(directory, part);
                var info = new DirectoryInfo(directory);
                if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("missing, empty or non-regular published member");
            }
            var file = new FileInfo(Path.Combine(directory, parts[^1]));
            // Published inputs are nonempty. Reject zero-length entries before
            // opening them, since Unix special files may have ordinary file attributes.
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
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
            throw new InvalidDataException($"invalid {description}: {material}: {exception.Message}", exception);
        }
    }
}
