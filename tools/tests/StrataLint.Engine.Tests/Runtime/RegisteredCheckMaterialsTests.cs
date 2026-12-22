using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Directory = StrataLint.TestSupport.TemporaryFileSystem.Directory;
using File = StrataLint.TestSupport.TemporaryFileSystem.File;

namespace StrataLint.Engine.Tests;

[CollectionDefinition("Capacity evaluator", DisableParallelization = true)]
public sealed class CapacityEvaluatorCollection { }

[Collection("Capacity evaluator")]
public sealed class RegisteredCheckMaterialsTests
{
    private const string Declaration = "Meta/ReportProducers/managed-analyzer-inputs.json";
    private const string Main = "tools/Architecture/BannedSymbols.txt";
    private const string Determinism = "tools/Architecture/BannedSymbols.Determinism.txt";
    private const string Guid = "tools/Architecture/BannedSymbols.Guid.txt";
    private const string CliLock = "tools/StrataLint.Cli/packages.lock.json";
    private const string EngineLock = "tools/StrataLint.Engine/packages.lock.json";
    private const string Tower = "tools/TOWER.yaml";
    private static readonly string[] Inputs = [Main, Determinism, Guid];

    [Fact]
    public void ScribeSdkReadsOnlyRegisteredMissingRulesAndPreservesChanges()
    {
        using var package = new Package();
        var snapshot = Snapshot("SL-003", Inputs, package.Declaration, (Main, "local policy"));
        var changes = RawChangeSet.Create([Guid]);
        var member = Assert.Single(RegisteredCheckMaterials.ReadScribeSdkRules(snapshot, changes, package.Root));
        Assert.Equal(Determinism, member.Path.Value);
        Assert.Equal(package.Bytes[Determinism], member.RawBytes.ToArray());
        Assert.Empty(RegisteredCheckMaterials.ReadScribeSdkRules(Snapshot("SL-003", Inputs, null), changes, package.Root));
        File.WriteAllText(package.Member(Determinism), "changed");
        Assert.Throws<InvalidDataException>(() =>
            RegisteredCheckMaterials.ReadScribeSdkRules(snapshot, changes, package.Root).ToArray());
    }

