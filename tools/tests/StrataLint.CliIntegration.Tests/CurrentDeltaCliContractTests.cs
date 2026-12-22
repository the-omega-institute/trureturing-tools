using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Cli;
using StrataLint.Runtime;

namespace StrataLint.CliIntegration.Tests;

public sealed class CurrentDeltaCliContractTests
{
    [Theory]
    [InlineData("\0", "empty path in manifest: ")]
    [InlineData("a\0\0", "empty path in manifest: ")]
    [InlineData("\0a", "expected a NUL-terminated path manifest: ")]
    [InlineData("a\0\0b", "expected a NUL-terminated path manifest: ")]
    public void ManifestFailuresPrecedeExpansionAndReportCapture(string content, string message)
    {
        using var fixture = new TemporaryDirectory();
        var path = Path.Combine(fixture.Path, "manifest");
        File.WriteAllText(path, content);
        Assert.Equal(message + path, Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.ChangedPaths(fixture.Path, path, null)).Message);
        Assert.Equal(message + path, Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, null!, [], path, null)).Message);
    }

    [Fact]
    public void ManifestPreservesUtf8PriorityAndDuplicateReportChecks()
    {
        using var fixture = new TemporaryDirectory();
        var path = Path.Combine(fixture.Path, "manifest");
        File.WriteAllBytes(path, [0, 0xff]);
        Assert.Throws<DecoderFallbackException>(() =>
            ScopedAdmissionReports.ChangedPaths(fixture.Path, path, null));
        Assert.Throws<DecoderFallbackException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, null!, [], path, null));
        File.WriteAllText(path, "");
        foreach (var manifest in new string?[] { null, path })
        {
            var empty = ScopedAdmissionReports.Read(fixture.Path, null!, [], manifest, null);
            Assert.True(empty.IsScoped);
            Assert.Empty(empty.Files);
            Assert.Equal("scoped Lean report is missing roots: D5.A, D5.Z",
                Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.Read(
                    fixture.Path, null!, ["D5.Z", "D5.A", "D5.Z"], manifest, null)).Message);
        }
        File.WriteAllText(path, "\U0001F680\0./\U0001F680\0");
        Assert.Equal("duplicate artifact in scoped report manifest", Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, null!, [], path, null)).Message);
        File.WriteAllText(path, "A\0a\0");
        Assert.Contains("TRURETURING_ADMISSION_REPORT_WORKSPACE", Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, null!, [], path, null)).Message);
    }

    [Theory]
    [InlineData("check-current", false)]
    [InlineData("check-delta", true)]
    public void StandaloneChecksRequireAnExplicitInputAndRejectMixedOrRetiredArguments(string command, bool delta)
    {
        using var fixture = new TemporaryDirectory();
        List<string[]> scenarios = [ [], ["--common-current", "current.json"],
            ["--common-engineering", "engineering.json"], ["--build-round", "round.json"],
            ["--scoped-reports-from", "reports"],
            ["--candidate-lean-report", "report", "--changed-paths-from", "paths"],
            ["--changed-paths-from", "paths", "--scribe-paths-from", "other-paths"] ];
        if (delta) scenarios.Add(["--candidate-lean-report", "report.json"]);
        else scenarios.Add(["--protected-base", new string('a', 40), "--candidate-lean-report", "report.json"]);
        foreach (var arguments in scenarios)
        {
            var result = TestProcessRunner.Run("dotnet", [typeof(StrataLint.Cli.Program).Assembly.Location, command, .. arguments],
                fixture.Path, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("INFRASTRUCTURE_FAILURE", Encoding.UTF8.GetString(result.StandardError));
            Assert.False(Directory.Exists(Path.Combine(fixture.Path, "build/ci")));
        }
    }

    [Fact]
    public void CliRuntimeConfigurationConservesGarbageCollectedMemory()
    {
        var path = Path.ChangeExtension(typeof(StrataLint.Cli.Program).Assembly.Location, ".runtimeconfig.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
        var properties = document.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        Assert.Equal(9, properties.GetProperty("System.GC.ConserveMemory").GetInt32());
    }

    [Fact]
    public void CurrentReadsAParentlessRemotelessRepositoryBeforeReportingMissingChangedPaths()
    {
        using var fixture = new TemporaryDirectory();
        void Git(params string[] args) => Assert.Equal(0, TestProcessRunner.Run("git", args, fixture.Path,
            TestBudgets.ScriptProcessHangGuard, 64 * 1024).ExitCode);
        File.WriteAllText(Path.Combine(fixture.Path, "README.md"), "fixture\n");
        Git("init", "-q"); Git("add", ".");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "parentless");
        var result = TestProcessRunner.Run("dotnet", [typeof(StrataLint.Cli.Program).Assembly.Location, "check-current",
            "--changed-paths-from", Path.Combine(fixture.Path, "absent-changed-paths")], fixture.Path,
            TestBudgets.ScriptProcessHangGuard, 64 * 1024);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("absent-changed-paths", Encoding.UTF8.GetString(result.StandardError));
        Assert.False(Directory.Exists(Path.Combine(fixture.Path, "build/ci")));
    }

    [Fact]
    public void ProtectedPathComparisonKeepsExactNamesAndManifestOrder()
    {
        using var fixture = new TemporaryDirectory();
        var path = Path.Combine(fixture.Path, "changes");
        var prepared = new PreparedRepository(new string('a', 40), RawChangeSet.CreateWithKinds([
            ("D5/\U0001f680.lean", RawChangeKind.Added),
            ("D5/A.lean", RawChangeKind.Modified),
            ("D5/B.lean", RawChangeKind.Copied)]));
        const string valid = "D5/A.lean\0D5/\U0001f680.lean\0";
        File.WriteAllText(path, valid);
        var paths = ScopedAdmissionReports.ChangedPaths(fixture.Path, path, prepared).Paths;
        Assert.Equal(["D5/A.lean", "D5/\U0001f680.lean"], paths.Select(p => p.Value));
        foreach (var invalid in new[] { "", valid + "D5/B.lean\0", valid.Replace('A', 'a') })
        {
            File.WriteAllText(path, invalid);
            Assert.Equal("changed-path manifest differs from the protected-base delta",
                Assert.Throws<InvalidDataException>(() =>
                    ScopedAdmissionReports.ChangedPaths(fixture.Path, path, prepared)).Message);
        }
    }

    [Fact]
    public void ScopedDeltaChecksExactChangedPathsIncludingBothRenameEndpoints()
    {
        using var fixture = new TemporaryDirectory();
        var path = Path.Combine(fixture.Path, "changes");
        var changes = RawChangeSet.CreateWithKinds([
            ("D5/Old.lean", RawChangeKind.Deleted), ("D5/New.lean", RawChangeKind.Added),
            ("D5/CopySource.lean", RawChangeKind.Copied), ("D5/Copy.lean", RawChangeKind.Added)]);
        var prepared = new PreparedRepository(new string('a', 40), changes);
        File.WriteAllText(path, "D5/New.lean\0D5/Copy.lean\0");
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(fixture.Path, path, prepared));
        File.AppendAllText(path, "D5/Old.lean\0");
        Assert.Equal(3, ScopedAdmissionReports.ChangedPaths(fixture.Path, path, prepared).Paths.Length);
        File.AppendAllText(path, "README.md");
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.ChangedPaths(fixture.Path, path, null));
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("projected")]
    [InlineData("mixed pin deletion")]
    [InlineData("committed source deletion")]
    [InlineData("working-tree source deletion")]
    [InlineData("staged source absent")]
    public void ScopedInspectorSupplementUsesGitSourceChanges(string scenario)
    {
        if (OperatingSystem.IsWindows()) return;
        using var repository = new TemporaryDirectory();
        using var input = new TemporaryDirectory();
        const string source = "tools/lean-inspector-interface/LeanInformationAuditInterface/Contract/Analysis/Source.lean";
        const string sourceModule = "LeanInformationAuditInterface.Contract.Analysis.Source";
        const string probe = "D5/Probe.lean";
        const string probeText = "prelude\nimport " + sourceModule + "\n";
        const string other = "tools/lean-inspector-interface/Other.lean";
        var pinDeleted = scenario is "archive" or "projected" or "mixed pin deletion" or "staged source absent";
        var supplemented = scenario is "archive" or "projected" or "mixed pin deletion";

        Write(repository.Path, ".gitignore", "/build/\n");
        Write(repository.Path, "Meta/FILEMAP.toml", "schema_version = 2\n[[files]]\npattern = '**'\nadmission_plane = 'judge'\n");
        Write(repository.Path, probe, probeText);
        Write(repository.Path, "Meta/ReportProducers/inspector-planning-sources.json", """{"manifest_sha256":"fixture"}""");
        Write(repository.Path, ".config/mise/conf.d/compiled-judge-runtime.toml", "# fixture\n");
        Write(repository.Path, "lean-report-inputs.json", $$$"""
            {"dependency_sources":{"include":[{"pattern":"{{{source}}}","optional":false}],"exclude":[]}}
            """);
        string? archive = null;
        if (pinDeleted)
        {
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            using (var bytes = new MemoryStream("prelude\n"u8.ToArray()))
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, source) { DataStream = bytes });
            var payload = compressed.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
            Write(repository.Path, ToolsRelease.PinPath, JsonSerializer.Serialize(new { sha256 = digest }));
            archive = Write(repository.Path, $"build/tools-releases/{digest}.tar.gz", "");
            File.WriteAllBytes(archive, payload);
        }
        else
        {
            Write(repository.Path, source, "prelude\n");
        }
        Git("init", "-q");
        Git("add", ".");
        Commit("protected base");
        var revision = Git("rev-parse", "HEAD").Trim();
        File.Delete(Path.Combine(repository.Path, pinDeleted ? ToolsRelease.PinPath : source));
        if (scenario is "mixed pin deletion" or "committed source deletion")
            Write(repository.Path, other, "prelude\n");
        if (scenario is "mixed pin deletion" or "committed source deletion" or "projected")
        {
            Git("add", "-A");
            Commit("candidate");
        }
        if (scenario == "staged source absent")
        {
            Write(repository.Path, source, "prelude\n");
            Git("add", source);
            File.Delete(Path.Combine(repository.Path, source));
        }

        var assembler = typeof(StrataLint.Cli.Program).Assembly.Location;
        var cli = Directory.CreateDirectory(Path.Combine(input.Path, "cli")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(assembler)!))
            if (file.EndsWith(".dll", StringComparison.Ordinal) || file.EndsWith(".json", StringComparison.Ordinal))
                File.Copy(file, Path.Combine(cli, Path.GetFileName(file)));
        var requestPath = Path.Combine(input.Path, "request.json");
        var selector = Path.Combine(input.Path, "trureturing-admission");
        ScriptHarnessScratch.WriteExecutableStub(selector, $$$"""
            case "$1" in
                protected-delta-inputs)
                    printf '%s' '{"paths":["{{{source}}}"],"projects":{},"sources":{}}'
                    ;;
                report-dependency-sources)
                    python3 -c '
            import json, sys
            request = json.load(sys.stdin)
            with open(sys.argv[1], "w") as output:
                json.dump(request, output)
            source = "{{{source}}}"
            if source not in request["readable"] and (source in request["observed"] or source in request["changed"]):
                sys.exit("missing or unreadable tracked or changed Inspector source: " + source)
            print(json.dumps({source: "cHJlbHVkZQo="}))
            ' "$TRURETURING_TEST_INSPECTOR_REQUEST"
                    ;;
                *) exit 2 ;;
            esac
            """);
        var verifier = Path.Combine(input.Path, "verify-report");
        var verified = Path.Combine(input.Path, "verified");
        ScriptHarnessScratch.WriteExecutableStub(verifier, """
            test "$3" = verify-scoped
            test "$5" = D5.Probe
            touch "$TRURETURING_TEST_INSPECTOR_VERIFIED"
            """);
        var projection = Path.Combine(input.Path, "projection");
        ScriptHarnessScratch.WriteExecutableStub(projection, "printf false");
        var report = Path.Combine(input.Path, "probe.json");
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create([RawRepositoryEntry.FromText(probe, probeText)]))).Snapshot;
        RawLeanReportArtifact.WriteFile(report, snapshot, LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
        {
            [probe] = new([sourceModule], []),
        }));
        File.WriteAllText(report, File.ReadAllText(report).Replace(
            RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal));
        File.WriteAllText(report + ".provenance.json", """
            {"inputs":{"scope":{"roots":["D5.Probe"]}},"module_origins":{"D5.Probe":{"report_sha256":"fixture"}}}
            """);
        File.WriteAllText(report + ".sha256", "fixture");
        File.WriteAllText(report + ".input.attestation", "fixture");
        var changed = Write(input.Path, "changed.nul", Git("diff", "--no-renames", "--name-only", "-z", revision));
        var reports = Write(input.Path, "reports.nul", report + "\0");

        if (scenario == "projected") File.Delete(archive!);
        var result = TestProcessRunner.Run("env",
            ["-i", "PATH=" + Environment.GetEnvironmentVariable("PATH"),
                "TRURETURING_SCRIBE_CONTENT=" + selector,
                "TRURETURING_DELTA_SCRIBE_PROJECTION=" + projection,
                "TRURETURING_ADMISSION_REPORT_WORKSPACE=" + verifier,
                "TRURETURING_TEST_INSPECTOR_REQUEST=" + requestPath,
                "TRURETURING_TEST_INSPECTOR_VERIFIED=" + verified,
                "dotnet", Path.Combine(cli, Path.GetFileName(assembler)), "check-delta", "--protected-base", revision,
                "--changed-paths-from", changed, "--scoped-reports-from", reports],
            repository.Path, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
        var error = Encoding.UTF8.GetString(result.StandardError);
        if (supplemented)
            Assert.True(File.Exists(verified), error);
        else
        {
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("missing or unreadable tracked or changed Inspector source: " + source, error);
        }
        using var request = JsonDocument.Parse(File.ReadAllBytes(requestPath));
        var gitChanges = request.RootElement.GetProperty("changed").EnumerateArray().Select(item => item.GetString());
        if (scenario == "mixed pin deletion") Assert.Contains(other, gitChanges);
        if (pinDeleted) Assert.DoesNotContain(source, gitChanges);
        else Assert.Contains(source, gitChanges);

        string Git(params string[] args)
        {
            var output = TestProcessRunner.Run("git", args, repository.Path, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
            Assert.True(output.ExitCode == 0, Encoding.UTF8.GetString(output.StandardError));
            return Encoding.UTF8.GetString(output.StandardOutput);
        }

        void Commit(string message) =>
            Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", message);

        static string Write(string root, string path, string contents)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
            return file;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedBatchesCheckMembershipProvenanceAndAgreementOfSharedDependencies(bool withPin)
    {
        using var fixture = new TemporaryDirectory();
        var scripts = Directory.CreateDirectory(Path.Combine(fixture.Path, "tools/scripts/report")).FullName;
        File.WriteAllText(Path.Combine(scripts, "lean-report-input.sh"),
            "touch legacy-invoked\n");
        var shared = RawRepositoryEntry.FromText("D5/Shared.lean", "prelude\n");
        var a = RawRepositoryEntry.FromText("D5/A.lean", "prelude\nimport D5.Shared\n");
        var b = RawRepositoryEntry.FromText("D5/B.lean", "prelude\nimport D5.Shared\n");
        var c = RawRepositoryEntry.FromText("D5/C.lean", "prelude\nimport D5.Shared\n");
        var snapshot = withPin
            ? Decode(shared, a, b, c, RawRepositoryEntry.FromText(ToolsRelease.PinPath, "{}"))
            : Decode(shared, a, b, c);
        var manifest = Path.Combine(fixture.Path, "reports");
        var first = Bundle(a, "D5.A", "shared-evidence");
        var second = Bundle(b, "D5.B", "shared-evidence");
        File.WriteAllText(manifest, first + "\0" + second + "\0");

        foreach (var invalid in new string?[] { null, "", "verify-report" })
            Assert.Contains("TRURETURING_ADMISSION_REPORT_WORKSPACE", Assert.Throws<InvalidDataException>(() =>
                ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, invalid)).Message);
        Assert.False(File.Exists(Path.Combine(fixture.Path, "legacy-invoked")));
        Assert.Empty(ScopedAdmissionReports.Read(fixture.Path, snapshot, [], null, null).Files);
        Assert.Throws<InvalidDataException>(() => ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A"], null, null));
        if (OperatingSystem.IsWindows()) return;
        var verifier = Path.Combine(fixture.Path, "verify-report");
        ScriptHarnessScratch.WriteExecutableStub(verifier, """
            printf '%s\n' "$4" >> captures
            test "$1" = --host-root && test "$2" -ef . && test "$3" = verify-scoped &&
                test "$(cat "$4.input.attestation")" = verified
            """);
        var captures = Path.Combine(fixture.Path, "captures");
        var union = ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B", "D5.A"], manifest, verifier);
        Assert.True(union.IsScoped);
        Assert.Equal(3, union.Files.Count);
        Assert.Equal("D5.A", Assert.Single(union.Files[RepoPath.CreateKnown(shared.Path)].InformationRegistrationErrors!.Value));
        AssertCaptures("D5.A.json", "D5.B.json");
        Assert.Equal("scoped Lean report is missing roots: D5.C", Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.C", "D5.A", "D5.B"], manifest, verifier)).Message);
        Assert.False(File.Exists(Path.Combine(fixture.Path, "legacy-invoked")));
        Assert.Equal("unexpected roots in scoped Lean report " + second, Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A"], manifest, verifier)).Message);
        var provenance = first + ".provenance.json";
        var original = File.ReadAllBytes(provenance);
        foreach (var roots in new string?[][] { [], ["D5.a"], ["D5.A", ""], ["D5.X", null] })
        {
            File.WriteAllText(provenance, JsonSerializer.Serialize(new { inputs = new { scope = new { roots } } }));
            var error = roots.Contains(null) ? "null root in scoped Lean report" : "unexpected roots in scoped Lean report " + first;
            Assert.Equal(error, Assert.Throws<InvalidDataException>(() =>
                ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier)).Message);
        }
        File.WriteAllText(captures, "");
        File.WriteAllText(provenance, """{"inputs":{"scope":{"roots":["D5.A"]}}}""");
        Assert.Throws<KeyNotFoundException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier));
        AssertCaptures("D5.A.json");
        File.WriteAllText(provenance, Encoding.UTF8.GetString(original)
            .Replace("\"report_sha256\":\"shared-evidence\"", "\"report_sha256\":null", StringComparison.Ordinal));
        Assert.Equal("missing scoped report module digest", Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier)).Message);
        AssertCaptures("D5.A.json");
        File.WriteAllBytes(provenance, original);
        File.Delete(first + ".sha256");
        Assert.Equal("raw Lean report bundle is incomplete at " + first + ".sha256",
            Assert.Throws<InvalidOperationException>(() =>
                ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier)).Message);
        AssertCaptures();
        File.WriteAllText(first + ".sha256", "fixture");
        File.WriteAllText(second + ".input.attestation", "stale");
        Assert.Throws<InvalidOperationException>(() => ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier));
        Bundle(b, "D5.B", "different-evidence");
        Assert.Contains("disagree", Assert.Throws<InvalidDataException>(() =>
            ScopedAdmissionReports.Read(fixture.Path, snapshot, ["D5.A", "D5.B"], manifest, verifier)).Message);

        var third = Bundle(c, "D5.C", "shared-evidence");
        File.AppendAllText(manifest, third + "\0");
        LeanAxiomReport ReadThree() => ScopedAdmissionReports.Read(
            fixture.Path, snapshot, ["D5.A", "D5.B", "D5.C"], manifest, verifier);

        // A matching third digest cannot erase the second report's conflict.
        var conflict = Assert.Throws<InvalidDataException>(() => ReadThree());
        Assert.Contains("disagree", conflict.Message);
        File.WriteAllText(third + ".input.attestation", "stale");
        var combined = Record.Exception(() => ReadThree());
        Bundle(b, "D5.B", "shared-evidence");
        var stale = Assert.Throws<InvalidOperationException>(() => ReadThree());
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_REPORT_AGREEMENT") == "1")
            Assert.Equal(stale.Message, Assert.IsType<InvalidOperationException>(combined).Message);
        else
            Assert.Equal(conflict.Message, Assert.IsType<InvalidDataException>(combined).Message);

        File.WriteAllText(third + ".input.attestation", "verified");
        var merged = ReadThree();
        Assert.True(merged.IsScoped);
        Assert.Equal([a.Path, b.Path, c.Path, shared.Path],
            merged.Files.Keys.Select(path => path.Value).Order(StringComparer.Ordinal));
        File.WriteAllText(manifest, third + "\0" + first + "\0" + second + "\0");
        File.WriteAllText(captures, "");
        var reverse = ReadThree();
        Assert.Equal("D5.C", Assert.Single(reverse.Files[RepoPath.CreateKnown(shared.Path)].InformationRegistrationErrors!.Value));
        AssertCaptures("D5.C.json", "D5.A.json", "D5.B.json");
        File.WriteAllText(manifest, first + "\0" + second + "\0" + third + "\0");

        var failure = new IOException("second report read");
        var reads = 0;
        var originalReader = RawLeanReportArtifact.Reading.Value;
        try
        {
            RawLeanReportArtifact.Reading.Value = () =>
            {
                if (++reads != 2) return;
                AssertCaptures("D5.A.json");
                throw failure;
            };
            Assert.Same(failure, Record.Exception(() => ReadThree()));
            Assert.Equal(2, reads);
            AssertCaptures();
        }
        finally { RawLeanReportArtifact.Reading.Value = originalReader; }

        Bundle(c, "D5.C", "different-evidence");
        Assert.Equal("scoped reports disagree on D5/Shared.lean", Assert.Throws<InvalidDataException>(() => ReadThree()).Message);

        void AssertCaptures(params string[] expected)
        {
            var paths = File.ReadAllLines(captures);
            Assert.Equal(expected, paths.Select(Path.GetFileName));
            Assert.All(paths, path => Assert.False(Directory.Exists(Path.GetDirectoryName(path))));
            File.WriteAllText(captures, "");
        }

        string Bundle(RawRepositoryEntry owner, string module, string sharedDigest)
        {
            var path = Path.Combine(fixture.Path, module + ".json");
            var content = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport> {
                [owner.Path] = new(["D5.Shared"], []),
                // A distinct marker behind the verifier stub exposes which managed row survived.
                [shared.Path] = new([], []) { InformationRegistrationErrors = [module] } });
            RawLeanReportArtifact.WriteFile(path, Decode(owner, shared), content);
            File.WriteAllText(path, File.ReadAllText(path).Replace(RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedSchema,
                StringComparison.Ordinal));
            var origins = new Dictionary<string, object> {
                [module] = new { report_sha256 = module }, ["D5.Shared"] = new { report_sha256 = sharedDigest } };
            File.WriteAllText(path + ".provenance.json", JsonSerializer.Serialize(new {
                inputs = new { scope = new { roots = new[] { module } } }, module_origins = origins }));
            File.WriteAllText(path + ".sha256", "fixture");
            File.WriteAllText(path + ".input.attestation", "verified");
            return path;
        }

        static RepositorySnapshot Decode(params RawRepositoryEntry[] entries) =>
            Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(RawRepositorySnapshot.Create(entries))).Snapshot;
    }
}
