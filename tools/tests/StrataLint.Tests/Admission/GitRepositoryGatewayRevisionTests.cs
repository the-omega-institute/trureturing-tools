using StrataLint.Runtime;
using System.Text;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Trureturing.Truth;
using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.Scribe;
using StrataLint.TestSupport;

namespace StrataLint.Tests;

[CollectionDefinition("Repository snapshot allocation", DisableParallelization = true)]
public sealed class RepositorySnapshotAllocationCollection;

[Collection("Repository snapshot allocation")]
public sealed class GitRepositoryGatewayRevisionTests
{
    [Theory]
    [InlineData("tools/notes.txt", false, false)]
    [InlineData("tools/report-producer.py", true, false)]
    [InlineData("tools/lean-inspector/Inspector.lean", true, true)]
    public void ReleaseChangesComparePinnedArchiveMembersAcrossRevisions(string path, bool projection, bool inspector)
    {
        using var repository = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root);
        File.WriteAllText(Path.Combine(root, ".gitignore"), "/tools/\n/build/\n");
        void Write(string relativePath, string content)
        {
            var file = Path.Combine(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        Write("global.json", "{}");
        Directory.CreateDirectory(Path.Combine(root, "Blueprint"));
        Write("Meta/ReportProducers/scribe-content.json", """
            {"schema":"report-producer-scope-v2","registration":"lean-report-inputs.json","scope":"scribe-content","projects":[]}
            """);
        Write("lean-report-inputs.json", """
            {"inspector_sources":{"include":[{"pattern":"tools/lean-inspector/**/*.lean","optional":true}],"exclude":[]},
             "producer_scopes":{
                "lean-report":{"include":[{"pattern":"Meta/tools-release.json","optional":false},
                                          {"pattern":"tools/report-producer.py","optional":true}],"exclude":[]},
                "scribe-content":{"include":[],"exclude":[]}}}
            """);
        Write(EngineeringRegistrationFixture.Path, EngineeringRegistrationFixture.Manifest());
        Write("Golden/Projection/statement-projection-pilot-v1.json", """
            {"schema":"statement-projection-pilot-fixture-v1","declarations":[
             {"name":"D5.Probe.theorem","source_path":"D5/Probe.lean","kind":"theorem","type":"statement-v1(uparams=[],type=es(l0))"}]}
            """);
        Write("Golden/Projection/statement-projection-expansion-v1.json", """
            {"schema":"statement-projection-expansion-fixture-v1","declarations":[]}
            """);
        var cache = Directory.CreateDirectory(Path.Combine(root, "build", "tools-releases")).FullName;
        void Install(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using var archive = new MemoryStream();
            using (var gzip = new GZipStream(archive, CompressionLevel.SmallestSize, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            using (var source = new MemoryStream(bytes))
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, path)
                {
                    DataStream = source,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
            var payload = archive.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
            File.WriteAllBytes(Path.Combine(cache, digest + ".tar.gz"), payload);
            Write(ToolsRelease.PinPath, $$"""{"version":"v1.0.0","sha256":"{{digest}}"}""");
            Write(path, text);
        }
        Install("old");
        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "commit", "-m", "base release");
        var revision = TestGit.Run(root, "rev-parse", "HEAD").Trim();
        Install("new");
        var gateway = new GitRepositoryGateway(root);
        foreach (var selection in new[] { path, "tools", "tools/", ":(literal)tools/" })
        {
            AssertEntry(Assert.Single(gateway.ReadRevision(revision, [selection]).Entries), path, "old");
            AssertEntry(Assert.Single(gateway.ReadCurrent([selection]).Entries), path, "new");
        }
        Assert.Empty(gateway.ReadRevision(revision, [path + "/"]).Entries);
        Assert.Empty(gateway.ReadCurrent([path + "/"]).Entries);
        Assert.Contains(gateway.ReadChanges(revision).Paths, item => item.Value == path);
        var manifest = Path.Combine(cache, "changed-paths");
        File.WriteAllText(manifest, ToolsRelease.PinPath + "\0");
        var prepared = gateway.Prepare(revision);
        Assert.True(prepared.Changes.ContainsPath(ToolsRelease.PinPath));
        Assert.Equal(path, Assert.Single(ScopedAdmissionReports.ChangedPaths(root, manifest, prepared).Paths).Value);
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(root, manifest, null));

        string Plan(string changed, params string[] baseArguments)
        {
            File.WriteAllText(manifest, changed + "\0");
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = ScribeCli.Run(["lean-inputs", "--affected", "--paths-from", manifest, .. baseArguments], root, output, error);
            Assert.True(exit == 0, error.ToString());
            return output.ToString();
        }
        var pinPlan = Plan(ToolsRelease.PinPath, "--base", revision);
        Assert.Equal(Plan(path), pinPlan);
        using var plan = JsonDocument.Parse(pinPlan);
        Assert.Equal(projection ? new[] { "D5.Probe" } : [],
            plan.RootElement.GetProperty("targets").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(inspector ? new[] { "Inspector" } : [],
            plan.RootElement.GetProperty("programs").EnumerateArray().Select(value => value.GetString()));
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(root, manifest, prepared));
        File.WriteAllText(manifest, "");
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(root, manifest, prepared));
        File.WriteAllText(Path.Combine(root, path), "modified");
        Assert.Throws<InvalidDataException>(() => gateway.ReadCurrent([path]));
        var currentPin = File.ReadAllBytes(Path.Combine(root, ToolsRelease.PinPath));
        var currentDigest = ToolsRelease.ReadDigest(currentPin);
        File.WriteAllText(Path.Combine(cache, currentDigest + ".tar.gz"), "tampered after cache fill");
        Assert.Contains("digest mismatch", Assert.Throws<InvalidDataException>(
            () => ToolsRelease.Current(root)).Message);
        AssertEntry(Assert.Single(gateway.ReadRevision(revision, [path]).Entries), path, "old");
    }

