using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Directory = StrataLint.TestSupport.TemporaryFileSystem.Directory;
using File = StrataLint.TestSupport.TemporaryFileSystem.File;

namespace StrataLint.Engine.Tests;

public sealed class PublishedCheckMaterialsTests
{
    private const string CliLock = "tools/StrataLint.Cli/packages.lock.json";
    private const string EngineLock = "tools/StrataLint.Engine/packages.lock.json";
    private const string Tower = "tools/TOWER.yaml";
    private static readonly string[] Locks =
    [
        CliLock, EngineLock, "tools/StrataLint.Lean/packages.lock.json",
        "tools/StrataLint.Scribe/packages.lock.json", "tools/Trureturing.Truth/packages.lock.json",
    ];

    [Fact]
    public void FiveLocksSatisfyCapacityAndFormulaAuthenticatesTheRequiredTower()
    {
        using var package = new Package();
        string[] inputs = [.. Locks, Tower];
        var sourceRoot = TestRepositoryLayout.FindRoot();
        var originals = inputs.ToDictionary(path => path,
            path => System.IO.File.ReadAllBytes(Path.Combine(sourceRoot, path)), StringComparer.Ordinal);
        var hashes = originals.ToDictionary(entry => entry.Key, entry => package.Write(entry.Key, entry.Value),
            StringComparer.Ordinal);
        var towerHash = hashes[Tower];
        hashes.Remove(Tower);
        var five = Snapshot(JsonSerializer.Serialize(hashes), Locks, inputs);

        Assert.Empty(RepositoryRules.CurrentCapacity(five, package.Root));
        var missing = Assert.Single(CheckFormulas(five, package.Root, inputs));
        Assert.Equal(RegisteredCheckMaterials.ManifestPath, missing.Path);
        Assert.Contains($"registered input is absent: SL-015: {Tower}", missing.Message);

        hashes.Add(Tower, towerHash);
        var six = Snapshot(JsonSerializer.Serialize(hashes), Locks, inputs);
        Assert.Empty(RepositoryRules.CurrentCapacity(six, package.Root));
        Assert.Empty(CheckFormulas(six, package.Root, inputs));
        var selected = RegisteredCheckMaterials.Read(six, "SL-015", package.Root);
        Assert.Equal(inputs.Order(StringComparer.Ordinal), selected.Select(file => file.Path.Value));
        foreach (var file in selected)
        {
            Assert.Equal(originals[file.Path.Value], file.RawBytes.ToArray());
            Assert.Equal(Encoding.UTF8.GetString(originals[file.Path.Value]), file.Text);
            Assert.False(six.TryGetFile(file.Path.Value, out _));
        }
    }

    [Theory]
    [InlineData("missing_required: []\n", "invalid TOWER schema: tower root keys are not canonical")]
    [InlineData("schema_version: 1\ncomponents: []\nother: []\n", "invalid TOWER schema: tower root keys are not canonical")]
    [InlineData("schema_version: 1\nschema_version: 2\n", "invalid TOWER schema: duplicate key 'schema_version' on line 2")]
    [InlineData("schema_version: 1\ncomponents:\n  - id: x\nbootstrap: []\n",
        "invalid TOWER schema: tower components[0] keys are not canonical")]
    [InlineData("schema_version: 1\ncomponents: []\nbootstrap: []\n",
        "invalid TOWER schema: tower bootstrap must be a mapping")]
    [InlineData("missing_required: []", "structured artifact must end with exactly one LF")]
    public void LedgerChecksAuthenticatedTowerWithTheSameDiagnosticsAsTrackedTower(string text, string diagnostic)
    {
        using var package = new Package();
        var binding = Bind(Tower, package.Write(Tower, Encoding.UTF8.GetBytes(text)));
        var published = Snapshot(binding, [], [Tower]);
        var tracked = Snapshot(binding, [], [Tower], (Tower, text));

        Assert.Equal(new RuleFinding(Tower, diagnostic), Assert.Single(CheckLedger(published, package.Root)));
        Assert.Equal(CheckLedger(tracked, package.Root).AsEnumerable(), CheckLedger(published, package.Root).AsEnumerable());

        File.Delete(Path.Combine(package.Root, "CheckMaterials", Tower));
        Assert.DoesNotContain(CheckLedger(published, package.Root), finding => finding.Path == Tower);
        Assert.Equal(new RuleFinding(Tower, diagnostic), Assert.Single(CheckLedger(tracked, package.Root)));
        Assert.Contains("missing, empty or non-regular published member", Failure(published, "SL-015", package.Root));
    }

