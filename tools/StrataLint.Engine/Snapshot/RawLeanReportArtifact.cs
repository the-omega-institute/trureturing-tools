using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrataLint.Runtime;
using Trureturing.Truth;

namespace StrataLint.Engine;

internal static partial class RawLeanReportArtifact
{
    internal const string Schema = "stratalint-raw-lean-report-v4";
    internal const string ScopedSchema = "stratalint-scoped-lean-report-v2";
    internal const string ScopedFactSchema = "stratalint-scoped-lean-report-facts-v1";
    internal static readonly AsyncLocal<Action?> Reading = new();

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static LeanAxiomReport ReadFile(string path, RepositorySnapshot snapshot, bool validateMaterials = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var bytes = File.ReadAllBytes(fullPath);
        return Read(bytes, snapshot, MaterialsPath(fullPath), validateMaterials, scope: null);
    }

    /// Reads the report once and returns the exact bytes that were validated.
    internal static LeanAxiomReport ReadFile(string path, RepositorySnapshot snapshot, out ImmutableArray<byte> bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var read = File.ReadAllBytes(fullPath);
        bytes = ImmutableCollectionsMarshal.AsImmutableArray(read);
        return Read(read, snapshot, MaterialsPath(fullPath), validateMaterials: false, scope: null);
    }

    internal static LeanAxiomReport ReadFile(
        string path,
        RepositorySnapshot snapshot,
        out ImmutableArray<byte> bytes,
        bool validateMaterials = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var read = File.ReadAllBytes(fullPath);
        bytes = ImmutableCollectionsMarshal.AsImmutableArray(read);
        return Read(read, snapshot, MaterialsPath(fullPath), validateMaterials, scope: null);
    }

    internal static LeanAxiomReport Read(ReadOnlySpan<byte> bytes, RepositorySnapshot snapshot)
        => Read(bytes.ToArray(), snapshot, materialPath: null, validateMaterials: false, scope: null);

    internal static LeanAxiomReport ReadFileForScope(
        string path,
        LeanReportScope scope,
        bool validateMaterials = false,
        string? identityVerifier = null,
        string? materialVerifier = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(scope);
        var fullPath = Path.GetFullPath(path);
        return Read(
            File.ReadAllBytes(fullPath),
            scope.SourceSnapshot,
            MaterialsPath(fullPath),
            validateMaterials,
            scope,
            identityVerifier,
            materialVerifier);
    }

    internal static LeanAxiomReport ReadForScope(
        ReadOnlySpan<byte> bytes,
        LeanReportScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return Read(bytes.ToArray(), scope.SourceSnapshot, materialPath: null, validateMaterials: false, scope);
    }