    [Theory]
    [InlineData("SL-003")]
    [InlineData("SL-015")]
    public void ResolvesSelectedOriginalBytesWithoutAddingSnapshotFiles(string id)
    {
        using var package = new Package();
        var root = TestRepositoryLayout.FindRoot();
        foreach (var path in Inputs)
            package.Write(path, System.IO.File.ReadAllBytes(Path.Combine(root, path)));
        var snapshot = Snapshot(id, Inputs, package.Declaration);
        var selected = RegisteredCheckMaterials.Read(snapshot, id, package.Root);

        Assert.Equal(Inputs.Order(StringComparer.Ordinal), selected.Select(file => file.Path.Value));
        foreach (var file in selected)
        {
            Assert.Equal(package.Bytes[file.Path.Value], file.RawBytes.ToArray());
            Assert.Equal(Encoding.UTF8.GetString(package.Bytes[file.Path.Value]), file.Text);
            Assert.False(snapshot.TryGetFile(file.Path.Value, out _));
        }
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("pin")]
    [InlineData("missing")]
    [InlineData("directory")]
    [InlineData("empty")]
    public void InvalidPublishedMemberHasNamedFailure(string fault)
    {
        using var package = new Package();
        var declaration = package.Declaration;
        if (fault == "pin")
            declaration = declaration.Replace(package.Hash(Determinism), new string('0', 64), StringComparison.Ordinal);
        var snapshot = Snapshot("SL-003", Inputs, declaration);
        if (fault == "digest") File.WriteAllText(package.Member(Determinism), "changed\n");
        else if (fault == "empty") File.WriteAllBytes(package.Member(Determinism), []);
        else if (fault is "missing" or "directory")
        {
            File.Delete(package.Member(Determinism));
            if (fault == "directory") Directory.CreateDirectory(package.Member(Determinism));
        }
        var failure = Assert.Throws<InvalidDataException>(() => RegisteredCheckMaterials.Read(snapshot, "SL-003", package.Root));
        Assert.Contains($"invalid published analyzer material: {Determinism}", failure.Message);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("uppercase")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("incomplete")]
    public void InvalidDeclarationFailsWhenSelected(string fault)
    {
        using var package = new Package();
        var json = package.Declaration;
        var hash = package.Hash(Main);
        json = fault switch
        {
            "schema" => json.Replace("managed-analyzer-inputs-v1", "managed-analyzer-inputs-v2", StringComparison.Ordinal),
            "uppercase" => json.Replace(hash, hash.ToUpperInvariant(), StringComparison.Ordinal),
            "duplicate" => json.Replace("\"files\":{", $"\"files\":{{\"{Main}\":\"{hash}\",", StringComparison.Ordinal),
            "extra" => json.Replace("\"files\":{", $"\"files\":{{\"other.txt\":\"{hash}\",", StringComparison.Ordinal),
            "incomplete" => json.Replace($"\"{Main}\":\"{hash}\",", "", StringComparison.Ordinal),
            _ => throw new InvalidOperationException(),
        };
        var snapshot = Snapshot("SL-015", [Main], json);
        Assert.Contains(Declaration, Assert.Throws<InvalidDataException>(() =>
            RegisteredCheckMaterials.Read(snapshot, "SL-015", package.Root)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalAndAggregateSnapshotsKeepMissingLiteralFailure(bool aggregate)
    {
        using var package = new Package();
        var snapshot = aggregate
            ? Snapshot("SL-003", Inputs, package.Declaration, ("Meta/tools-release.json", "{}"))
            : Snapshot("SL-003", Inputs, null);
        AssertMissing(snapshot, package, Main);
    }

    [Fact]
    public void PartialTrackedInputsKeepOriginalRouteAndTrackedBytes()
    {
        using var package = new Package();
        var partial = Snapshot("SL-003", Inputs, package.Declaration, (Main, "tracked\n"));
        AssertMissing(partial, package, Determinism);
        var tracked = Snapshot("SL-003", [Main], "invalid declaration", (Main, "tracked\n"));
        var file = Assert.Single(RegisteredCheckMaterials.Read(tracked, "SL-003", package.Root));
        Assert.Same(tracked.Files[RepoPath.CreateKnown(Main)], file);
        Assert.Equal("tracked\n", file.Text);
        // A different tracked member also prevents filling a partly tracked set.
        AssertMissing(Snapshot("SL-003", [Main], package.Declaration, (Guid, "tracked\n")), package, Main);
    }

    [Fact]
    public void IndexedButAbsentAnalyzerKeepsMissingLiteralFailure()
    {
        using var package = new Package();
        var snapshot = Snapshot("SL-003", Inputs, package.Declaration);
        var incomplete = RepositorySnapshot.Create(snapshot.Files,
            [new RepositoryPathInventoryEntry(Main, "100644", "missing", null, null)]);
        AssertMissing(incomplete, package, Main);
    }

    [Fact]
    public void WildcardsAndUnrelatedLiteralsDoNotSelectPackage()
    {
        using var package = new Package();
        var unrelated = Snapshot("SL-003", ["tools/Architecture/*.txt", "README.md"], "invalid declaration",
            ("README.md", "body\n"));
        Assert.Equal("README.md", Assert.Single(RegisteredCheckMaterials.Read(unrelated, "SL-003", package.Root)).Path.Value);
        AssertMissing(Snapshot("SL-003", ["tools/Architecture/Other.txt"], package.Declaration), package,
            "tools/Architecture/Other.txt");
        var selected = Snapshot("SL-003", [Main, "tools/Architecture/*.txt"], package.Declaration);
        Assert.Equal(Main, Assert.Single(RegisteredCheckMaterials.Read(selected, "SL-003", package.Root)).Path.Value);
    }

    [Theory]
    [InlineData(CliLock, false, false)]
    [InlineData(EngineLock, true, false)]
    [InlineData(Tower, true, true)]
    public void MissingUnrelatedLiteralsStillFailInRegistrationOrder(string missing, bool cli, bool engine)
    {
        using var package = new Package();
        var files = new List<(string, string)>();
        if (cli) files.Add((CliLock, "{}"));
        if (engine) files.Add((EngineLock, "{}"));
        AssertMissing(Snapshot("SL-003", [.. Inputs, CliLock, EngineLock, Tower], package.Declaration, [.. files]),
            package, missing);
        AssertMissing(Snapshot("SL-003", [missing, .. Inputs], "invalid declaration"), package, missing);
    }

    [Fact]
    public void CapacityUsesPublishedTextAndRealDirectoryInventory()
    {
        using var package = new Package();
        var text = string.Concat(Enumerable.Repeat("line\r\n", RepositoryRules.ArtifactHardLineLimit + 1));
        package.Write(Main, Encoding.UTF8.GetBytes(text));
        var files = Enumerable.Range(0, RepositoryRules.DirectoryToleranceLimit)
            .Select(index => ($"tools/Architecture/member{index}.txt", "body\n")).ToArray();
        var snapshot = Snapshot("SL-003", [Main], package.Declaration, files);
        var selected = Assert.Single(RegisteredCheckMaterials.Read(snapshot, "SL-003", package.Root));
        Assert.Equal(text, selected.Text);
        Assert.Equal(package.Bytes[Main], selected.RawBytes.ToArray());
        var finding = Assert.Single(RepositoryRules.CurrentCapacity(snapshot, package.Root));
        Assert.Equal(Main, finding.Path);
        Assert.Equal($"artifact exceeds {RepositoryRules.ArtifactHardLineLimit} lines", finding.Message);
    }

    [Fact]
    public void CapacityPreservesMaterialOrderAndProtectedDirectoryFindings()
    {
        var files = new List<(string Path, string Text)>();
        foreach (var (folder, count) in new[] { ("Full", 193), ("Old", 97), ("New", 97), ("Limit", 96), ("Quiet", 192) })
            for (var i = 0; i < count; i++) files.Add(($"{folder}/{i}.json", "data\n"));
        files.AddRange([
            ("A.cs", new string('\n', 800)), ("B.cs", new string('\n', 800) + "x"),
            ("C.cs", new string('\n', 1000)), ("D.cs", new string('\n', 1001)),
            ("excluded.yaml", new string('\n', 1001)), ("unselected.cs", new string('\n', 1001)),
            ("Library/A.MD", new string('\n', 3001)), ("Library/B.md", new string('\n', 3002)),
            ("Library/Copy.md", new string('\n', 3001)),
        ]);
        string[] inputs = ["D.cs", "B.cs", "C.cs", "A.cs", "Library/*.md", "excluded.yaml"];
        var current = Snapshot("SL-003", inputs, null, [.. files]);
        var baseline = Snapshot("SL-003", inputs, null,
            [.. files.Where(file => file.Path.StartsWith("Old/", StringComparison.Ordinal)), ("New/before.json", "")]);
        var changes = RawChangeSet.CreateWithKinds([
            ("Library/B.md", RawChangeKind.Modified), ("Library/Copy.md", RawChangeKind.Copied),
            ("Library/A.MD", RawChangeKind.Added), ("Library/gone.md", RawChangeKind.Modified),
            ("Old/0.json", RawChangeKind.Modified), ("New/before.json", RawChangeKind.Deleted),
            ("New/0.json", RawChangeKind.Added), ("Limit/0.json", RawChangeKind.Added)]);

        var artifacts = RepositoryRules.CurrentCapacity(current);
        Assert.Equal(["B.cs", "C.cs", "D.cs", "Full"], artifacts.Select(f => f.Path));
        var delta = RepositoryRules.Capacity(current, baseline, changes);
        Assert.Equal(["Library/B.md", "Library/A.MD"], delta.Take(2).Select(f => f.Path));
        Assert.Equal(4, delta.Length);
        Assert.Equal(AdmissionEffect.Observe, Assert.Single(delta, f => f.Path == "Old").Effect);
        Assert.Null(Assert.Single(delta, f => f.Path == "New").Effect);
        WithVariable("TRURETURING_CURRENT_CAPACITY", null, () =>
        {
            Assert.Equal(RepositoryRules.CurrentCapacity(current).AsEnumerable(), artifacts.AsEnumerable());
            Assert.Equal(RepositoryRules.Capacity(current, baseline, changes).AsEnumerable(), delta.AsEnumerable());
        });
    }

    [Fact]
    public void CapacityRegistrationAndMemberFailuresPrecedeMissingEvaluatorAndRecover()
    {
        using var package = new Package();
        var original = package.Bytes[Main];
        var snapshot = Snapshot("SL-003", [Main], package.Declaration);
        WithVariable("TRURETURING_CURRENT_CAPACITY", "missing", () =>
        {
            var empty = RepositorySnapshot.Create(System.Collections.Immutable.ImmutableDictionary<RepoPath, RepositoryFile>.Empty);
            Assert.Equal(new RuleFinding("Meta/ci-checks.json", "missing check material registration: Meta/ci-checks.json: SL-003"),
                Assert.Single(RepositoryRules.CurrentCapacity(empty)));
            File.Delete(package.Member(Main));
            Failure("missing, empty or non-regular published member");
            File.WriteAllText(package.Member(Main), "tampered");
            Failure("published member SHA-256 mismatch");
            package.Write(Main, original);
            Assert.Equal("missing installed current-capacity evaluator", Assert.Throws<InvalidDataException>(
                () => RepositoryRules.CurrentCapacity(snapshot, package.Root)).Message);
            Assert.Equal("missing installed delta-capacity evaluator", Assert.Throws<InvalidDataException>(
                () => RepositoryRules.Capacity(snapshot, empty, RawChangeSet.Create([]))).Message);
        });
        Assert.Empty(RepositoryRules.CurrentCapacity(snapshot, package.Root));

        void Failure(string detail) => Assert.Equal(new RuleFinding("Meta/ci-checks.json",
            $"invalid check material registration: Meta/ci-checks.json: SL-003: invalid published analyzer material: {Main}: {detail}"),
            Assert.Single(RepositoryRules.CurrentCapacity(snapshot, package.Root)));
    }

    [Fact]
    public void SelectorRejectionAndInfrastructureFailureRemainDistinctBeforeEvaluation()
    {
        using var package = new Package();
        var selector = Path.Combine(package.Root, "selector");
        var snapshot = Snapshot("SL-003", ["A.cs"], null, ("A.cs", new string('\n', 1001)));
        WithVariable("TRURETURING_CURRENT_CAPACITY", "missing", () =>
            WithVariable("TRURETURING_CHECK_MATERIALS", selector, () =>
            {
                if (OperatingSystem.IsWindows()) return;
                const string prelude = "#!/bin/sh\ncat >/dev/null\n[ \"$1/$2\" = registered-check-materials/SL-003 ] || exit 3\n";
                TestExecutable.WriteExecutable(selector, prelude + "echo rejected >&2\nexit 1\n");
                Assert.Equal(new RuleFinding("Meta/ci-checks.json",
                    "invalid check material registration: Meta/ci-checks.json: SL-003: rejected"),
                    Assert.Single(RepositoryRules.CurrentCapacity(snapshot)));
                TestExecutable.WriteExecutable(selector, prelude + "echo broken >&2\nexit 2\n");
                Assert.Equal("registered check material selector failed (2): broken",
                    Assert.Throws<InvalidOperationException>(() => RepositoryRules.CurrentCapacity(snapshot)).Message);
            }));
        Assert.Equal("artifact exceeds 1000 lines", Assert.Single(RepositoryRules.CurrentCapacity(snapshot)).Message);
    }

    [Fact]
    public void ExternalEvaluatorKeepsCountBytesAndFailureContract()
    {
        if (OperatingSystem.IsWindows()) return;
        using var package = new Package();
        var evaluator = Path.Combine(package.Root, "trureturing-admission");
        Assert.False(IssuedCapacity.Paired(evaluator));
        TestExecutable.WriteExecutable(evaluator,
            "#!/bin/sh\ncat > \"$0.$1\"\nprintf '[]'\n");
        var snapshot = Snapshot("SL-003", ["A.cs", "b.json"], null,
            ("A.cs", "a\r\nb\0c\n"), ("b.json", "ignored"), ("Library/加+.MD", "line\n"));
        var changes = RawChangeSet.CreateWithKinds([
            ("Library/加+.MD", RawChangeKind.Copied), ("gone", RawChangeKind.Deleted)]);
        WithVariable("TRURETURING_CURRENT_CAPACITY", evaluator, () =>
        {
            Assert.Empty(RepositoryRules.CurrentCapacity(snapshot));
            Assert.Empty(RepositoryRules.Capacity(snapshot, snapshot, changes));
        });
        var current = System.IO.File.ReadAllBytes(evaluator + ".current-capacity");
        var delta = System.IO.File.ReadAllBytes(evaluator + ".delta-capacity");
        using var parsed = JsonDocument.Parse(current);
        Assert.Equal(2, Assert.Single(parsed.RootElement.GetProperty("artifacts").EnumerateArray()).GetProperty("count").GetInt32());
        if (IssuedCoordinates.Enabled)
        {
            Assert.Equal(current, IssuedCapacity.CurrentRequest(snapshot, RegisteredCheckMaterials.Read(snapshot, "SL-003")));
            Assert.Equal(delta, IssuedCapacity.DeltaRequest(snapshot, snapshot, changes));
        }
        TestExecutable.WriteExecutable(evaluator, "#!/bin/sh\ncat >/dev/null\necho failure >&2\nexit 2\n");
        WithVariable("TRURETURING_CURRENT_CAPACITY", evaluator, () =>
        {
            Assert.Equal("installed current-capacity evaluation failed", Assert.Throws<InvalidDataException>(
                () => RepositoryRules.CurrentCapacity(snapshot)).Message);
            Assert.Equal("installed delta-capacity evaluation failed", Assert.Throws<InvalidDataException>(
                () => RepositoryRules.Capacity(snapshot, snapshot, changes)).Message);
        });
    }

    private static void WithVariable(string name, string? value, Action work)
    {
        var original = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, value);
            work();
        }
        finally { Environment.SetEnvironmentVariable(name, original); }
    }

    private static void AssertMissing(RepositorySnapshot snapshot, Package package, string path)
    {
        var failure = Assert.Throws<InvalidDataException>(() => RegisteredCheckMaterials.Read(snapshot, "SL-003", package.Root));
        Assert.Contains($"registered input is absent: SL-003: {path}", failure.Message);
    }

    private static RepositorySnapshot Snapshot(string id, string[] inputs, string? declaration,
        params (string Path, string Text)[] files)
    {
        var registration = JsonSerializer.Serialize(new
        {
            schema = "ci-check-input-registration-v2",
            checks = new[] { new { id, materials = inputs, material_excludes = Array.Empty<string>() } },
        });
        var entries = files.Select(file => RawRepositoryEntry.FromText(file.Path, file.Text)).ToList();
        entries.Add(RawRepositoryEntry.FromText(RegisteredCheckMaterials.ManifestPath, registration));
        if (declaration is not null) entries.Add(RawRepositoryEntry.FromText(Declaration, declaration));
        return Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(RawRepositorySnapshot.Create(entries))).Snapshot;
    }

    private sealed class Package : IDisposable
    {
        private readonly TemporaryDirectory temporary = new();
        internal Package()
        {
            Directory.CreateDirectory(Path.Combine(Root, "Scripting"));
            foreach (var path in Inputs) Write(path, Encoding.UTF8.GetBytes(path + "\r\n"));
        }

        internal string Root => temporary.Path;
        internal Dictionary<string, byte[]> Bytes { get; } = new(StringComparer.Ordinal);
        internal string Member(string path) => Path.Combine(Root, "Scripting", Path.GetFileName(path));
        internal string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(Bytes[path]));
        internal string Declaration => JsonSerializer.Serialize(new
        {
            schema = "managed-analyzer-inputs-v1",
            files = Inputs.ToDictionary(path => path, Hash, StringComparer.Ordinal),
        });

        internal void Write(string path, byte[] bytes)
        {
            File.WriteAllBytes(Member(path), bytes);
            Bytes[path] = bytes;
        }

        public void Dispose() => temporary.Dispose();
    }
}