    [Fact]
    public void LedgerAcceptsSchemaWithoutSelftestArchitectureAndKeepsDecoderDiagnostic()
    {
        const string text = "schema_version: 1\ncomponents: []\nbootstrap:\n  id: root\n  judge: x\n"
            + "  reason: external\n  commit: abc\n  pull_request: 1\n  verification: pending\n";
        using var package = new Package();
        var binding = Bind(Tower, package.Write(Tower, Encoding.UTF8.GetBytes(text)));
        Assert.Empty(CheckLedger(Snapshot(binding, [], [Tower]), package.Root));
        byte[] invalid = [0x61, 0xff];
        var original = Assert.IsType<TowerManifestParseOutcome.Invalid>(TowerManifestParser.Parse(invalid));
        Assert.Equal(original.Message, TowerManifestParser.SchemaDiagnostic(invalid));
    }

    [Fact]
    public void LedgerKeepsPublishedTowerOutsideTrackedAndHistoricalScopes()
    {
        using var package = new Package();
        var valid = System.IO.File.ReadAllText(Path.Combine(TestRepositoryLayout.FindRoot(), Tower));
        var binding = Bind(Tower, package.Write(Tower, "missing_required: []\n"u8.ToArray()));
        var published = Snapshot(binding, [], [Tower]);
        var indexed = RepositorySnapshot.Create(published.Files,
            [new RepositoryPathInventoryEntry(Tower, "100644", "absent", null, null)]);
        Assert.Empty(CheckLedger(indexed, package.Root));
        Assert.Empty(CheckLedger(Snapshot(binding, [], []), package.Root));
        Assert.Empty(CheckLedger(Snapshot(binding, [], [Tower], (Tower, valid)), package.Root));
        Assert.Empty(CheckLedger(Snapshot(binding, [], [Tower], (ToolsRelease.PinPath, "{}"), (Tower, valid)), package.Root));

        package.Write(Tower, Encoding.UTF8.GetBytes(valid));
        Assert.Empty(CheckLedger(published, package.Root));
        Assert.Contains("published member SHA-256 mismatch", Failure(published, "SL-015", package.Root));
        Assert.Empty(CheckLedger(Snapshot(Bind(Tower, package.Write(Tower, Encoding.UTF8.GetBytes(valid))), [], [Tower]),
            package.Root));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"sha256\":\"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff\"}")]
    public void AnUnrecognizedPinCannotSupplyTowerOrLockFiles(string pin)
    {
        using var package = new Package();
        var bindings = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [Tower] = package.Write(Tower, "missing_required: []\n"u8.ToArray()),
            [CliLock] = package.Write(CliLock, "{}\n"u8.ToArray()),
        });
        var candidate = Snapshot(bindings, [CliLock], [Tower], (ToolsRelease.PinPath, pin));
        Assert.Empty(CheckLedger(candidate, package.Root));
        AssertMissing(candidate, "SL-015", Tower, package.Root);
        AssertMissing(candidate, "SL-003", CliLock, package.Root);
    }

    [Theory]
    [InlineData("{", "invalid JSON:")]
    [InlineData("{\"dependencies\":[{\"formula\":\"unbound\",\"refs\":{}}]}", "unbound formula ref unbound")]
    public void FormulaTraversesPackagedJsonWhenAllowedByPathPolicy(string text, string diagnostic)
    {
        using var package = new Package();
        var hash = package.Write(CliLock, Encoding.UTF8.GetBytes(text));
        var snapshot = Snapshot(Bind(CliLock, hash), [CliLock], [CliLock]);

        Assert.Empty(RepositoryRules.CurrentCapacity(snapshot, package.Root));
        Assert.Empty(CheckFormulas(snapshot, package.Root, []));
        var finding = Assert.Single(CheckFormulas(snapshot, package.Root, [CliLock]));
        Assert.Equal(CliLock, finding.Path);
        Assert.StartsWith(diagnostic, finding.Message);
    }

    [Fact]
    public void OnlyExactHostRuleLiteralsSelectMembers()
    {
        using var package = new Package();
        var binding = Bind(CliLock, package.Write(CliLock, "{}\r\n"u8.ToArray()));
        var tracked = (EngineLock, "{}\n");

        var globOnly = Snapshot(binding, ["tools/*/packages.lock.json"], [], tracked);
        Assert.Equal(EngineLock, Assert.Single(RegisteredCheckMaterials.Read(globOnly, "SL-003", package.Root)).Path.Value);
        var literal = Snapshot(binding, ["tools/*/packages.lock.json", CliLock], []);
        Assert.Equal(CliLock, Assert.Single(RegisteredCheckMaterials.Read(literal, "SL-003", package.Root)).Path.Value);
        var ordinary = Snapshot(binding, [CliLock], []);
        AssertMissing(ordinary, "SL-004", CliLock, package.Root);
        var malformed = Snapshot("null", [CliLock], [], (CliLock, "source\n"));
        Assert.Equal("source\n", Assert.Single(RegisteredCheckMaterials.Read(malformed, "SL-004", package.Root)).Text);
        var unbound = Snapshot(null, [CliLock], []);
        AssertMissing(unbound, "SL-003", CliLock, package.Root);
    }

    [Fact]
    public void RequiredLiteralsFailInRegistrationOrder()
    {
        using var package = new Package();
        var binding = Bind(CliLock, new string('0', 64));
        var snapshot = Snapshot(binding, [EngineLock, CliLock], []);
        AssertMissing(snapshot, "SL-003", EngineLock, package.Root);
    }

    [Fact]
    public void AnalyzerAndLockBindingsCanSupplyTheSameRegistration()
    {
        using var package = new Package();
        const string analyzer = "tools/Architecture/BannedSymbols.txt";
        var scriptDirectory = Path.Combine(package.Root, "Scripting");
        Directory.CreateDirectory(scriptDirectory);
        var analyzerBytes = "analyzer text\n"u8.ToArray();
        File.WriteAllBytes(Path.Combine(scriptDirectory, "BannedSymbols.txt"), analyzerBytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(analyzerBytes));
        var declaration = JsonSerializer.Serialize(new
        {
            schema = "managed-analyzer-inputs-v1",
            files = new Dictionary<string, string>
            {
                [analyzer] = hash,
                ["tools/Architecture/BannedSymbols.Determinism.txt"] = hash,
                ["tools/Architecture/BannedSymbols.Guid.txt"] = hash,
            },
        });
        var lockHash = package.Write(CliLock, "{}\n"u8.ToArray());
        var snapshot = Snapshot(Bind(CliLock, lockHash), [analyzer, CliLock], [],
            ("Meta/ReportProducers/managed-analyzer-inputs.json", declaration));

        var files = RegisteredCheckMaterials.Read(snapshot, "SL-003", package.Root);
        Assert.Equal([analyzer, CliLock], files.Select(file => file.Path.Value));
        Assert.Equal(["analyzer text\n", "{}\n"], files.Select(file => file.Text));
    }

    [Theory]
    [InlineData("missing", "missing, empty or non-regular published member")]
    [InlineData("digest", "published member SHA-256 mismatch")]
    public void FailedVerificationNamesTheSelectedMember(string fault, string diagnostic)
    {
        using var package = new Package();
        if (fault == "digest") package.Write(CliLock, "{}"u8.ToArray());
        var snapshot = Snapshot(Bind(CliLock, new string('0', 64)), [CliLock], []);
        Assert.Contains($"invalid published material: {CliLock}: {diagnostic}",
            Failure(snapshot, "SL-003", package.Root));
    }

    [Theory]
    [InlineData("null", "published_materials must be an object")]
    [InlineData("[]", "published_materials must be an object")]
    [InlineData("{},\"published_materials\":{}", "duplicate published_materials declaration")]
    [InlineData("{\"tools/../TOWER.yaml\":\"HASH\"}", "unknown published_materials path: tools/../TOWER.yaml")]
    [InlineData("{\"other.json\":\"HASH\"}", "unknown published_materials path: other.json")]
    [InlineData("{\"\\uD800\":\"HASH\"}", "invalid published_materials string")]
    [InlineData("{\"CLI\":\"HASH\",\"CLI\":\"HASH\"}", "invalid or duplicate published_materials digest: CLI")]
    [InlineData("{\"CLI\":\"UPPER\"}", "invalid or duplicate published_materials digest: CLI")]
    [InlineData("{\"CLI\":\"NONHEX\"}", "invalid or duplicate published_materials digest: CLI")]
    public void InvalidBindingsReportSchemaFailure(string bindings, string diagnostic)
    {
        using var package = new Package();
        bindings = bindings.Replace("CLI", CliLock, StringComparison.Ordinal)
            .Replace("HASH", new string('a', 64), StringComparison.Ordinal)
            .Replace("UPPER", new string('A', 64), StringComparison.Ordinal)
            .Replace("NONHEX", new string('g', 64), StringComparison.Ordinal);
        var snapshot = Snapshot(bindings, [CliLock], []);
        Assert.Contains(diagnostic.Replace("CLI", CliLock, StringComparison.Ordinal), Failure(snapshot, "SL-003", package.Root));
    }

    [Fact]
    public void SourceOwnershipWinsIndependentlyForEachMember()
    {
        using var package = new Package();
        var engine = package.Write(EngineLock, "{}\r\n"u8.ToArray());
        var bindings = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [CliLock] = new('0', 64),
            [EngineLock] = engine,
        });
        var tracked = Snapshot(bindings, [CliLock, EngineLock], [], (CliLock, "tracked\n"));
        var files = RegisteredCheckMaterials.Read(tracked, "SL-003", package.Root);
        Assert.Same(tracked.Files[RepoPath.CreateKnown(CliLock)], files[0]);
        Assert.Equal("{}\r\n", files[1].Text);

        var absent = Snapshot(bindings, [EngineLock], []);
        var indexed = RepositorySnapshot.Create(absent.Files,
            [new RepositoryPathInventoryEntry(EngineLock, "100644", "absent", null, null)]);
        AssertMissing(indexed, "SL-003", EngineLock, package.Root);

        var pin = (ToolsRelease.PinPath, "{}");
        AssertMissing(Snapshot(bindings, [EngineLock], [], pin), "SL-003", EngineLock, package.Root);
        var historical = Snapshot(bindings, [EngineLock], [], pin, (EngineLock, "historical\n"));
        Assert.Same(historical.Files[RepoPath.CreateKnown(EngineLock)],
            Assert.Single(RegisteredCheckMaterials.Read(historical, "SL-003", package.Root)));
    }

    private static string Bind(string path, string hash) => JsonSerializer.Serialize(new Dictionary<string, string> { [path] = hash });

    private static void AssertMissing(RepositorySnapshot snapshot, string id, string path, string root) =>
        Assert.Contains($"registered input is absent: {id}: {path}", Failure(snapshot, id, root));

    private static string Failure(RepositorySnapshot snapshot, string id, string root) =>
        Assert.Throws<InvalidDataException>(() => RegisteredCheckMaterials.Read(snapshot, id, root)).Message;

    private static RepositorySnapshot Snapshot(string? bindings, string[] capacityInputs, string[] formulaInputs,
        params (string Path, string Text)[] files)
    {
        var registration = JsonSerializer.Serialize(new
        {
            schema = "ci-check-input-registration-v2",
            checks = new[]
            {
                new { id = "SL-003", materials = capacityInputs, material_excludes = Array.Empty<string>() },
                new { id = "SL-004", materials = capacityInputs, material_excludes = Array.Empty<string>() },
                new { id = "SL-015", materials = formulaInputs, material_excludes = Array.Empty<string>() },
            },
        });
        if (bindings is not null) registration = registration[..^1] + ",\"published_materials\":" + bindings + "}";
        var entries = files.Select(file => RawRepositoryEntry.FromText(file.Path, file.Text)).Append(
            RawRepositoryEntry.FromText(RegisteredCheckMaterials.ManifestPath, registration));
        return Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(RawRepositorySnapshot.Create(entries))).Snapshot;
    }

    private static ImmutableArray<RuleFinding> CheckFormulas(RepositorySnapshot snapshot, string root, string[] paths)
    {
        var entries = paths.Select(path => new FileMapEntry(path, FileMapKind.Program, FileMapAdmissionPlane.Judge,
            "none", ["dotnet"], ["dotnet-test"], false, "none", "100644", "committed-source", null, null));
        var manifest = new FileMapManifest(new("test", "test", 0, "test"), entries.ToImmutableArray(),
            ImmutableDictionary<ArtifactKindId, ArtifactPolicy>.Empty);
        var policy = ValidatedPolicy.Create(manifest, [new("Carrier", "S0", "Test domain")]);
        var selection = CurrentRuleSelection.Create(
            RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), ["SL-015"]);
        return RepositoryRules.ValidateRegisteredFormulas(CurrentRuleContext.CreateWithoutLean(snapshot, policy, null, selection), root);
    }

    private static ImmutableArray<RuleFinding> CheckLedger(RepositorySnapshot snapshot, string root)
    {
        var manifest = new FileMapManifest(new("test", "test", 0, "test"), [],
            ImmutableDictionary<ArtifactKindId, ArtifactPolicy>.Empty);
        var policy = ValidatedPolicy.Create(manifest, [new("Carrier", "S0", "Test domain")]);
        var selection = CurrentRuleSelection.Create(
            RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), ["SL-019"]);
        return RepositoryRules.ValidateLedger(CurrentRuleContext.CreateWithoutLean(snapshot, policy, null, selection), root);
    }

    private sealed class Package : IDisposable
    {
        private readonly TemporaryDirectory temporary = new();
        internal string Root => temporary.Path;

        internal string Write(string path, byte[] bytes)
        {
            var member = Path.Combine(Root, "CheckMaterials", path);
            Directory.CreateDirectory(Path.GetDirectoryName(member)!);
            File.WriteAllBytes(member, bytes);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        public void Dispose() => temporary.Dispose();
    }
}