    [Fact]
    public void RetiredSourceBaselineRetainsGitPolicyAndComparesTheCompleteChangeManifest()
    {
        using var repository = new TemporaryDirectory();
        using var input = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root);
        Directory.CreateDirectory(Path.Combine(root, "Meta"));
        File.WriteAllText(Path.Combine(root, ToolsRelease.PinPath), """{"sha256":"unused"}""");
        const string policy = "historical FILEMAP fragment\n";
        File.WriteAllText(Path.Combine(root, "Meta/FILEMAP.src.toml"), policy);
        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "commit", "-qm", "protected base");
        var revision = TestGit.Run(root, "rev-parse", "HEAD").Trim();
        string[] removed = ["tools/first.cs", "tools/run.sh"];
        var changes = RawChangeSet.CreateWithKinds(
            removed.Append(ToolsRelease.PinPath).Select(path => (path, RawChangeKind.Deleted)));
        var prepared = new PreparedRepository(revision, changes, [.. removed]);
        var baseline = new GitRepositoryGateway(root).ReadSourceBaseline(prepared);
        AssertEntry(Assert.Single(baseline.Entries, e => e.Path == "Meta/FILEMAP.src.toml"), "Meta/FILEMAP.src.toml", policy);
        foreach (var path in removed)
        {
            var entry = Assert.Single(baseline.Entries, e => e.Path == path);
            Assert.False(entry.ContentWasRead);
            Assert.Empty(entry.Bytes);
        }
        var manifest = Path.Combine(input.Path, "changed");
        File.WriteAllText(manifest, ToolsRelease.PinPath + "\0");
        var semantic = ScopedAdmissionReports.ChangedPaths(root, manifest, prepared);
        Assert.Equal(removed, semantic.Paths.Select(path => path.Value).Order(StringComparer.Ordinal));
        File.WriteAllText(manifest, ToolsRelease.PinPath + "\0extra.txt\0");
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(root, manifest, prepared));
        File.WriteAllText(manifest, "");
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(root, manifest, prepared));
    }

    [Theory]
    [InlineData("retirement")]
    [InlineData("generated workspace")]
    [InlineData("empty tools directory")]
    [InlineData("corrupt archive")]
    [InlineData("unsupported history")]
    [InlineData("indexed absent pin")]
    [InlineData("concurrent change")]
    [InlineData("live tools")]
    [InlineData("indexed absent tool")]
    [InlineData("ignored legacy marker")]
    [InlineData("tools file obstruction")]
    [InlineData("ignored tools directory link")]
    [InlineData("ignored nested link")]
    [InlineData("late indexed absent tool")]
    [InlineData("late legacy marker")]
    [InlineData("pin and registration")]
    [InlineData("pin and other registration")]
    [InlineData("pin and edited policy")]
    [InlineData("pin registration and third path")]
    [InlineData("pin and late FILEMAP edit")]
    [InlineData("unavailable Reg body")]
    public void ProtectedDeltaUsesHistoricalInputsOnlyForCleanRetirement(string scenario)
    {
        using var repository = new TemporaryDirectory();
        using var input = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root);
        const string source = "tools/lean-inspector-interface/LeanInformationAuditInterface/Contract/Core.lean";
        const string project = "tools/Fixture.csproj";
        const string other = "tools/old.txt";
        const string body = "import Lean\n";
        const string projectText = "<Project />\n";
        var members = new Dictionary<string, string> { [source] = body, [project] = projectText, [other] = "old body\n" };
        string Write(string path, string text)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
            return file;
        }

        using var archive = new MemoryStream();
        using (var gzip = new GZipStream(archive, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        foreach (var (path, text) in members)
        {
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text));
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, path) { DataStream = bytes });
        }
        var payload = archive.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var pin = Write(ToolsRelease.PinPath, JsonSerializer.Serialize(new { sha256 = digest }));
        var ignoredTools = scenario is "generated workspace" or "ignored legacy marker" or "late legacy marker"
            or "ignored tools directory link" or "ignored nested link";
        Write(".gitignore", ignoredTools ? "/build/\n/tools\n" : "/build/\n");
        var cache = Directory.CreateDirectory(Path.Combine(root, "build", "tools-releases")).FullName;
        var archivePath = Path.Combine(cache, digest + ".tar.gz");
        Write("Reg/lakefile.toml", """
            [[lean_lib]]
            name = "Reg"
            srcDir = ".."
            """);
        Write("Reg.lean", "import LeanInformationAuditInterface.Contract.Core\n");
        var registration = EngineeringRegistrationFixture.Manifest(new EngineeringProjectFixture(
            project, "Fixture", "production", ["tools/**/*.cs"], OwnedTestAssembly: "Fixture.Tests"));
        Write(EngineeringRegistrationFixture.Path, registration);
        Write("Meta/FILEMAP.fragment.toml", "original Git fragment\n");
        const string lockRow = "  { pattern = 'Meta/tools-release.json' },\n";
        const string otherRow = "  { pattern = 'Reg.lean' },\n";
        var manifest = "schema_version = 6\nfiles = [\n" + lockRow + otherRow + "]\n";
        if (scenario.StartsWith("pin ", StringComparison.Ordinal)) Write(AdmissionPlanePolicy.FileMapPath, manifest);

        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "commit", "-qm", "protected base");
        var revision = TestGit.Run(root, "rev-parse", "HEAD").Trim();
        File.Delete(pin);
        if (scenario.StartsWith("pin ", StringComparison.Ordinal))
        {
            var removed = scenario == "pin and other registration" ? otherRow : lockRow;
            var candidate = manifest.Replace(removed, "", StringComparison.Ordinal);
            if (scenario == "pin and edited policy") candidate = "# additional change\n" + candidate;
            Write(AdmissionPlanePolicy.FileMapPath, candidate);
            if (scenario == "pin registration and third path") Write("additional.txt", "independent change\n");
        }
        if (scenario != "indexed absent pin")
        {
            TestGit.Run(root, "add", "-u");
            TestGit.Run(root, "commit", "-qm", "retire tools pin");
        }
        if (scenario == "indexed absent tool")
        {
            Write("tools/missing.txt", "candidate addition\n");
            TestGit.Run(root, "add", "tools/missing.txt");
            Directory.Delete(Path.Combine(root, "tools"), recursive: true);
        }
        if (scenario == "concurrent change") Write("extra", "a second delta path\n");
        if (scenario == "live tools") Write(other, "still live\n");
        if (scenario == "generated workspace")
        {
            Write(source, body);
            Write("tools/StrataLint.Engine/Admission/Admission.cs", "runtime source\n");
        }
        if (scenario == "empty tools directory") Directory.CreateDirectory(Path.Combine(root, "tools"));
        if (scenario == "ignored legacy marker") Write("tools/.release-sha256", digest + "\n");
        if (scenario == "tools file obstruction") Write("tools", "obstruction\n");
        if (scenario == "ignored tools directory link")
            Directory.CreateSymbolicLink(Path.Combine(root, "tools"), input.Path);
        if (scenario == "ignored nested link")
        {
            var target = Write(source, body);
            File.CreateSymbolicLink(Path.Combine(root, "tools", "dangling"), target + ".missing");
        }

        var selector = Path.Combine(input.Path, "trureturing-admission");
        File.WriteAllText(selector, "");
        var projects = new Dictionary<string, string>
        {
            [project] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(projectText))),
        };
        var mock = new HistoricalInputsRunner(request =>
        {
            Assert.Equal(digest, request.GetProperty("digest").GetString());
            var count = request.GetProperty("change_count").GetInt32();
            var registrationRemoved = request.TryGetProperty("registration_removed", out var removed) && removed.GetBoolean();
            Assert.Equal(scenario is "pin and registration" or "pin and late FILEMAP edit", registrationRemoved);
            var clean = (count == 1 || count == 2 && registrationRemoved)
                && request.GetProperty("pin_deleted").GetBoolean()
                && !request.GetProperty("candidate_has_release_paths").GetBoolean();
            if (clean && scenario == "pin and late FILEMAP edit") Write(AdmissionPlanePolicy.FileMapPath, manifest);
            if (clean && scenario == "late legacy marker") Write("tools/.release-sha256", digest + "\n");
            if (clean && scenario == "late indexed absent tool")
            {
                var added = Write(other, "late indexed input\n");
                TestGit.Run(root, "add", other);
                File.Delete(added);
            }
            return !clean || scenario == "unsupported history" ? "null" : JsonSerializer.Serialize(new
            {
                paths = members.Keys,
                projects,
                sources = scenario == "unavailable Reg body" ? new Dictionary<string, string>()
                    : new Dictionary<string, string> { [source] = body },
            });
        });

        var gateway = new GitRepositoryGateway(root, mock, "git", TimeSpan.FromSeconds(120), selector);
        if (scenario is "corrupt archive" or "indexed absent pin")
        {
            File.WriteAllBytes(archivePath, payload);
            AssertEntry(Assert.Single(gateway.ReadRevision(revision, [source]).Entries), source, body);
            if (scenario == "corrupt archive") File.WriteAllText(archivePath, "damaged");
            else File.Delete(archivePath);
        }
        var current = AdmissionRepositoryInputs.ReadCurrent(gateway);
        if (scenario is not ("retirement" or "generated workspace" or "empty tools directory" or "pin and registration"))
        {
            var error = Record.Exception(() => gateway.PrepareDelta(revision, current));
            if (scenario == "corrupt archive")
            {
                Assert.Contains("tools release digest mismatch", Assert.IsType<InvalidDataException>(error).Message,
                    StringComparison.Ordinal);
                Assert.Equal(0, mock.Calls);
            }
            else
            {
                Assert.Contains(digest + ".tar.gz", Assert.IsAssignableFrom<IOException>(error).Message,
                    StringComparison.Ordinal);
                Assert.Equal(1, mock.Calls);
            }
            return;
        }

        var projected = gateway.PrepareDelta(revision, current);
        Assert.Equal(digest, projected.RetiredArchive);
        var projectedBase = Assert.IsType<ProtectedDeltaBaseline>(projected.DeltaBaseline);
        if (scenario == "pin and registration")
        {
            AssertEntry(Assert.Single(projectedBase.Snapshot.Entries, entry => entry.Path == AdmissionPlanePolicy.FileMapPath),
                AdmissionPlanePolicy.FileMapPath, manifest);
            Assert.True(projected.Changes.ContainsPath(AdmissionPlanePolicy.FileMapPath));
        }
        Assert.Equal(1, mock.Calls);
        AssertEntry(Assert.Single(projectedBase.Snapshot.Entries, entry => entry.Path == source), source, body);
        Assert.False(Assert.Single(projectedBase.Snapshot.Entries, entry => entry.Path == other).ContentWasRead);
        AssertEntry(Assert.Single(projectedBase.Snapshot.Entries, entry => entry.Path == "Meta/FILEMAP.fragment.toml"),
            "Meta/FILEMAP.fragment.toml", "original Git fragment\n");

        File.WriteAllBytes(archivePath, payload);
        var historical = gateway.PrepareDelta(revision, current);
        Assert.Equal(digest, historical.RetiredArchive);
        Assert.Null(historical.DeltaBaseline);
        Assert.Equal(1, mock.Calls);
        Assert.Equal(historical.Changes.Entries.AsEnumerable(), projected.Changes.Entries.AsEnumerable());
        var fullRaw = AdmissionRepositoryInputs.ReadBaseline(gateway, revision);
        Assert.Equal(fullRaw.Entries.Select(entry => entry.Path), projectedBase.Snapshot.Entries.Select(entry => entry.Path));

        static RepositorySnapshot DecodeSnapshot(RawRepositorySnapshot raw) =>
            Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
        var archiveBase = DecodeSnapshot(fullRaw);
        var projectedSnapshot = DecodeSnapshot(projectedBase.Snapshot);
        var topologyCandidate = DecodeSnapshot(RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText(EngineeringRegistrationFixture.Path, registration),
            RawRepositoryEntry.FromText(project, projectText),
        ]));
        var originalTopology = RepositoryRules.EvaluateSnapshots(archiveBase, topologyCandidate);
        var projectedTopology = RepositoryRules.EvaluateSnapshots(projectedSnapshot, topologyCandidate, projectedBase.Projects);
        Assert.NotEmpty(originalTopology.BaseDebt);
        Assert.True(originalTopology.IsAccepted);
        Assert.Equal(originalTopology.Message, projectedTopology.Message);
        Assert.Equal(originalTopology.BaseDebt.AsEnumerable(), projectedTopology.BaseDebt.AsEnumerable());
        var altered = new Dictionary<string, string> { [project] = new string('0', 64) };
        var alteredTopology = RepositoryRules.EvaluateSnapshots(projectedSnapshot, topologyCandidate, altered);
        Assert.False(alteredTopology.IsAccepted);
        Assert.True(alteredTopology.RequiresStrictReduction);
    }

    private sealed class HistoricalInputsRunner(Func<JsonElement, string> resolve) : IGitProcessRunner
    {
        private readonly ProductionGitProcessRunner git = new();
        internal int Calls { get; private set; }

        public ProcessOutput Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            if (!arguments.SequenceEqual(["protected-delta-inputs"]))
                return git.Run(fileName, arguments, workingDirectory, timeout, maximumOutputBytes, standardInput);
            Calls++;
            using var request = JsonDocument.Parse(standardInput);
            return new(0, Encoding.UTF8.GetBytes(resolve(request.RootElement)), []);
        }
    }

    [Fact]
    public void CurrentProjectionSeparatesIndexModeAndAbsentPathsFromObservedBodies()
    {
        using var repository = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root);
        var removed = Path.Combine(root, "b.txt");
        File.WriteAllText(Path.Combine(root, "a.bin"), "indexed");
        File.WriteAllText(removed, "removed");
        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "update-index", "--chmod=+x", "a.bin");
        File.WriteAllBytes(Path.Combine(root, "a.bin"), [0, 255]);
        File.Delete(removed);
        var empty = Path.Combine(root, "c.sh");
        File.WriteAllBytes(empty, []);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(empty, File.GetUnixFileMode(empty) | UnixFileMode.UserExecute);

        var gateway = new GitRepositoryGateway(root);
        var hashes = new List<(string Path, byte[] Hash)>();
        RawRepositorySnapshot Project() => gateway.ReadCurrentProjection(static path => path == "c.sh",
            (path, hash) => hashes.Add((path, hash.ToArray())));
        var read = Project();
        Assert.Equal(new RepositoryPathInventoryEntry[]
        {
            new("a.bin", "100755", "regular", "100644", null),
            new("b.txt", "100644", "absent", null, null),
            new("c.sh", null, "regular", OperatingSystem.IsWindows() ? "100644" : "100755", null),
        }, read.PathInventory.ToArray());
        Assert.Equal(new[] { ("a.bin", false), ("c.sh", true) },
            read.Entries.Select(entry => (entry.Path, entry.ContentWasRead)));
        Assert.All(read.Entries, entry => Assert.Empty(entry.Bytes));
        Assert.Equal(["a.bin", "c.sh"], hashes.Select(item => item.Path));
        Assert.Equal(SHA256.HashData(new byte[] { 0, 255 }), hashes[0].Hash);
        Assert.Equal(SHA256.HashData(Array.Empty<byte>()), hashes[1].Hash);

        hashes.Clear();
        Directory.CreateDirectory(removed);
        var error = Assert.Throws<InvalidOperationException>(() => Project());
        Assert.Equal("non-regular repository entry b.txt is a directory", error.Message);
        Assert.Equal("a.bin", Assert.Single(hashes).Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public void ProjectionRetainsLinkButNotRegularAliasOfItsBlob(string? objectFormat)
    {
        using var repository = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root, objectFormat);
        TestGit.Run(root, "config", "core.symlinks", "true");
        RepositorySymlinkTests.Declare(root, ("link", "target.txt", "file"));
        File.WriteAllText(Path.Combine(root, "target.txt"), "payload");
        File.WriteAllText(Path.Combine(root, "alias.txt"), "target.txt");
        File.CreateSymbolicLink(Path.Combine(root, "link"), "target.txt");
        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "commit", "-qm", "shared link blob");

        var gateway = new GitRepositoryGateway(root);
        var hashes = new Dictionary<string, byte[]>();
        void Observe(string path, ReadOnlyMemory<byte> hash) => hashes.Add(path, hash.ToArray());
        var read = objectFormat is null
            ? gateway.ReadCurrentProjection(static _ => false, Observe)
            : gateway.ReadRevisionProjection("HEAD", static _ => false, Observe);
        var entries = read.Entries.ToDictionary(entry => entry.Path);
        Assert.Equal(new RepositoryPathInventoryEntry("link", "120000", "symlink", "120000", "target.txt"),
            Assert.Single(read.PathInventory, item => item.Path == "link"));
        AssertEntry(entries["link"], "link", "target.txt");
        Assert.True(entries["link"].ContentWasRead);
        Assert.True(entries["Meta/FILEMAP.toml"].ContentWasRead);
        Assert.False(entries["alias.txt"].ContentWasRead);
        Assert.Empty(entries["alias.txt"].Bytes);
        Assert.Equal(SHA256.HashData("target.txt"u8), hashes["link"]);
        Assert.Equal(hashes["link"], hashes["alias.txt"]);
        Assert.Equal(SHA256.HashData("payload"u8), hashes["target.txt"]);
        var identity = objectFormat is null ? null
            : $"git-{objectFormat}:" + TestGit.Run(root, "rev-parse", "HEAD:link").Trim();
        Assert.Equal(identity, entries["link"].GitBlobOid);
        Assert.Equal(identity, entries["alias.txt"].GitBlobOid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedObjectsPreservePerPathRetentionAndReadEachOidOnce(bool hashing)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        foreach (var name in new[] { "first.txt", "last.txt" })
            File.WriteAllText(Path.Combine(repository.Path, name), "shared\n");
        File.WriteAllText(Path.Combine(repository.Path, "hidden.bin"), "other\n");
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "shared object fixture");
        var shared = TestGit.Run(repository.Path, "rev-parse", "HEAD:last.txt").Trim();
        var other = TestGit.Run(repository.Path, "rev-parse", "HEAD:hidden.bin").Trim();
        var runner = new CountingBlobGitProcessRunner();
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");
        var hashes = new Dictionary<string, byte[]>();
        void Observe(string path, ReadOnlyMemory<byte> hash) => hashes.Add(path, hash.ToArray());
        var read = gateway.ReadRevisionProjection("HEAD", static path => path == "last.txt", hashing ? Observe : null);
        Assert.Equal(hashing ? new[] { shared, other } : [shared], runner.BlobsRead);
        var first = Assert.Single(read.Entries, entry => entry.Path == "first.txt");
        Assert.False(first.ContentWasRead);
        Assert.Empty(first.Bytes);
        AssertEntry(Assert.Single(read.Entries, entry => entry.Path == "last.txt"), "last.txt", "shared\n");
        if (hashing)
        {
            Assert.Equal(3, hashes.Count);
            Assert.Equal(SHA256.HashData("shared\n"u8), hashes["first.txt"]);
            Assert.Equal(hashes["first.txt"], hashes["last.txt"]);
        }
        else Assert.Empty(hashes);
        runner.BlobsRead.Clear();
        var selected = gateway.ReadRevision("HEAD", [":(glob)*.txt", ":(literal)first.txt"]);
        Assert.Equal(["first.txt", "last.txt"], selected.Entries.Select(entry => entry.Path));
        Assert.Equal([shared], runner.BlobsRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectionKeepsAllPathsButReadsOnlySelectedBodies(bool historical)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(Path.Combine(repository.Path, "selected.txt"), "selected\n");
        File.WriteAllBytes(Path.Combine(repository.Path, "unrelated.bin"), new byte[2 * 1024 * 1024]);
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "projection fixture");
        var gateway = new GitRepositoryGateway(repository.Path);
        var revision = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        var runner = new CountingBlobGitProcessRunner();
        var recordingGateway = new GitRepositoryGateway(repository.Path, runner, "git");
        var snapshot = historical
            ? recordingGateway.ReadRevisionProjection(revision, static path => path == "selected.txt")
            : gateway.ReadCurrentProjection(static path => path == "selected.txt");

        Assert.Equal(["selected.txt", "unrelated.bin"], snapshot.Entries.Select(static entry => entry.Path).Order(StringComparer.Ordinal));
        AssertEntry(Assert.Single(snapshot.Entries, static entry => entry.Path == "selected.txt"), "selected.txt", "selected\n");
        Assert.Empty(Assert.Single(snapshot.Entries, static entry => entry.Path == "unrelated.bin").Bytes);
        Assert.False(Assert.Single(snapshot.Entries, static entry => entry.Path == "unrelated.bin").ContentWasRead);
        Assert.True(Assert.Single(snapshot.Entries, static entry => entry.Path == "selected.txt").ContentWasRead);
        if (historical)
        {
            Assert.Equal([TestGit.Run(repository.Path, "rev-parse", revision + ":selected.txt").Trim()], runner.BlobsRead);
            Assert.True(runner.BlobOutputBytes < 128);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectionHashesOriginalBytesWithoutRetainingUnselectedBodies(bool historical)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        var files = new Dictionary<string, byte[]>
        {
            ["selected.txt"] = Encoding.UTF8.GetBytes("selected\n"),
            ["empty.bin"] = [],
            ["duplicate.txt"] = Encoding.UTF8.GetBytes("selected\n"),
            ["unrelated.bin"] = Enumerable.Repeat((byte)255, 1024 * 1024).ToArray(),
            ["\U00010000.txt"] = [0, 128, 255],
            ["\uE000.txt"] = [10],
        };
        foreach (var (path, body) in files) File.WriteAllBytes(Path.Combine(repository.Path, path), body);
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "hash projection fixture");
        var revision = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        var gateway = new GitRepositoryGateway(repository.Path);
        var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Observe(string path, ReadOnlyMemory<byte> hash) => hashes.Add(path, hash.ToArray());
        var snapshot = historical
            ? gateway.ReadRevisionProjection(revision, static path => path == "selected.txt", Observe)
            : gateway.ReadCurrentProjection(static path => path == "selected.txt", Observe);

        Assert.Equal(files.Count, hashes.Count);
        foreach (var (path, body) in files) Assert.Equal(SHA256.HashData(body), hashes[path]);
        Assert.All(snapshot.Entries.Where(static entry => entry.Path != "selected.txt"), static entry => Assert.Empty(entry.Bytes));
        var old = TruthGraphSnapshotIdentity.Compute(files.Select(pair => new SnapshotDigestEntry(pair.Key, pair.Value, false)));
        var streamed = TruthGraphSnapshotIdentity.ComputeContentHashes(hashes.Select(pair => new SnapshotContentHashEntry(pair.Key, pair.Value, false)));
        Assert.Equal(old, streamed);
    }

    [Fact]
    public void PrehashedSnapshotIdentityMatchesOriginalFramingAndProjectionMarker()
    {
        var files = new[]
        {
            new SnapshotDigestEntry("\uE000", new byte[] { 0, 255 }, false),
            new SnapshotDigestEntry("generated", new byte[] { 123 }, true),
            new SnapshotDigestEntry("\U00010000", ReadOnlyMemory<byte>.Empty, false),
        };
        var hashes = files.Select(file => new SnapshotContentHashEntry(file.Path, SHA256.HashData(file.Content.Span), file.IsGeneratedProjection)).ToArray();
        Assert.Equal("sha256:d79bdde819e6ca1be2d2431fb5266f05b71c598f76aad7185c1aeda4b8409dc1", TruthGraphSnapshotIdentity.Compute(files));
        Assert.Equal(TruthGraphSnapshotIdentity.Compute(files), TruthGraphSnapshotIdentity.ComputeContentHashes(hashes));
        hashes[1] = hashes[1] with { ContentHash = new byte[32] };
        Assert.Equal(TruthGraphSnapshotIdentity.Compute(files), TruthGraphSnapshotIdentity.ComputeContentHashes(hashes));
        hashes[0] = hashes[0] with { ContentHash = new byte[32] };
        Assert.NotEqual(TruthGraphSnapshotIdentity.Compute(files), TruthGraphSnapshotIdentity.ComputeContentHashes(hashes));
        Assert.NotEqual(TruthGraphSnapshotIdentity.Compute(files), TruthGraphSnapshotIdentity.ComputeContentHashes(hashes.Take(2)));
        Assert.NotEqual(TruthGraphSnapshotIdentity.Compute(files), TruthGraphSnapshotIdentity.ComputeContentHashes(hashes.Select(file => file with { Path = file.Path + "/renamed" })));
        Assert.Throws<ArgumentException>(() => TruthGraphSnapshotIdentity.ComputeContentHashes(
            [new SnapshotContentHashEntry("invalid", new byte[31], false)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamingHashAllocationDoesNotGrowWithAnUnselectedBody(bool historical)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        var payload = Enumerable.Repeat((byte)'x', 16 * 1024 * 1024).ToArray();
        File.WriteAllBytes(Path.Combine(repository.Path, "large.txt"), payload);
        File.WriteAllText(Path.Combine(repository.Path, "selected.txt"), "selected\n");
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "allocation fixture");
        var gateway = new GitRepositoryGateway(repository.Path);
        _ = gateway.ReadRevisionProjection("HEAD", static path => path == "selected.txt");
        ReadOnlyMemory<byte> observed = default;
        void Observe(string path, ReadOnlyMemory<byte> hash) { if (path == "large.txt") observed = hash; }
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var snapshot = historical
            ? gateway.ReadRevisionProjection("HEAD", static path => path == "selected.txt", Observe)
            : gateway.ReadCurrentProjection(static path => path == "selected.txt", Observe);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(SHA256.HashData(payload), observed.ToArray());
        Assert.Empty(Assert.Single(snapshot.Entries, static entry => entry.Path == "large.txt").Bytes);
        Assert.True(allocated < payload.Length / 2, $"Hashing an unselected {payload.Length}-byte body allocated {allocated} bytes.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectionFallbackCannotHashAnUnreadPlaceholder(bool historical)
    {
        var raw = RawRepositorySnapshot.Create([new RawRepositoryEntry("unread.txt", [], ContentWasRead: false)]);
        IRepositoryGateway gateway = new FakeRepositoryGateway(RawChangeSet.Create([]), raw, raw);
        Assert.Throws<InvalidOperationException>(() => historical
            ? gateway.ReadRevisionProjection("fixture", static _ => false, static (_, _) => { })
            : gateway.ReadCurrentProjection(static _ => false, static (_, _) => { }));
    }

    [Theory]
    [InlineData("wrong-oid")]
    [InlineData("wrong-type")]
    [InlineData("wrong-size")]
    [InlineData("short-body")]
    [InlineData("missing-newline")]
    [InlineData("trailing-data")]
    [InlineData("oversized-header")]
    [InlineData("signed-size")]
    [InlineData("overflow")]
    [InlineData("extra-field")]
    [InlineData("truncated-header")]
    [InlineData("no-newline")]
    public void BothRevisionReadersRejectMalformedBatchFrames(string failure)
    {
        using var repository = new TemporaryDirectory();
        var gateway = new GitRepositoryGateway(repository.Path, new MalformedBatchRunner(failure), "git");
        Assert.Throws<GitInfrastructureException>(() => gateway.ReadRevisionProjection("fixture", static _ => false, static (_, _) => { }));
        Assert.Throws<GitInfrastructureException>(() => gateway.ReadRevision("fixture"));
        Assert.Throws<InvalidOperationException>(() => gateway.ReadRevision("fixture", ["payload.txt"]));
    }

    private sealed class MalformedBatchRunner(string failure) : IGitProcessRunner
    {
        public ProcessOutput Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            if (arguments[0] == "ls-tree")
                return new(0, Encoding.UTF8.GetBytes($"100644 blob {FirstOid} 3\tpayload.txt\0"), []);
            var header = failure switch
            {
                "wrong-oid" => SecondOid + " blob 3\n",
                "wrong-type" => FirstOid + " tree 3\n",
                "wrong-size" => FirstOid + " blob 4\n",
                "oversized-header" => new string('x', 257) + "\n",
                "signed-size" => FirstOid + " blob +3\n",
                "overflow" => FirstOid + " blob 9223372036854775808\n",
                "extra-field" => FirstOid + " blob 3 extra\n",
                "truncated-header" => FirstOid + " blob ",
                _ => FirstOid + " blob 3\n",
            };
            var body = failure switch
            {
                "short-body" => "x",
                "truncated-header" => "",
                "no-newline" => "xyz",
                "missing-newline" => "xyz!",
                "trailing-data" => "xyz\nextra",
                _ => "xyz\n",
            };
            return new(0, Encoding.UTF8.GetBytes(header + body), []);
        }
    }

    [Fact]
    public void CurrentSnapshotOwnsOnePayloadBufferAndSurvivesDiskReplacement()
    {
        using var repository = new TemporaryDirectory();
        TestGit.Run(repository.Path, "init");
        var path = Path.Combine(repository.Path, "payload.txt");
        File.WriteAllText(path, "warm reader\n");
        _ = GitRepositorySnapshotReader.ReadCurrent(repository.Path);
        var payload = Enumerable.Repeat((byte)'x', 4 * 1024 * 1024).ToArray();
        File.WriteAllBytes(path, payload);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = GitRepositorySnapshotReader.ReadCurrent(repository.Path);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        File.WriteAllText(path, "replacement\n");
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal("payload.txt", entry.Path);
        Assert.Equal(payload, entry.Bytes.ToArray());
        Assert.True(allocated < payload.Length + payload.Length / 2,
            $"Reading one {payload.Length}-byte file allocated {allocated} bytes.");
    }

    [Fact]
    public void CurrentSnapshotVisitsEveryPathInOrderAcrossProbeWindows()
    {
        using var repository = new TemporaryDirectory();
        TestGit.Run(repository.Path, "init");
        var count = GitRepositorySnapshotReader.ProbeWindowPaths + GitRepositorySnapshotReader.ParallelProbeThreshold + 3;
        var expected = Enumerable.Range(0, count).Select(index => $"d{index % 7}/f{index:D5}.txt")
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var path in expected)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repository.Path, path))!);
            File.WriteAllText(Path.Combine(repository.Path, path), path + "\n");
        }

        var visited = new List<string>();
        var inventory = GitRepositorySnapshotReader.VisitCurrent(repository.Path, entry =>
        {
            Assert.Equal(entry.Path + "\n", Encoding.UTF8.GetString(entry.Bytes.AsSpan()));
            visited.Add(entry.Path);
        });

        Assert.Equal(expected, visited);
        Assert.Equal(expected, inventory.Select(row => row.Path));
        Assert.Equal(expected, GitRepositorySnapshotReader.ReadCurrent(repository.Path).Entries.Select(entry => entry.Path));
    }

    [SkippableFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void CurrentSnapshotRaisesTheFirstUnreadablePathInPathOrder()
    {
        using var repository = new TemporaryDirectory();
        TestGit.Run(repository.Path, "init");
        var count = GitRepositorySnapshotReader.ParallelProbeThreshold * 3;
        for (var index = 0; index < count; index++)
            File.WriteAllText(Path.Combine(repository.Path, $"f{index:D4}.txt"), "readable\n");
        var first = Path.Combine(repository.Path, $"f{count / 4:D4}.txt");
        var later = Path.Combine(repository.Path, $"f{count - 2:D4}.txt");
        try
        {
            File.SetUnixFileMode(later, UnixFileMode.None);
            File.SetUnixFileMode(first, UnixFileMode.None);
            var unreadable = true;
            try { _ = File.ReadAllBytes(first); unreadable = false; }
            catch (UnauthorizedAccessException) { }
            Skip.IfNot(unreadable, "The test process can read files without permission bits.");

            var failure = Assert.Throws<UnauthorizedAccessException>(() => GitRepositorySnapshotReader.ReadCurrent(repository.Path));
            Assert.Contains(Path.GetFileName(first), failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(later, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private const string FirstOid = "1111111111111111111111111111111111111111";
    private const string SecondOid = "2222222222222222222222222222222222222222";

    // Exercise both parsers with the same Git byte streams, including the
    // projection without a checkout (the pin must be retained but not opened).
    private sealed class ProjectionFixture(string tree, string batch)
    {
        internal List<string> Trace { get; } = [];
        internal string? Fail { get; set; }

        private StreamedProcessOutput<T> Read<T>(IReadOnlyList<string> args, int limit,
            ReadOnlyMemory<byte> input, Func<Stream, CancellationToken, Task<T>> parse)
        {
            Assert.Equal(GitRepositoryGateway.DefaultGitOutputBytes, limit);
            var list = args[0] == "ls-tree";
            Assert.Equal(list ? new[] { "ls-tree", "-r", "-l", "-z", "base" } : ["cat-file", "--batch"], args);
            if (list) Assert.True(input.IsEmpty);
            Trace.Add(list ? "tree" : "batch " + Encoding.UTF8.GetString(input.Span));
            if (Fail == args[0]) return new(128, default!, Encoding.UTF8.GetBytes($" {Fail} failed\n"));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(list ? tree : batch));
            return new(0, parse(stream, CancellationToken.None).GetAwaiter().GetResult(), []);
        }

        internal RawRepositorySnapshot Project(Func<string, bool> select,
            Action<string, ReadOnlyMemory<byte>>? observe = null) =>
            GitRepositorySnapshotReader.ReadRevisionProjection("base", Read, Read, path =>
            {
                Trace.Add("select " + path);
                return select(path);
            }, observe);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProtectedProjectionKeepsObjectAndPathOrdersIndependent(bool hashing)
    {
        var wide = new string('b', 64);
        var probe = new ProjectionFixture(
            $"100755 blob {wide} 1\t\uE000\0" +
            $"100644 blob {SecondOid} 1\t\U00010000\0" +
            $"100644 blob {FirstOid} 1\tMeta/tools-release.json\0" +
            $"100644 blob {FirstOid} 1\tMeta/FILEMAP.docs.toml\0" +
            $"100644 blob {wide} 1\tA\0",
            $"{wide} blob 1\nb\n{FirstOid} blob 1\np\n" + (hashing ? $"{SecondOid} blob 1\nx\n" : ""));
        var paths = new[] { "A", "Meta/FILEMAP.docs.toml", "Meta/tools-release.json", "\U00010000", "\uE000" };
        var hashes = new List<byte[]>();
        void Observe(string path, ReadOnlyMemory<byte> hash)
        {
            probe.Trace.Add("observe " + path);
            hashes.Add(hash.ToArray());
        }
        var snapshot = probe.Project(path => path == "\uE000", hashing ? Observe : null);
        var expected = new List<string> { "tree", "select A", "select Meta/FILEMAP.docs.toml",
            "select \U00010000", "select \uE000", $"batch {wide}\n{FirstOid}\n" + (hashing ? $"{SecondOid}\n" : "") };
        if (hashing) expected.AddRange(paths.Select(path => "observe " + path));
        Assert.Equal(expected, probe.Trace);
        Assert.Equal(paths, snapshot.Entries.Select(entry => entry.Path));
        Assert.Equal(new[] { false, true, true, false, true }, snapshot.Entries.Select(entry => entry.ContentWasRead));
        Assert.Equal(new[] { "", "p", "p", "", "b" }, snapshot.Entries.Select(entry => Encoding.UTF8.GetString(entry.Bytes.AsSpan())));
        Assert.Equal(new[] { "git-sha256:" + wide, "git-sha1:" + FirstOid, "git-sha1:" + FirstOid,
            "git-sha1:" + SecondOid, "git-sha256:" + wide }, snapshot.Entries.Select(entry => entry.GitBlobOid));
        Assert.Equal(paths.Select(path =>
        {
            var mode = path == "\uE000" ? "100755" : "100644";
            return new RepositoryPathInventoryEntry(path, mode, "regular", mode, null);
        }), snapshot.PathInventory);
        if (hashing)
            for (var i = 0; i < paths.Length; i++)
                Assert.Equal(SHA256.HashData([(byte)"bppxb"[i]]), hashes[i]);
    }

    [Fact]
    public void ProtectedProjectionReadsOnlyFrozenScopeOrAdmissionBodies()
    {
        using var repository = new TemporaryDirectory();
        var root = repository.Path;
        InitializeRepository(root);
        const string frozen = "Golden/Frozen/state/D5/Probe.lean.json";
        const string auxiliary = "Meta/Digestion/backfill/sample/source.toml";
        const string policy = "Meta/FILEMAP.toml";
        const string source = "D5/Probe.lean";
        foreach (var path in new[] { frozen, auxiliary, policy, source })
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, path);
        }
        TestGit.Run(root, "add", ".");
        TestGit.Run(root, "commit", "-qm", "projection scopes");
        var revision = TestGit.Run(root, "rev-parse", "HEAD").Trim();
        var runner = new CountingBlobGitProcessRunner();
        var gateway = new GitRepositoryGateway(root, runner, "git");
        var changed = RawChangeSet.Create([frozen, source]);
        var prepared = new PreparedRepository(revision, changed);
        var scope = changed.Paths.Select(path => path.Value).Where(FrozenStatePath.IsUnderRoot)
            .ToHashSet(StringComparer.Ordinal);

        void Check(RawRepositorySnapshot snapshot, params string[] selected)
        {
            Assert.Equal([source, frozen, auxiliary, policy], snapshot.PathInventory.Select(entry => entry.Path));
            Assert.Equal(selected, snapshot.Entries.Where(entry => entry.ContentWasRead).Select(entry => entry.Path));
            Assert.Equal(selected.Select(path => TestGit.Run(root, "rev-parse", revision + ":" + path).Trim()), runner.BlobsRead);
            runner.BlobsRead.Clear();
        }

        Check(gateway.ReadSourceBaseline(prepared), source, frozen, policy);
        Check(gateway.ReadRevisionProjection(revision, scope.Contains), frozen, policy);
        Check(AdmissionRepositoryInputs.ReadBaseline(gateway, revision), source, frozen, policy);
    }

    [Fact]
    public void ProtectedProjectionUsesFirstAliasMetadataAndRejectsLateDamageBeforeObservation()
    {
        var tree = $"100644 blob {FirstOid} 1\ta\0" + $"100755 blob {FirstOid} 2\tb\0" +
            $"100644 blob {SecondOid} 1\tc\0";
        var probe = new ProjectionFixture(tree, $"{FirstOid} blob 1\nx\n{SecondOid} blob 1\nz");
        var error = Assert.Throws<InvalidOperationException>(() =>
            probe.Project(path => path == "b", (_, _) => probe.Trace.Add("observe")));
        Assert.Equal($"git cat-file --batch emitted invalid data for object {SecondOid}", error.Message);
        Assert.Equal(["tree", "select a", "select b", "select c", $"batch {FirstOid}\n{SecondOid}\n"], probe.Trace);
        var empty = new ProjectionFixture("", "");
        Assert.Empty(empty.Project(_ => throw new IOException(), (_, _) => throw new IOException()).Entries);
        Assert.Equal(["tree"], empty.Trace);
    }

    [Fact]
    public void ProtectedProjectionPreservesPathMembershipForRepeatedRecords()
    {
        var probe = new ProjectionFixture(
            $"100644 blob {FirstOid} 1\ta\0" + $"100755 blob {SecondOid} 1\ta\0",
            $"{FirstOid} blob 1\nx\n{SecondOid} blob 1\ny\n");
        var calls = 0;
        var snapshot = probe.Project(_ => ++calls == 2, (_, _) => probe.Trace.Add("observe"));
        Assert.Equal(["tree", "select a", "select a", $"batch {FirstOid}\n{SecondOid}\n", "observe", "observe"],
            probe.Trace);
        AssertEntry(snapshot.Entries[0], "a", "x");
        AssertEntry(snapshot.Entries[1], "a", "y");
    }

    [Fact]
    public void ProtectedProjectionStopsAtTheOriginalExceptionAndRecovers()
    {
        var probe = new ProjectionFixture(
            $"100644 blob {FirstOid} 1\tb\0" + $"100644 blob {FirstOid} 1\ta\0",
            $"{FirstOid} blob 1\nx\n");
        var failure = new IOException("projection callback");
        Assert.Same(failure, Assert.Throws<IOException>(() => probe.Project(_ => throw failure)));
        Assert.Equal(["tree", "select a"], probe.Trace);
        probe.Trace.Clear();
        Assert.Same(failure, Assert.Throws<IOException>(() => probe.Project(_ => false, (path, _) =>
        {
            probe.Trace.Add("observe " + path);
            throw failure;
        })));
        Assert.Equal(["tree", "select a", "select b", $"batch {FirstOid}\n", "observe a"], probe.Trace);
        probe.Trace.Clear();
        var empty = probe.Project(_ => false);
        Assert.Equal(["tree", "select a", "select b"], probe.Trace);
        Assert.All(empty.Entries, entry => Assert.False(entry.ContentWasRead));
        Assert.Equal(2, empty.PathInventory.Length);
        Assert.All(probe.Project(_ => true).Entries, entry => AssertEntry(entry, entry.Path, "x"));
    }

    [Fact]
    public void ProtectedProjectionValidatesModesBeforeSelectionAndLinksBeforeObservation()
    {
        var invalid = new ProjectionFixture("160000 commit bad -\tz\0" +
            "100644 blob id 0\ta\0" + "040000 tree bad -\tb\0", "");
        Assert.Equal("protected base has non-regular entry b (040000 tree)",
            Assert.Throws<InvalidOperationException>(() => invalid.Project(_ => false)).Message);
        Assert.Equal(["tree"], invalid.Trace);
        var link = new ProjectionFixture($"120000 blob {FirstOid} 1\tlink\0", $"{FirstOid} blob 1\nx\n");
        Assert.Throws<InvalidOperationException>(() => link.Project(_ => false, (_, _) => link.Trace.Add("observe")));
        Assert.Equal(["tree", "select link", $"batch {FirstOid}\n"], link.Trace);
    }

    [Theory]
    [InlineData("ls-tree")]
    [InlineData("cat-file")]
    public void ProtectedProjectionProcessFailurePrecedesDelivery(string command)
    {
        var probe = new ProjectionFixture($"100644 blob {FirstOid} 0\ta\0", "") { Fail = command };
        var error = Assert.Throws<InvalidOperationException>(() =>
            probe.Project(_ => true, (_, _) => probe.Trace.Add("observe")));
        Assert.Equal(command + " failed", error.Message);
        Assert.Equal(command == "ls-tree" ? new[] { "tree" } : ["tree", "select a", $"batch {FirstOid}\n"], probe.Trace);
    }

    [Fact]
    public void ReadRevisionBatchesAllBlobReadsIntoOneGitProcess()
    {
        using var repository = new TemporaryDirectory();
        var runner = new RecordingGitProcessRunner();
        var gateway = new GitRepositoryGateway(
            repository.Path,
            runner,
            "git");

        var snapshot = gateway.ReadRevision("synthetic-base");

        Assert.Collection(
            snapshot.Entries,
            entry => AssertEntry(entry, "alpha.txt", "alpha\n"),
            entry => AssertEntry(entry, "duplicate.txt", "alpha\n"),
            entry => AssertEntry(entry, "empty.txt", string.Empty));
        Assert.Collection(
            runner.Calls,
            arguments => Assert.Equal(["ls-tree", "-r", "-l", "-z", "synthetic-base"], arguments),
            arguments => Assert.Equal(["cat-file", "--batch"], arguments));
    }

    [Fact]
    public void ReadRevisionRoundTripsCommittedBlobBytes()
    {
        using var repository = new TemporaryDirectory();
        TestGit.Run(repository.Path, "init");
        TestGit.Run(
            repository.Path,
            "config",
            "user.email",
            "stratalint@example.invalid");
        TestGit.Run(
            repository.Path,
            "config",
            "user.name",
            "StrataLint Tests");
        var binary = new byte[] { 0, 10, 128, 255 };
        File.WriteAllBytes(Path.Combine(repository.Path, "binary.dat"), binary);
        File.WriteAllBytes(Path.Combine(repository.Path, "empty.dat"), []);
        File.WriteAllText(
            Path.Combine(repository.Path, "first.txt"),
            "shared\n",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(repository.Path, "second.txt"),
            "shared\n",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(repository.Path, "script.sh"),
            "#!/bin/sh\nexit 0\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "update-index", "--chmod=+x", "script.sh");
        TestGit.Run(repository.Path, "commit", "-m", "batch fixture");
        var revision = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(
            Path.Combine(repository.Path, "first.txt"),
            "working tree change\n",
            new UTF8Encoding(false));

        var snapshot = new GitRepositoryGateway(repository.Path).ReadRevision(revision);

        var entries = snapshot.Entries.ToDictionary(static entry => entry.Path, StringComparer.Ordinal);
        Assert.Equal(binary, entries["binary.dat"].Bytes);
        Assert.Empty(entries["empty.dat"].Bytes);
        Assert.Equal(Encoding.UTF8.GetBytes("shared\n"), entries["first.txt"].Bytes);
        Assert.Equal(entries["first.txt"].Bytes, entries["second.txt"].Bytes);
        Assert.Equal(
            Encoding.UTF8.GetBytes("#!/bin/sh\nexit 0\n"),
            entries["script.sh"].Bytes);
    }

    [Fact]
    public void ScopedRevisionReadsOnlySelectedBlobBytesFromTheImmutableRevision()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        const string target = "selected.txt";
        File.WriteAllText(Path.Combine(repository.Path, target), "committed target\n", new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(repository.Path, "unrelated.bin"), Enumerable.Repeat((byte)7, 1024 * 1024).ToArray());
        Directory.CreateDirectory(Path.Combine(repository.Path, "Meta"));
        File.WriteAllText(Path.Combine(repository.Path, "Meta/FILEMAP.toml"), "unneeded policy bytes\n", new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "scoped revision fixture");
        var revision = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        var targetOid = TestGit.Run(repository.Path, "rev-parse", revision + ":" + target).Trim();
        File.WriteAllText(Path.Combine(repository.Path, target), "uncommitted replacement\n", new UTF8Encoding(false));
        File.Delete(Path.Combine(repository.Path, "unrelated.bin"));
        var runner = new CountingBlobGitProcessRunner();
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var snapshot = gateway.ReadRevision(revision, [":(literal)" + target]);

        Assert.Equal([targetOid], runner.BlobsRead);
        var entry = Assert.Single(snapshot.Entries);
        AssertEntry(entry, target, "committed target\n");
        Assert.Equal("git-sha1:" + targetOid, entry.GitBlobOid);
        Assert.True(runner.BlobOutputBytes < 128, $"selected body read returned {runner.BlobOutputBytes} bytes");
    }

    [Fact]
    public void ReadCurrentOmitsDeletedTrackedFileAndIncludesRenamedFile()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(Path.Combine(repository.Path, "old.txt"), "retained bytes\n");
        File.WriteAllText(Path.Combine(repository.Path, "deleted.txt"), "deleted bytes\n");
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "snapshot fixture");
        File.Move(Path.Combine(repository.Path, "old.txt"), Path.Combine(repository.Path, "new.txt"));
        File.Delete(Path.Combine(repository.Path, "deleted.txt"));

        var snapshot = new GitRepositoryGateway(repository.Path).ReadCurrent();

        AssertEntry(Assert.Single(snapshot.Entries), "new.txt", "retained bytes\n");
    }

    [Fact]
    public void PrepareUsesCandidateContentsAndModesAfterIndexRemoval()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        string FilePath(string path) => Path.Combine(repository.Path, path);
        string[] removed = ["retained.md", "changed.md", "mode.sh", "ignored.md"];
        foreach (var path in removed.Append("edited.md")) File.WriteAllText(FilePath(path), path + "\n");
        File.WriteAllText(FilePath(".gitignore"), "ignored.md\n");
        TestGit.Run(repository.Path, "add", "-f", ".");
        TestGit.Run(repository.Path, "commit", "-qm", "baseline");
        var baseline = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        TestGit.Run(repository.Path, ["rm", "--cached", "--", .. removed]);
        File.WriteAllText(FilePath("edited.md"), "genuine edit\n");
        File.WriteAllText(FilePath("changed.md"), "changed after index removal\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(FilePath("mode.sh"), File.GetUnixFileMode(FilePath("mode.sh")) | UnixFileMode.UserExecute);

        var prepared = new GitRepositoryGateway(repository.Path).Prepare(baseline);
        var changes = prepared.Changes.Entries.ToDictionary(entry => entry.Path.Value, entry => entry.Kind);
        Assert.DoesNotContain("retained.md", changes.Keys);
        Assert.Equal(RawChangeKind.Modified, changes["changed.md"]);
        Assert.Equal(RawChangeKind.Modified, changes["edited.md"]);
        Assert.Equal(RawChangeKind.Deleted, changes["ignored.md"]);
        if (!OperatingSystem.IsWindows()) Assert.Equal(RawChangeKind.Modified, changes["mode.sh"]);
    }

    [Fact]
    public void ReadCurrentChangesReportsOnlyWorkingTreeDeltaFromHead()
    {
        using var repository = new TemporaryDirectory();
        TestGit.Run(repository.Path, "init");
        TestGit.Run(repository.Path, "config", "user.email", "stratalint@example.invalid");
        TestGit.Run(repository.Path, "config", "user.name", "StrataLint Tests");
        File.WriteAllText(Path.Combine(repository.Path, "tracked.txt"), "baseline\n", new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "tracked.txt");
        TestGit.Run(repository.Path, "commit", "-m", "working changes fixture");
        var gateway = new GitRepositoryGateway(repository.Path);

        Assert.Empty(gateway.ReadCurrentChanges().Entries);

        File.WriteAllText(Path.Combine(repository.Path, "tracked.txt"), "changed\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(repository.Path, "untracked.txt"), "new\n", new UTF8Encoding(false));

        Assert.Equal(
            new[]
            {
                ("tracked.txt", RawChangeKind.Modified),
                ("untracked.txt", RawChangeKind.Added),
            },
            gateway.ReadCurrentChanges().Entries
                .Select(static change => (change.Path.Value, change.Kind)));
    }

    [Fact]
    public void PrepareOnDirtyTreeStillRequiresExplicitBase()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(
            Path.Combine(repository.Path, "tracked.txt"),
            "baseline\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "tracked.txt");
        TestGit.Run(repository.Path, "commit", "-m", "baseline");
        var head = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(
            Path.Combine(repository.Path, "tracked.txt"),
            "changed\n",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(repository.Path, "untracked.txt"),
            "new\n",
            new UTF8Encoding(false));

        Assert.Throws<InvalidOperationException>(() => new GitRepositoryGateway(repository.Path).Prepare(null));
    }

    [Fact]
    public void PrepareOnCleanTreeWithoutProtectedBaseRequiresProtectedBase()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(
            Path.Combine(repository.Path, "tracked.txt"),
            "baseline\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "tracked.txt");
        TestGit.Run(repository.Path, "commit", "-m", "baseline");

        var exception = Assert.Throws<InvalidOperationException>(
            () => new GitRepositoryGateway(repository.Path).Prepare(null));

        Assert.Contains("40-hex", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HEAD")]
    [InlineData("012345678901234567890123456789012345678")]
    [InlineData(FirstOid + "0")]
    [InlineData(FirstOid + "0123456789abcdef01234567")]
    [InlineData(FirstOid + "\n")]
    [InlineData("012345678901234567890123456789012345678g")]
    [InlineData("012345678901234567890123456789012345678\uFF11")]
    public void PrepareRejectsMalformedProtectedBaseBeforeGit(string? protectedBase)
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner("");
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var error = Assert.Throws<InvalidOperationException>(() => gateway.Prepare(protectedBase));

        Assert.Equal("delta requires an explicit 40-hex base commit SHA", error.Message);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void PrepareStopsWhenProtectedBaseResolvesToAnotherCommit()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner("");
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var error = Assert.Throws<InvalidOperationException>(() => gateway.Prepare(SecondOid));

        Assert.Equal("base must name the commit itself", error.Message);
        Assert.Equal(["rev-parse", "--verify", SecondOid + "^{commit}"], Assert.Single(runner.Calls));
    }

    [Fact]
    public void PrepareUsesResolvedMixedCaseBaseAndSkipsWorktreeProbeForDirtyIndex()
    {
        using var repository = new TemporaryDirectory();
        const string requested = "aBcDeF0123456789abcdef0123456789abcdef01";
        const string resolved = "abcdef0123456789abcdef0123456789abcdef01";
        var runner = new PrepareGitProcessRunner("", " \t" + resolved + "\r\n", worktreeExit: 128);
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var prepared = gateway.Prepare(requested);

        Assert.Equal(resolved, prepared.Revision);
        Assert.Collection(runner.Calls,
            args => Assert.Equal(["rev-parse", "--verify", requested + "^{commit}"], args),
            args => Assert.Equal(["rev-parse", "HEAD"], args),
            args => Assert.Equal(["diff", "--cached", "--quiet", "--no-ext-diff", "--no-textconv", SecondOid, "--"], args),
            args => Assert.Equal(["diff", "--name-status", "-z", "-M", "-C", "--find-copies-harder", resolved, "--"], args),
            args => Assert.Equal(["ls-files", "--others", "--exclude-standard", "-z"], args));
    }

    [Theory]
    [InlineData(128, 1)]
    [InlineData(0, 2)]
    public void PrepareStopsAtFirstFailedComparisonProbe(int cachedExit, int worktreeExit)
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner("", cachedExit: cachedExit, worktreeExit: worktreeExit);
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var error = Assert.Throws<GitInfrastructureException>(() => gateway.Prepare(FirstOid));

        Assert.Equal(GitCommandFailureKind.NonzeroExit, error.Failure.Kind);
        Assert.Equal(cachedExit == 0 ? worktreeExit : cachedExit, error.Failure.ExitCode);
        Assert.Equal(cachedExit == 0 ? new[] { "--verify", "HEAD", "--cached", "--quiet" }
            : new[] { "--verify", "HEAD", "--cached" }, runner.Calls.Select(args => args[1]));
        Assert.Equal(runner.Calls[^1], error.Failure.Arguments.ToArray());
    }

    [Fact]
    public void PrepareUsesAncestorProtectedBaseForChanges()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(
            Path.Combine(repository.Path, "tracked.txt"),
            "baseline\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "tracked.txt");
        TestGit.Run(repository.Path, "commit", "-m", "baseline");
        var baseline = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(
            Path.Combine(repository.Path, "tracked.txt"),
            "candidate\n",
            new UTF8Encoding(false));
        File.WriteAllText(
            Path.Combine(repository.Path, "added.txt"),
            "added\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-m", "candidate");

        var prepared = new GitRepositoryGateway(repository.Path).Prepare(baseline);

        Assert.Equal(baseline, prepared.Revision);
        Assert.Equal(
            new[]
            {
                ("added.txt", RawChangeKind.Added),
                ("tracked.txt", RawChangeKind.Modified),
            },
            prepared.Changes.Entries.Select(static change =>
                (change.Path.Value, change.Kind)));
    }

    [Fact]
    public void PrepareComparesDivergentBaseAsData()
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        File.WriteAllText(
            Path.Combine(repository.Path, "root.txt"),
            "root\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "root.txt");
        TestGit.Run(repository.Path, "commit", "-m", "root");
        var root = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(
            Path.Combine(repository.Path, "candidate.txt"),
            "candidate\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "candidate.txt");
        TestGit.Run(repository.Path, "commit", "-m", "candidate");
        TestGit.Run(repository.Path, "branch", "candidate");
        TestGit.Run(repository.Path, "checkout", "-b", "sibling", root);
        File.WriteAllText(
            Path.Combine(repository.Path, "sibling.txt"),
            "sibling\n",
            new UTF8Encoding(false));
        TestGit.Run(repository.Path, "add", "sibling.txt");
        TestGit.Run(repository.Path, "commit", "-m", "sibling");
        var sibling = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        TestGit.Run(repository.Path, "checkout", "candidate");

        var prepared = new GitRepositoryGateway(repository.Path).Prepare(sibling);
        Assert.Equal(sibling, prepared.Revision);
        Assert.Equal(new[] { ("candidate.txt", RawChangeKind.Added), ("sibling.txt", RawChangeKind.Deleted) },
            prepared.Changes.Entries.Select(change => (change.Path.Value, change.Kind)));
    }

    [Fact]
    public void PreparePrefersModifiedOverCopySourceForTheSamePath()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner(
            "M\0source.txt\0C069\0source.txt\0copy.txt\0");
        var gateway = new GitRepositoryGateway(
            repository.Path,
            runner,
            "git");

        var prepared = gateway.Prepare(FirstOid);

        Assert.Equal(2, prepared.Changes.Entries.Length);
        var source = Assert.Single(
            prepared.Changes.Entries,
            change => change.Path.Value == "source.txt");
        Assert.Equal(RawChangeKind.Modified, source.Kind);
        Assert.Contains(prepared.Changes.Entries, change =>
            change.Path.Value == "copy.txt" && change.Kind == RawChangeKind.Added);
    }

    [Fact]
    public void PreparePrefersDeletedOverRenameSourceCollisionForTheSamePath()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner(
            "M\0source.txt\0R100\0source.txt\0renamed.txt\0");
        var gateway = new GitRepositoryGateway(
            repository.Path,
            runner,
            "git");

        var prepared = gateway.Prepare(FirstOid);

        Assert.Equal(2, prepared.Changes.Entries.Length);
        var source = Assert.Single(
            prepared.Changes.Entries,
            change => change.Path.Value == "source.txt");
        Assert.Equal(RawChangeKind.Deleted, source.Kind);
        Assert.Contains(prepared.Changes.Entries, change =>
            change.Path.Value == "renamed.txt" && change.Kind == RawChangeKind.Added);
    }

    [Fact]
    public void ReadChangesDropsCopySourcePathsBecauseTheirBytesAreUnchanged()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner(
            "C055\0Meta/Digestion/backfill/d-zcoct/source.toml\0"
            + "Meta/Digestion/backfill/quantum-rh/source.toml\0");
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var changes = gateway.ReadChanges("synthetic-base");

        Assert.Equal(
            new[] { ("Meta/Digestion/backfill/quantum-rh/source.toml", RawChangeKind.Added) },
            changes.Entries.Select(static change => (change.Path.Value, change.Kind)));
    }

    [Fact]
    public void ReadChangesKeepsAModifiedCopySourceAndAddsTheCopy()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner(
            "M\0source.txt\0C069\0source.txt\0copy.txt\0");
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var changes = gateway.ReadChanges("synthetic-base");

        Assert.Equal(
            new[]
            {
                ("copy.txt", RawChangeKind.Added),
                ("source.txt", RawChangeKind.Modified),
            },
            changes.Entries.Select(static change => (change.Path.Value, change.Kind)));
    }

    [Fact]
    public void ReadChangesReportsARenameAsDeleteAndAdd()
    {
        using var repository = new TemporaryDirectory();
        var runner = new PrepareGitProcessRunner("R100\0old.txt\0new.txt\0");
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");

        var changes = gateway.ReadChanges("synthetic-base");

        Assert.Equal(
            new[]
            {
                ("new.txt", RawChangeKind.Added),
                ("old.txt", RawChangeKind.Deleted),
            },
            changes.Entries.Select(static change => (change.Path.Value, change.Kind)));
    }

    private static void AssertEntry(RawRepositoryEntry entry, string path, string expected)
    {
        Assert.Equal(path, entry.Path);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), entry.Bytes);
    }

    [Theory]
    [InlineData("committed", false)]
    [InlineData("staged", false)]
    [InlineData("unstaged", false)]
    [InlineData("reverted-index", false)]
    [InlineData("committed", true)]
    [InlineData("unstaged", true)]
    public void ChangeDiscoveryPreservesNativeCopyRenameAndWorkingBytes(string state, bool linked)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        var source = string.Concat(Enumerable.Range(0, 40).Select(i => $"source line {i}\n"));
        File.WriteAllText(Path.Combine(repository.Path, "source.txt"), source);
        File.WriteAllText(Path.Combine(repository.Path, "old.txt"), "rename me\n");
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-qm", "baseline");
        var baseline = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        var candidate = repository.Path;
        if (linked)
        {
            candidate = Path.Combine(repository.Path, "linked candidate");
            TestGit.Run(repository.Path, "worktree", "add", "-b", "candidate", candidate, baseline);
        }
        File.WriteAllText(Path.Combine(candidate, "copy.txt"), source + "copy addition\n");
        TestGit.Run(candidate, "mv", "old.txt", "renamed.txt");
        TestGit.Run(candidate, "add", ".");
        TestGit.Run(candidate, "commit", "-qm", "copy and rename");
        if (state != "committed")
        {
            File.WriteAllText(Path.Combine(candidate, "copy.txt"), "different working content\n");
            if (state is "staged" or "reverted-index") TestGit.Run(candidate, "add", ".");
            if (state == "reverted-index")
                File.WriteAllText(Path.Combine(candidate, "copy.txt"), source + "copy addition\n");
        }
        File.WriteAllText(Path.Combine(candidate, "untracked.txt"), "untracked\n");
        var reference = new GitRepositoryGateway(candidate, new ComparisonGitRunner(forceWorkingTree: true), "git")
            .Prepare(baseline).Changes.Entries;
        var runner = new ComparisonGitRunner();
        var actual = new GitRepositoryGateway(candidate, runner, "git").Prepare(baseline).Changes.Entries;
        Assert.Equal(reference.Select(entry => (entry.Path.Value, entry.Kind)),
            actual.Select(entry => (entry.Path.Value, entry.Kind)));
        Assert.Contains(actual, entry => entry.Path.Value == "untracked.txt" && entry.Kind == RawChangeKind.Added);
        Assert.Contains(actual, entry => entry.Path.Value == "old.txt" && entry.Kind == RawChangeKind.Deleted);
        Assert.Contains(actual, entry => entry.Path.Value == "renamed.txt" && entry.Kind == RawChangeKind.Added);
        Assert.Equal(state == "committed", runner.UsedObjectComparison);
        if (state is "committed" or "reverted-index")
            Assert.Contains(actual, entry => entry.Path.Value == "source.txt" && entry.Kind == RawChangeKind.Copied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectComparisonRechecksTrackedBytesAndRejectsProbeErrors(bool probeError)
    {
        using var repository = new TemporaryDirectory();
        InitializeRepository(repository.Path);
        var path = Path.Combine(repository.Path, "source.txt");
        File.WriteAllText(path, "baseline\n");
        TestGit.Run(repository.Path, "add", ".");
        TestGit.Run(repository.Path, "commit", "-qm", "baseline");
        var baseline = TestGit.Run(repository.Path, "rev-parse", "HEAD").Trim();
        var runner = new ComparisonGitRunner(afterComparison: () => File.WriteAllText(path, "changed\n"),
            failFinalProbe: probeError);
        var gateway = new GitRepositoryGateway(repository.Path, runner, "git");
        if (probeError)
            Assert.Throws<GitInfrastructureException>(() => gateway.Prepare(baseline));
        else
        {
            var change = Assert.Single(gateway.Prepare(baseline).Changes.Entries);
            Assert.Equal("source.txt", change.Path.Value);
            Assert.Equal(RawChangeKind.Modified, change.Kind);
        }
        Assert.True(runner.UsedObjectComparison);
    }

    private sealed class ComparisonGitRunner(bool forceWorkingTree = false, Action? afterComparison = null,
        bool failFinalProbe = false) : IGitProcessRunner
    {
        private readonly ProductionGitProcessRunner production = new();
        internal bool UsedObjectComparison { get; private set; }
        public ProcessOutput Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            Assert.Equal(TimeSpan.FromSeconds(120), timeout);
            if (forceWorkingTree && arguments.Contains("--quiet")) return new(1, [], []);
            if (failFinalProbe && UsedObjectComparison && arguments.Contains("--quiet")) return new(2, [], []);
            var result = production.Run(fileName, arguments, workingDirectory, timeout, maximumOutputBytes, standardInput);
            if (arguments.Contains("diff-tree"))
            {
                UsedObjectComparison = true;
                Assert.Contains("--find-copies-harder", arguments);
                Assert.Equal("--git-dir=" + workingDirectory, arguments[0]);
                afterComparison?.Invoke();
            }
            return result;
        }
    }

    private static void InitializeRepository(string path, string? objectFormat = null)
    {
        if (objectFormat is null) TestGit.Run(path, "init");
        else TestGit.Run(path, "init", "--object-format=" + objectFormat);
        TestGit.Run(
            path,
            "config",
            "user.email",
            "stratalint@example.invalid");
        TestGit.Run(
            path,
            "config",
            "user.name",
            "StrataLint Tests");
    }

    private sealed class RecordingGitProcessRunner : IGitProcessRunner
    {
        internal List<string[]> Calls { get; } = [];

        public ProcessOutput Run(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            Calls.Add(arguments.ToArray());
            return arguments[0] switch
            {
                "ls-tree" => Output(
                    $"100644 blob {FirstOid} 6\talpha.txt\0"
                    + $"100644 blob {FirstOid} 6\tduplicate.txt\0"
                    + $"100644 blob {SecondOid} 0\tempty.txt\0"),
                "cat-file" when Encoding.UTF8.GetString(standardInput.Span)
                    == $"{FirstOid}\n{SecondOid}\n" => Output(
                        $"{FirstOid} blob 6\nalpha\n\n"
                        + $"{SecondOid} blob 0\n\n"),
                "show" when arguments[1] == "synthetic-base:alpha.txt" => Output("alpha\n"),
                "show" when arguments[1] == "synthetic-base:duplicate.txt" => Output("alpha\n"),
                "show" when arguments[1] == "synthetic-base:empty.txt" => Output(string.Empty),
                _ => throw new InvalidOperationException("unexpected Git command"),
            };
        }

        private static ProcessOutput Output(string output) =>
            new(0, Encoding.UTF8.GetBytes(output), []);
    }

    internal sealed class CountingBlobGitProcessRunner : IGitProcessRunner
    {
        private readonly ProductionGitProcessRunner production = new();
        internal List<string> BlobsRead { get; } = [];
        internal int BlobOutputBytes { get; private set; }

        public ProcessOutput Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            var result = production.Run(fileName, arguments, workingDirectory, timeout, maximumOutputBytes, standardInput);
            if (arguments.SequenceEqual(new[] { "cat-file", "--batch" }))
            {
                BlobsRead.AddRange(Encoding.UTF8.GetString(standardInput.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries));
                BlobOutputBytes += result.StandardOutput.Length;
            }
            return result;
        }
    }

    private sealed class PrepareGitProcessRunner(string diffNameStatus, string verified = FirstOid + "\n",
        int cachedExit = 1, int worktreeExit = 1) : IGitProcessRunner
    {
        internal List<string[]> Calls { get; } = [];

        public ProcessOutput Run(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            int maximumOutputBytes = GitRepositoryGateway.DefaultGitOutputBytes,
            ReadOnlyMemory<byte> standardInput = default)
        {
            Calls.Add(arguments.ToArray());
            return arguments[0] switch
            {
                "rev-parse" when arguments[1] == "HEAD" => Output(SecondOid + "\n"),
                "status" => Output(string.Empty),
                "rev-parse" when arguments[1] == "--verify" => Output(verified),
                "merge-base" when arguments[1] == "--is-ancestor" => Output(string.Empty),
                "diff" when arguments.Contains("--quiet") =>
                    new(arguments.Contains("--cached") ? cachedExit : worktreeExit, [], []),
                "diff" => Output(diffNameStatus),
                "ls-files" => Output(string.Empty),
                _ => throw new InvalidOperationException("unexpected Git command"),
            };
        }

        private static ProcessOutput Output(string output) =>
            new(0, Encoding.UTF8.GetBytes(output), []);
    }
}