    private static JsonDocument ParseReport(ReadOnlyMemory<byte> bytes)
    {
        // Validate every UTF-8 byte, including strings the report reader may never access.
        _ = StrictUtf8.GetCharCount(bytes.Span);
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Raw Lean report is not valid JSON.", exception);
        }
    }

    private static void RequireCanonicalBytes(JsonElement root, ReadOnlyMemory<byte> bytes)
    {
        var offset = 0;
        StructuredCanonicalWriter.WriteJson(root, expected =>
        {
            var actual = bytes.Span[offset..];
            var matched = expected.CommonPrefixLength(actual);
            if (matched < expected.Length)
                throw Mismatch(offset + matched, ByteAt(expected, matched), ByteAt(actual, matched));
            offset += matched;
        });

        if (offset < bytes.Length)
            throw Mismatch(offset, "end-of-file", ByteAt(bytes.Span, offset));

        static FormatException Mismatch(int offset, string expected, string actual) =>
            new($"Raw Lean report bytes are not canonical JSON at byte {offset}: expected {expected}, actual {actual}.");
    }

    private static LeanAxiomReport Read(
        ReadOnlyMemory<byte> bytes,
        RepositorySnapshot snapshot,
        string? materialPath,
        bool validateMaterials,
        LeanReportScope? scope,
        string? identityVerifier = null,
        string? materialVerifier = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Reading.Value?.Invoke();
        using var document = ParseReport(bytes);
        var root = document.RootElement;
        var issued = scope is not null && materialVerifier is not null;
        if (!issued)
        {
            RequireCanonicalBytes(root, bytes);
            RequireProperties(root, ["modules", "schema"], scope is null ? "raw Lean report" : "scoped Lean report");
        }
        var expectedSchema = scope is null ? Schema : ScopedSchema;
        var schema = RequiredString(root, "schema");
        var protectedRows = scope is not null && schema == ScopedFactSchema ? ReadProtectedRows() : null;
        var verifiedPaths = new HashSet<string>(StringComparer.Ordinal);
        if (schema != expectedSchema && protectedRows is null)
        {
            throw new FormatException($"Lean report schema must be {expectedSchema}.");
        }
        if (issued)
            VerifyReport(materialVerifier!, bytes, RequiredArray(root, "modules").GetArrayLength());

        var expected = scope is null
            ? ExpectedModules(snapshot)
            : ExpectedModules(snapshot).Where(item => scope.Paths.Contains(item.Value.Path))
                .ToDictionary(static item => item.Key, static item => item.Value, StringComparer.Ordinal);
        var reports = new Dictionary<string, LeanFileReport>(StringComparer.Ordinal);
        if (identityVerifier is not null)
            VerifyIdentities(identityVerifier, expected, RequiredArray(root, "modules"));
        var materialArchive = materialPath is null
            ? null
            : StatementMaterialArchive.Open(
                materialPath,
                () => reports.Values
                    .SelectMany(static report => report.Declarations)
                    .Select(static declaration => declaration.StatementTypeAddress),
                protectedRows is null ? null : () => reports
                    .Where(entry => !verifiedPaths.Contains(entry.Key) || scope!.Targets.Contains(RepoPath.CreateKnown(entry.Key)))
                    .SelectMany(entry => entry.Value.Declarations).Select(decl => decl.StatementTypeAddress));
        string? previousModule = null;
        foreach (var moduleElement in RequiredArray(root, "modules").EnumerateArray())
        {
            var module = RequiredString(moduleElement, "module");
            if (!issued)
            {
                var moduleProperties = new List<string> { "declarations", "imports", "module", "source_path", "source_sha256" };
                if (moduleElement.TryGetProperty("information_templates", out _)) moduleProperties.Add("information_templates");
                if (moduleElement.TryGetProperty("utility_refutation", out _)) moduleProperties.Add("utility_refutation");
                if (moduleElement.TryGetProperty("information_registration_errors", out _)) moduleProperties.Add("information_registration_errors");
                RequireProperties(moduleElement, moduleProperties, "raw Lean module");
                RequireStrictOrder(previousModule, module, "modules");
            }
            previousModule = module;
            var sourcePath = RequiredString(moduleElement, "source_path");
            if (!expected.TryGetValue(module, out var source))
            {
                throw new FormatException($"Raw Lean report contains unknown module {module}.");
            }

            if (identityVerifier is null && !string.Equals(source.Path.Value, sourcePath, StringComparison.Ordinal))
            {
                throw new FormatException($"Raw Lean report maps {module} to unexpected path {sourcePath}.");
            }

            var sourceSha256 = RequiredString(moduleElement, "source_sha256");
            if (identityVerifier is null && !string.Equals(sourceSha256, Sha256(source.File.RawBytes.AsSpan()), StringComparison.Ordinal))
            {
                throw new FormatException($"Raw Lean report source hash does not match {sourcePath}.");
            }

            if (protectedRows is not null && protectedRows.TryGetValue(module, out var digest))
            {
                // Origin.report_sha256 binds the canonical singleton including its final LF.
                var singleton = "{\"modules\": [" + moduleElement.GetRawText()
                    + "], \"schema\": \"" + Schema + "\"}\n";
                if (!StringComparer.Ordinal.Equals(digest, Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(singleton)))))
                    throw new FormatException("Scoped report differs from protected module: " + module);
                verifiedPaths.Add(sourcePath);
            }
            var imports = ReadSortedStrings(RequiredArray(moduleElement, "imports"), "imports", issued);
            if (scope is not null && identityVerifier is null) ValidateScopedImports(source.File, imports);
            var declarations = ReadDeclarations(
                RequiredArray(moduleElement, "declarations"),
                materialArchive, issued);
            if (!reports.TryAdd(sourcePath, new LeanFileReport(imports, declarations)
                {
                    Refutation = ReadRefutation(moduleElement, source.File, snapshot),
                    InformationTemplates = moduleElement.TryGetProperty("information_templates", out var templates)
                        ? templates.Clone() : null,
                    InformationRegistrationErrors = moduleElement.TryGetProperty("information_registration_errors", out _)
                        ? ReadSortedStrings(RequiredArray(moduleElement, "information_registration_errors"), "information_registration_errors", issued)
                        : null,
                }))
            {
                throw new FormatException($"Raw Lean report contains duplicate path {sourcePath}.");
            }
        }

        var missing = expected.Values
            .Select(static item => item.Path.Value)
            .Where(path => !reports.ContainsKey(path))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (missing.Length > 0)
        {
            throw new FormatException(
                "Raw Lean report is missing modules: " + string.Join(", ", missing));
        }

        if (validateMaterials)
        {
            if (scope is null) materialArchive!.ValidateAll();
            else materialArchive!.ValidateScopedStatementIdentities(
                reports.Where(row => !verifiedPaths.Contains(row.Key)), materialVerifier);
        }
        return scope is null
            ? LeanAxiomReport.Create(reports)
            : LeanAxiomReport.CreateScoped(reports);
    }

    private static void VerifyReport(string executable, ReadOnlyMemory<byte> bytes, int modules)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FormatException("missing installed Golden scoped report verifier");
        var result = BoundedProcessRunner.Run(executable, ["check-scoped-report"],
            Directory.GetCurrentDirectory(), BoundedProcessRunner.HangDetectionBudget,
            1024 * 1024, bytes);
        if (result.ExitCode != 0)
            throw new FormatException(StrictUtf8.GetString(result.StandardError));
        if (StrictUtf8.GetString(result.StandardOutput) != FormattableString.Invariant($"accepted {modules}\n"))
            throw new FormatException("incomplete Golden scoped report verification");
    }

    private static void VerifyIdentities(string executable,
        Dictionary<string, (RepoPath Path, RepositoryFile File)> expected, JsonElement modules)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FormatException("missing installed Golden report verifier");
        using var input = new MemoryStream();
        JsonSerializer.Serialize(input, expected.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new
        {
            module = pair.Key,
            source_path = pair.Value.Path.Value,
            source_sha256 = Sha256(pair.Value.File.RawBytes.AsSpan()),
            imports = LeanSourceCatalog.ParseFileImports(pair.Value.File, includeImplicitInit: true).Order(StringComparer.Ordinal),
        }));
        input.WriteByte(10);
        foreach (var row in modules.EnumerateArray())
        {
            JsonSerializer.Serialize(input, new
            {
                module = RequiredString(row, "module"),
                source_path = RequiredString(row, "source_path"),
                source_sha256 = RequiredString(row, "source_sha256"),
                imports = RequiredArray(row, "imports"),
            });
            input.WriteByte(10);
        }
        var result = BoundedProcessRunner.Run(executable, ["--verify-identities"],
            Directory.GetCurrentDirectory(), BoundedProcessRunner.HangDetectionBudget,
            Math.Max(1024 * 1024, checked(expected.Count * 9)),
            input.GetBuffer().AsMemory(0, checked((int)input.Length)));
        if (result.ExitCode != 0)
        {
            // Explain the rejected row without allowing a second decision to accept the report.
            foreach (var row in modules.EnumerateArray())
            {
                var module = RequiredString(row, "module");
                if (!expected.TryGetValue(module, out var source)) break;
                var path = source.Path.Value;
                if (!string.Equals(RequiredString(row, "source_sha256"), Sha256(source.File.RawBytes.AsSpan()), StringComparison.Ordinal))
                    throw new FormatException($"Raw Lean report source hash does not match {path}.");
                ValidateScopedImports(source.File, ReadSortedStrings(RequiredArray(row, "imports"), "imports"));
            }
            throw new FormatException("Golden report verification failed: " + StrictUtf8.GetString(result.StandardError));
        }
        if (result.StandardOutput.Length != checked(expected.Count * 9)
            || !StrictUtf8.GetString(result.StandardOutput).Equals(string.Concat(Enumerable.Repeat("accepted\n", expected.Count)), StringComparison.Ordinal))
            throw new FormatException("incomplete Golden report verification");
    }

    private static Dictionary<string, string>? ReadProtectedRows()
    {
        var path = Environment.GetEnvironmentVariable("STRATALINT_REPORT_FACT_SELECTION");
        if (string.IsNullOrEmpty(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != "lean-report-fact-selection-v1")
            throw new FormatException("Invalid protected report selection.");
        return root.GetProperty("rows").EnumerateObject().ToDictionary(
            property => property.Name,
            property => property.Value.GetString() ?? throw new FormatException("Missing protected report digest."),
            StringComparer.Ordinal);
    }

    private static void ValidateScopedImports(RepositoryFile source, ImmutableArray<string> imports)
    {
        var sourceImports = LeanSourceCatalog.ParseFileImports(source, includeImplicitInit: true)
            .Order(StringComparer.Ordinal).ToImmutableArray();
        if (!imports.SequenceEqual(sourceImports))
            throw new FormatException($"Scoped Lean report imports do not match source for {source.Path.Value}.");
    }

    internal static ImmutableArray<byte> Write(RepositorySnapshot snapshot, LeanAxiomReport report)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(report);
        var expected = ExpectedModules(snapshot);
        var material = JsonSerializer.SerializeToElement(new
        {
            modules = expected
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .Select(item =>
                {
                    if (!report.Files.TryGetValue(item.Value.Path, out var fileReport))
                    {
                        throw new FormatException(
                            $"Lean report is missing {item.Value.Path.Value}.");
                    }

                    var claimSource = fileReport.Refutation is { } refutation
                        ? RefutationClaimSource(snapshot, refutation.ClaimGid)
                        : null;
                    return new
                    {
                        declarations = fileReport.Declarations
                            .OrderBy(static declaration => declaration.NameKey, StringComparer.Ordinal)
                            .ThenBy(static declaration => declaration.Kind, StringComparer.Ordinal)
                            .ThenBy(static declaration => declaration.Name, StringComparer.Ordinal)
                            .Select(declaration => new
                            {
                                axioms = declaration.Axioms
                                    .Distinct(StringComparer.Ordinal)
                                    .Order(StringComparer.Ordinal),
                                include_in_statement = declaration.IncludeInStatement,
                                kind = declaration.Kind,
                                name = declaration.Name,
                                name_key = declaration.NameKey,
                                statement_id = DeclarationStatementId(item.Value.Path, declaration),
                                type_sha256 = declaration.StatementTypeAddress,
                            }),
                        imports = fileReport.Imports
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal),
                        information_registration_errors = fileReport.InformationRegistrationErrors,
                        information_templates = fileReport.InformationTemplates,
                        module = item.Key,
                        source_path = item.Value.Path.Value,
                        source_sha256 = Sha256(item.Value.File.RawBytes.AsSpan()),
                        utility_refutation = fileReport.Refutation is { } evidence ? new
                        {
                            claim_gid = evidence.ClaimGid,
                            claim_source_path = claimSource!.Path.Value,
                            claim_source_sha256 = Sha256(claimSource.RawBytes.AsSpan()),
                            result_gid = evidence.ResultGid,
                            is_closed_negation = evidence.IsClosedNegation,
                        } : null,
                    };
                }),
            schema = Schema,
        }, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        return StructuredCanonicalWriter.WriteJson(material);
    }

    private static LeanRefutationEvidence? ReadRefutation(
        JsonElement module, RepositoryFile source, RepositorySnapshot snapshot)
    {
        if (!module.TryGetProperty("utility_refutation", out var value) || value.ValueKind is JsonValueKind.Null)
            return null;
        RequireProperties(value, ["claim_gid", "claim_source_path", "claim_source_sha256", "result_gid", "is_closed_negation"],
            "utility refutation evidence");
        var claim = RequiredString(value, "claim_gid");
        var result = RequiredString(value, "result_gid");
        var valid = RequiredBoolean(value, "is_closed_negation");
        if (!RepositoryRules.TryHeader(source.Text, out var header)
            || !UtilitySyntax.TryParse(header.Utility, out var declaration, out _)
            || declaration!.BasisKind is not UtilityBasisKind.Refutes
            || declaration.Claim?.Value != claim
            || declaration.Result?.Value != result)
        {
            throw new FormatException($"Utility refutation evidence does not bind the current header: {source.Path.Value}.");
        }

        var claimSource = RefutationClaimSource(snapshot, claim);
        if (RequiredString(value, "claim_source_path") != claimSource.Path.Value
            || RequiredString(value, "claim_source_sha256") != Sha256(claimSource.RawBytes.AsSpan()))
            throw new FormatException($"Utility refutation evidence does not bind the current claim source: {claimSource.Path.Value}.");
        return new(claim, result, valid);
    }

    private static RepositoryFile RefutationClaimSource(RepositorySnapshot snapshot, string claim)
    {
        if (!Gid.TryParse(claim, out var gid) || gid.ToTarget() is not Target.Formal { Declaration: not null } target
            || !snapshot.Files.TryGetValue(target.Path, out var source))
            throw new FormatException($"Refutation claim source is unavailable: {claim}.");
        return source;
    }

    internal static void WriteFile(
        string path,
        RepositorySnapshot snapshot,
        LeanAxiomReport report)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var materials = MaterialsPath(fullPath);
        if (Directory.Exists(materials))
        {
            Directory.Delete(materials, recursive: true);
        }
        if (File.Exists(materials))
        {
            File.Delete(materials);
        }

        var materialByAddress = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var declaration in report.Files.Values
                     .SelectMany(static file => file.Declarations))
        {
            var value = declaration.LoadTypeRepresentation();
            var address = StatementTypeAddress(value);
            if (!string.Equals(address, declaration.StatementTypeAddress, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Lean declaration {declaration.Name} statement material hash does not match its address.");
            }

            if (materialByAddress.TryGetValue(address, out var previous))
            {
                if (!string.Equals(previous, value, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Lean statement material address collision for {address}.");
                }
            }
            else
            {
                materialByAddress.Add(address, value);
            }
        }

        Directory.CreateDirectory(
            Path.GetDirectoryName(fullPath)
                ?? throw new InvalidOperationException("Raw Lean report path has no parent."));
        using (var stream = File.Create(materials))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (var (address, value) in materialByAddress)
            {
                var entry = archive.CreateEntry(
                    StatementMaterialArchive.EntryName(address),
                    CompressionLevel.SmallestSize);
                entry.LastWriteTime = StatementMaterialArchive.CanonicalTimestamp;
                using var destination = entry.Open();
                destination.Write(StrictUtf8.GetBytes(value));
            }
        }
        File.WriteAllBytes(fullPath, Write(snapshot, report).AsSpan());
    }

    internal static string MaterialsPath(string reportPath) =>
        Path.GetFullPath(reportPath) + ".materials.zip";

    internal static string ContentAddress(ReadOnlySpan<byte> canonicalBytes) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(canonicalBytes));

    internal static Func<string, string> OpenStatementMaterialSource(
        string reportPath,
        IEnumerable<string> addresses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportPath);
        ArgumentNullException.ThrowIfNull(addresses);
        var archive = StatementMaterialArchive.Open(MaterialsPath(reportPath), addresses);
        return archive.Read;
    }

    private static ImmutableArray<LeanDeclaration> ReadDeclarations(
        JsonElement declarations,
        StatementMaterialArchive? materialArchive, bool issued)
    {
        var builder = ImmutableArray.CreateBuilder<LeanDeclaration>();
        string? previousNameKey = null;
        foreach (var declarationElement in declarations.EnumerateArray())
        {
            if (!issued) RequireProperties(
                declarationElement,
                [
                    "axioms", "include_in_statement", "kind", "name", "name_key",
                    "statement_id", "type_sha256",
                ],
                "raw Lean declaration");
            var nameKey = RequiredString(declarationElement, "name_key");
            if (!issued) RequireStrictOrder(previousNameKey, nameKey, "declarations");
            previousNameKey = nameKey;
            var statementTypeAddress = RequiredString(declarationElement, "type_sha256");
            var statementId = RequiredString(declarationElement, "statement_id");
            if (!issued && (!FrozenHashSyntax.IsSha256(statementTypeAddress)
                || !FrozenHashSyntax.IsSha256(statementId)))
            {
                throw new FormatException(
                    "Raw Lean declaration statement addresses must be canonical SHA-256 values.");
            }

            builder.Add(new LeanDeclaration(
                RequiredString(declarationElement, "name"),
                RequiredString(declarationElement, "kind"),
                statementTypeAddress,
                statementId,
                ReadSortedStrings(RequiredArray(declarationElement, "axioms"), "axioms", issued),
                materialArchive is null
                    ? () => throw new InvalidDataException(
                        "Lean declaration has no statement material source; read the report from its file path.")
                    : () => materialArchive.Read(statementTypeAddress))
            {
                IncludeInStatement = RequiredBoolean(declarationElement, "include_in_statement"),
                NameKey = nameKey,
            });
        }

        return builder.ToImmutable();
    }

    private sealed class StatementMaterialArchive
    {
        private const string EntryPrefix = "sha256/";
        private readonly Lazy<ArchiveContents> contents;
        private readonly Lazy<bool> addressesValidated;
        private readonly ConcurrentDictionary<string, Lazy<string>> material = new(StringComparer.Ordinal);

        private StatementMaterialArchive(string path, Func<IEnumerable<string>> expectedAddresses, Func<IEnumerable<string>>? requiredAddresses = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(expectedAddresses);
            var fullPath = Path.GetFullPath(path);
            contents = new Lazy<ArchiveContents>(
                () => Load(fullPath),
                LazyThreadSafetyMode.ExecutionAndPublication);
            addressesValidated = new Lazy<bool>(
                () =>
                {
                    ValidateAddresses(expectedAddresses(), requiredAddresses?.Invoke(), contents.Value);
                    return true;
                },
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        internal static DateTimeOffset CanonicalTimestamp { get; } =
            new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

        internal static StatementMaterialArchive Open(
            string path,
            IEnumerable<string> expectedAddresses) =>
            new(path, () => expectedAddresses);

        internal static StatementMaterialArchive Open(
            string path,
            Func<IEnumerable<string>> expectedAddresses, Func<IEnumerable<string>>? requiredAddresses = null) =>
            new(path, expectedAddresses, requiredAddresses);

        private static ArchiveContents Load(string path)
        {
            if (!File.Exists(path))
            {
                throw new InvalidDataException($"Lean statement material archive is missing: {path}");
            }

            FileStream? stream = null;
            ZipArchive? archive = null;
            try
            {
                // The archive can exceed the managed array limit. Keep its
                // seekable file open for lazy reads, including after a producer
                // replaces the pathname with a newer completed archive.
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                archive = new ZipArchive(stream, ZipArchiveMode.Read);
                var builder = ImmutableDictionary.CreateBuilder<string, ZipArchiveEntry>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith(EntryPrefix, StringComparison.Ordinal)
                        || !FrozenHashSyntax.IsSha256("sha256:" + entry.FullName[EntryPrefix.Length..])
                        || !builder.TryAdd(entry.FullName, entry))
                    {
                        throw new InvalidDataException(
                            $"Lean statement material archive has a malformed or duplicate entry: {path}");
                    }
                }

                var contents = new ArchiveContents(archive, builder.ToImmutable());
                archive = null;
                stream = null;
                return contents;
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    $"Lean statement material archive is invalid: {path}", exception);
            }
            catch (IOException exception)
            {
                throw new InvalidDataException(
                    $"Lean statement material archive cannot be read: {path}", exception);
            }
            finally
            {
                // Ownership moves to ArchiveContents only after the complete
                // entry index has been validated. Failed loads retain no handle.
                archive?.Dispose();
                stream?.Dispose();
            }
        }

        internal static string EntryName(string address) => EntryPrefix + address[7..];

        private static void ValidateAddresses(
            IEnumerable<string> addresses, IEnumerable<string>? required,
            ArchiveContents archive)
        {
            var expected = addresses
                .Select(EntryName)
                .ToImmutableHashSet(StringComparer.Ordinal);
            var missing = (required?.Select(EntryName) ?? expected)
                .Except(archive.Entries.Keys, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();
            if (missing is not null)
            {
                throw new InvalidDataException(
                    $"Lean statement material archive is missing {missing}.");
            }

            var extra = archive.Entries.Keys
                .Except(expected, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();
            if (extra is not null)
            {
                throw new InvalidDataException(
                    $"Lean statement material archive has unreferenced entry {extra}.");
            }
        }

        internal string Read(string address)
        {
            if (!FrozenHashSyntax.IsSha256(address))
            {
                throw new InvalidDataException("Lean statement material address is malformed.");
            }

            _ = addressesValidated.Value;
            return material.GetOrAdd(
                address,
                value => new Lazy<string>(
                    () => ReadCore(value, materialize: true)!,
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }

        internal void ValidateAll()
        {
            _ = addressesValidated.Value;
            // Validate every entry without retaining expanded strings in the
            // demand-read cache for the lifetime of the report.
            foreach (var name in contents.Value.Entries.Keys)
                _ = ReadCore("sha256:" + name[EntryPrefix.Length..], materialize: false);
        }

        internal void ValidateScopedStatementIdentities(IEnumerable<KeyValuePair<string, LeanFileReport>> reports,
            string? verifier)
        {
            _ = addressesValidated.Value;
            if (verifier is not null)
            {
                VerifyMaterials(verifier, reports);
                return;
            }
            var bytes = new byte[64 * 1024];
            var chars = new char[StrictUtf8.GetMaxCharCount(bytes.Length)];
            foreach (var (path, report) in reports)
            {
                var repoPath = RepoPath.CreateKnown(path);
                foreach (var declaration in report.Declarations)
                {
                    using var statement = FrozenContentHash.Start(FrozenHashDomains.Statement);
                    statement.AppendData(CanonicalStatementWriter.WriteDeclarationPrefix(repoPath, declaration));
                    AppendScopedMaterial(declaration.StatementTypeAddress, bytes, chars, statement);
                    statement.AppendData(CanonicalStatementWriter.DeclarationSuffix);
                    if (!string.Equals(FrozenContentHash.Finish(statement), declaration.PrecomputedStatementId,
                            StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"Scoped Lean report statement identity does not match material: {path}:{declaration.Name}.");
                    }
                }
            }
        }

        private void VerifyMaterials(string verifier, IEnumerable<KeyValuePair<string, LeanFileReport>> reports)
        {
            if (!Path.IsPathFullyQualified(verifier) || !File.Exists(verifier))
                throw new InvalidDataException("missing installed Golden material verifier");
            var expected = reports.Sum(row => row.Value.Declarations.Length);
            var archive = contents.Value;
            var result = BoundedProcessRunner.Run(verifier, ["check-materials"],
                Directory.GetCurrentDirectory(), BoundedProcessRunner.HangDetectionBudget, 1024 * 1024,
                writeInput: (input, cancellation) =>
                {
                    var buffer = new byte[64 * 1024];
                    foreach (var (path, report) in reports)
                    foreach (var declaration in report.Declarations)
                    {
                        var address = declaration.StatementTypeAddress;
                        var entry = GetEntry(archive, address);
                        JsonSerializer.Serialize(input, new
                        {
                            path,
                            kind = declaration.Kind,
                            name_key = declaration.NameKey,
                            address,
                            statement_id = declaration.PrecomputedStatementId,
                            length = entry.Length,
                        });
                        input.WriteByte(10);
                        lock (archive.Gate)
                        {
                            using var source = entry.Open();
                            var remaining = (int)entry.Length;
                            while (remaining > 0)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                var chunk = buffer.AsSpan(0, Math.Min(remaining, buffer.Length));
                                source.ReadExactly(chunk);
                                input.Write(chunk);
                                remaining -= chunk.Length;
                            }
                        }
                    }
                });
            if (result.ExitCode != 0)
                throw new InvalidDataException(StrictUtf8.GetString(result.StandardError));
            if (StrictUtf8.GetString(result.StandardOutput) != FormattableString.Invariant($"accepted {expected}\n"))
                throw new InvalidDataException("incomplete Golden material verification");
        }

        private void AppendScopedMaterial(string address, byte[] bytes, char[] chars, IncrementalHash statement)
        {
            var archive = contents.Value;
            var entry = GetEntry(archive, address);
            using var raw = FrozenContentHash.Start(FrozenHashDomains.Statement);
            var decoder = StrictUtf8.GetDecoder();
            Action<ReadOnlySpan<byte>> appendEscaped = statement.AppendData;
            try
            {
                lock (archive.Gate)
                {
                    using var stream = entry.Open();
                    // Read exactly the advertised uncompressed size, as demand reads do.
                    var remaining = (int)entry.Length;
                    while (remaining > 0)
                    {
                        var chunk = bytes.AsSpan(0, Math.Min(remaining, bytes.Length));
                        stream.ReadExactly(chunk);
                        remaining -= chunk.Length;
                        raw.AppendData(chunk);
                        var count = decoder.GetChars(chunk, chars, flush: remaining == 0);
                        StructuredCanonicalWriter.WriteJsonStringContent(appendEscaped, chars.AsSpan(0, count));
                    }
                }
            }
            catch (DecoderFallbackException exception)
            {
                throw InvalidMaterialEncoding(address, exception);
            }

            ValidateMaterialHash(address, FrozenContentHash.Finish(raw));
        }

        private static ZipArchiveEntry GetEntry(ArchiveContents archive, string address)
        {
            if (!archive.Entries.TryGetValue(EntryName(address), out var entry))
            {
                throw new InvalidDataException($"Lean statement material is missing for {address}.");
            }
            if (entry.Length > int.MaxValue)
            {
                throw new InvalidDataException($"Lean statement material is too large for {address}.");
            }

            return entry;
        }

        private string? ReadCore(string address, bool materialize)
        {
            var archive = contents.Value;
            var entry = GetEntry(archive, address);
            var bytes = new byte[(int)entry.Length];
            lock (archive.Gate)
            {
                using var stream = entry.Open();
                stream.ReadExactly(bytes);
            }

            string? value = null;
            try
            {
                if (materialize) value = StrictUtf8.GetString(bytes);
                else _ = StrictUtf8.GetCharCount(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw InvalidMaterialEncoding(address, exception);
            }

            ValidateMaterialHash(address, FrozenContentHash.Compute(FrozenHashDomains.Statement, bytes));
            return value;
        }

        private static InvalidDataException InvalidMaterialEncoding(string address, DecoderFallbackException exception) =>
            new($"Lean statement material is not strict UTF-8 for {address}.", exception);

        private static void ValidateMaterialHash(string address, string actual)
        {
            if (!string.Equals(actual, address, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Lean statement material hash mismatch for {address}: actual {actual}.");
            }
        }

        private sealed class ArchiveContents(ZipArchive archive, ImmutableDictionary<string, ZipArchiveEntry> entries)
        {
            internal object Gate { get; } = new();

            internal ZipArchive Archive { get; } = archive;

            internal ImmutableDictionary<string, ZipArchiveEntry> Entries { get; } = entries;
        }
    }

    private static string DeclarationStatementId(RepoPath path, LeanDeclaration declaration) =>
        CanonicalStatementWriter.DeclarationStatementId(path, declaration);

    private static string StatementTypeAddress(string value) =>
        FrozenContentHash.Compute(FrozenHashDomains.Statement, StrictUtf8.GetBytes(value));

    private static ImmutableArray<string> ReadSortedStrings(JsonElement array, string context, bool issued = false)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        string? previous = null;
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } value)
            {
                throw new FormatException($"Raw Lean report {context} must contain strings.");
            }

            if (!issued) RequireStrictOrder(previous, value, context);
            previous = value;
            builder.Add(value);
        }

        return builder.ToImmutable();
    }

    private static void RequireStrictOrder(string? previous, string current, string context)
    {
        if (previous is not null && string.CompareOrdinal(previous, current) >= 0)
        {
            throw new FormatException($"Raw Lean report {context} must be sorted and unique.");
        }
    }

    private static string ByteAt(ReadOnlySpan<byte> bytes, int index) =>
        index < bytes.Length ? $"0x{bytes[index]:x2}" : "end-of-file";

    private static Dictionary<string, (RepoPath Path, RepositoryFile File)> ExpectedModules(
        RepositorySnapshot snapshot) => snapshot.Files
        .Where(static item => LeanClosureValidator.IsReportLean(item.Key.Value))
        .ToDictionary(
            static item => ModuleName(item.Key.Value),
            static item => (item.Key, item.Value),
            StringComparer.Ordinal);

    private static string ModuleName(string path) => path == "Trureturing.lean"
        ? "Trureturing"
        : path[..^5].Replace('/', '.');

    private static string Sha256(ReadOnlySpan<byte> bytes) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static JsonElement RequiredArray(JsonElement element, string property) =>
        element.TryGetProperty(property, out var child) && child.ValueKind == JsonValueKind.Array
            ? child
            : throw new FormatException($"Raw Lean report field {property} must be an array.");

    private static string RequiredString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var child) && child.ValueKind == JsonValueKind.String
            ? child.GetString() ?? throw new FormatException($"Raw Lean report field {property} is null.")
            : throw new FormatException($"Raw Lean report field {property} must be a string.");

    private static bool RequiredBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var child)
            && child.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? child.GetBoolean()
                : throw new FormatException($"Raw Lean report field {property} must be a boolean.");

    private static void RequireProperties(
        JsonElement element,
        IReadOnlyCollection<string> expected,
        string context)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"{context} must be an object.");
        }

        var actual = element.EnumerateObject().Select(static property => property.Name).ToArray();
        if (actual.Length != expected.Count
            || !actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
        {
            throw new FormatException($"{context} has unexpected fields.");
        }
    }
}
