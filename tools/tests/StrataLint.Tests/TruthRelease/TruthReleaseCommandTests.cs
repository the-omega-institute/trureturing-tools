using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.Scribe;
using Trureturing.Truth;
using static StrataLint.TestSupport.FrozenLedgerTestData;

namespace StrataLint.Tests;

public sealed partial class TruthReleaseCommandTests
{
    private const string ProducerCommit = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string ProducerRepository = "the-omega-institute/trureturing-tools";
    private const string BlueprintGid = "D5/S3/Midline/GoldenSpectralMarker";
    private const string Toolchain = "leanprover/lean4:v4.24.0\n";
    private const string Manifest =
        "{\"packages\":[{\"name\":\"mathlib\",\"rev\":\"4444444444444444444444444444444444444444\"}],\"version\":\"1.1.0\"}\n";

    [Fact]
    public void CommandProducesAndVerifiesAllFiveArtifactsEndToEnd()
    {
        using var fixture = CreateFixture();
        File.Delete(fixture.ReportPath + ".materials.zip");
        using var output = new TemporaryDirectory();
        using var dagDirectory = new TemporaryDirectory();
        var dagPath = Path.Combine(dagDirectory.Path, "DAG.md");
        var (exitCode, console) = Run(fixture, output.Path, ["--commit-on-protected-dev", "true", "--dag-output", dagPath]);

        Assert.True(exitCode == 0, console.Error);
        Assert.Equal(string.Empty, console.Error);
        var digest = Assert.Single(
            console.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            static part => part.StartsWith("release_digest=", StringComparison.Ordinal))
            ["release_digest=".Length..].TrimEnd();
        var verified = TruthReleaseVerification.Verify(output.Path, digest);
        var graph = verified.ReadTruthGraph();
        var export = verified.ReadTruthExport();

        Assert.Equal(2, graph.Truth.Nodes.Count(static node => node.State == "closed"));
        Assert.Single(graph.Truth.Edges);
        Assert.Equal(2, export.Nodes.Length);
        Assert.Equal(fixture.SourceCommit, export.SourceCommit);
        Assert.Equal(fixture.SourceTree, export.SourceTree);
        Assert.Equal("the-omega-institute/trureturing", verified.Manifest.Source.SourceRepo);
        Assert.Empty(verified.Manifest.Trust.RequiredChecks);
        Assert.Equal(ProducerRepository, verified.Manifest.Producer.PackageRepo);
        Assert.Equal(ProducerCommit, verified.Manifest.Producer.PackageCommit);
        Assert.Equal(fixture.ReportBytes.ToArray(), File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.RawLeanReportFileName)));
        Assert.Equal(fixture.UnannotatedDag.ToArray(), File.ReadAllBytes(dagPath));
        Assert.Equal(5, verified.Manifest.Artifacts.GetType().GetProperties().Length);
        Assert.False(File.Exists(Path.Combine(output.Path, "echo-residual-summary.md")));
        Assert.False(File.Exists(Path.Combine(output.Path, "frozen-ledger-head.json")));
        using (var manifest = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.ManifestFileName))))
        {
            Assert.Equal("truth-release-scheduled", manifest.RootElement.GetProperty("schema").GetString());
        }
        using (var sourceSnapshot = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.SourceSnapshotFileName))))
        {
            Assert.Equal("source-snapshot", sourceSnapshot.RootElement.GetProperty("schema").GetString());
            Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dagPath))),
                sourceSnapshot.RootElement.GetProperty("dag_md_sha256").GetString());
            Assert.False(sourceSnapshot.RootElement.TryGetProperty("residual_frontier_sha256", out _));
            Assert.False(sourceSnapshot.RootElement.TryGetProperty("frozen_ledger_head_hash", out _));
            Assert.False(sourceSnapshot.RootElement.TryGetProperty("frozen_ledger_sequence", out _));
        }
        using (var index = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.BlueprintIndexFileName))))
        {
            var entry = Assert.Single(index.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(BlueprintGid, entry.GetProperty("gid").GetString());
            Assert.Equal("data",
                entry.GetProperty("filemap").GetProperty("source").GetProperty("kind").GetString());
            Assert.Equal("generated",
                entry.GetProperty("filemap").GetProperty("projection").GetProperty("kind").GetString());
        }
        Assert.Equal(0, fixture.MutableLeanReportSource.CallCount);
    }

    [Fact]
    public void PublicationUsesRecordedMembershipWithoutRepeatingFrozenAdmission()
    {
        using var fixture = CreateFixture(mismatchedFrozenState: true);
        using var output = new TemporaryDirectory();

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments());

        Assert.True(exitCode == 0, console.Error);
        var publication = TruthReleasePublicationReader.Read(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.PublicationFileName)));
        var verified = TruthReleasePublicationVerification.Verify(output.Path, publication);
        var export = verified.ReadTruthExport();
        var dependency = Assert.Single(export.Nodes, node => node.RepoPath == PathFor("Dependency"));
        Assert.Equal("frozen", dependency.FreezeStatus);
        var declaration = Assert.Single(dependency.Declarations);
        Assert.Equal(Declaration("dependency").NameKey, declaration.DeclarationNameKey);
        Assert.NotEqual("sha256:" + new string('0', 64), declaration.StatementId);
        Assert.Null(declaration.Libraries);
        Assert.Null(declaration.Axioms);
        Assert.Null(declaration.OmegaOnlyAxiomFree);
        Assert.All(verified.ReadTruthGraph().Truth.Nodes, node => Assert.Null(node.OmegaOnlyAxiomFreeDeclarations));
    }

    [Fact]
    public void PublicationProjectsMatchingFrozenAnnotationsAndMarksOnlyQualifiedDeclarations()
    {
        using var fixture = CreateFixture(annotatedFrozenState: true);
        using var output = new TemporaryDirectory();
        using var dagDirectory = new TemporaryDirectory();
        var dagPath = Path.Combine(dagDirectory.Path, "DAG.md");
        var (exitCode, console) = Run(fixture, output.Path, [.. GreenTrustArguments(), "--dag-output", dagPath]);

        Assert.True(exitCode == 0, console.Error);
        var publication = TruthReleasePublicationReader.Read(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.PublicationFileName)));
        var verified = TruthReleasePublicationVerification.Verify(output.Path, publication);
        var export = verified.ReadTruthExport();
        var node = Assert.Single(export.Nodes, node => node.RepoPath == BlueprintGid + ".lean");
        Assert.Contains("propext", node.NodeAxiomClosure);
        Assert.Single(node.PrerequisiteFrozenNodeIds);
        var rows = node.Declarations.ToDictionary(row => row.DeclarationNameKey);
        var omega = Row("qualified");
        Assert.Equal(new[] { "OmegaInit", "OmegaMath" }, omega.Libraries!.Value);
        Assert.Empty(omega.Axioms!.Value);
        Assert.True(omega.OmegaOnlyAxiomFree);
        Assert.Equal(new[] { "OmegaMath" }, Row("axiomatic").Libraries!.Value);
        Assert.Equal(new[] { "propext" }, Row("axiomatic").Axioms!.Value);
        Assert.Equal(new[] { "Mathlib", "OmegaMath" }, Row("external").Libraries!.Value);
        Assert.Empty(Row("external").Axioms!.Value);
        Assert.Empty(Row("bare").Libraries!.Value);
        Assert.Empty(Row("bare").Axioms!.Value);
        Assert.Equal(new[] { "OmegaMath" }, Row("libraries_only").Libraries!.Value);
        Assert.Null(Row("libraries_only").Axioms);
        Assert.Null(Row("axioms_only").Libraries);
        Assert.Empty(Row("axioms_only").Axioms!.Value);
        foreach (var name in new[] { "golden_spectral_marker", "wrong_kind" })
        {
            Assert.Null(Row(name).Libraries);
            Assert.Null(Row(name).Axioms);
        }
        Assert.Equal(8, rows.Count);
        Assert.Equal(omega, Assert.Single(rows.Values, row => row.OmegaOnlyAxiomFree is true));

        var graph = verified.ReadTruthGraph();
        Assert.Equal("module-import", graph.Provenance.DependencyGranularity);
        Assert.Single(graph.Truth.Edges);
        var graphNode = Assert.Single(graph.Truth.Nodes, node => node.RepoPath == BlueprintGid + ".lean");
        Assert.Equal(new TruthGraphDeclaration(omega.DeclarationNameKey, omega.Kind, omega.StatementId),
            Assert.Single(graphNode.OmegaOnlyAxiomFreeDeclarations!.Value));
        var markdown = File.ReadAllLines(dagPath);
        Assert.Contains("「仅 Omega · 零公理」 reflects the last frozen measurement for the declaration and statement pin. "
            + "A later proof edit can retain that pin.", markdown);
        Assert.Equal("  - `qualified` (theorem) 「仅 Omega · 零公理」",
            Assert.Single(markdown, line => line.EndsWith("「仅 Omega · 零公理」", StringComparison.Ordinal)));

        TruthExportDeclaration Row(string name) => rows[Declaration(name).NameKey];
    }

    [Fact]
    public void PublicationPreservesPairedTetrahedronMixedAndLegacyMeasurements()
    {
        using var fixture = CreateFixture(pairedFrozenState: true);
        using var output = new TemporaryDirectory();
        using var dagDirectory = new TemporaryDirectory();
        var dagPath = Path.Combine(dagDirectory.Path, "DAG.md");
        var (exitCode, console) = Run(fixture, output.Path, [.. GreenTrustArguments(), "--dag-output", dagPath]);
        Assert.True(exitCode == 0, console.Error);
        var publication = TruthReleasePublicationReader.Read(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.PublicationFileName)));
        var verified = TruthReleasePublicationVerification.Verify(output.Path, publication);
        var node = Assert.Single(verified.ReadTruthExport().Nodes, node => node.RepoPath == TetrahedronPath);
        var tetrahedron = Assert.Single(node.Declarations, row => row.DeclarationNameKey == TetrahedronDeclaration().NameKey);
        Assert.Equal(new[] { "Init", "OmegaMath" }, tetrahedron.Libraries!.Value);
        Assert.Equal(new[] { "propext" }, tetrahedron.Axioms!.Value);
        Assert.Null(tetrahedron.OmegaOnlyAxiomFree);
        var strict = Assert.IsType<StrictOmegaMeasurement>(tetrahedron.StrictOmega);
        Assert.Equal(TetrahedronDeclaration().StatementTypeAddress, strict.OfficialStatementTypeAddress);
        Assert.NotEqual(strict.OfficialStatementTypeAddress, strict.StatementTypeAddress);
        Assert.Equal(new[] { "OmegaInit", "OmegaMath" }, strict.Libraries);
        Assert.Empty(strict.Axioms);
        var mixed = Assert.Single(node.Declarations, row => row.DeclarationNameKey == Declaration("mixed").NameKey);
        Assert.Equal(new[] { "Classical.choice", "Quot.sound", "propext" }, mixed.Axioms!.Value);
        Assert.Equal(new[] { "Mathlib", "OmegaMathlib" }, mixed.StrictOmega!.Libraries);
        Assert.Equal(new[] { "propext" }, mixed.StrictOmega.Axioms);
        var legacy = Assert.Single(node.Declarations, row => row.DeclarationNameKey == Declaration("legacy").NameKey);
        Assert.Null(legacy.StrictOmega);
        Assert.True(legacy.OmegaOnlyAxiomFree);
        var graphNode = Assert.Single(verified.ReadTruthGraph().Truth.Nodes, node => node.RepoPath == TetrahedronPath);
        Assert.Equal(2, graphNode.StrictOmegaDeclarations!.Value.Length);
        Assert.Equal(legacy.DeclarationNameKey, Assert.Single(graphNode.OmegaOnlyAxiomFreeDeclarations!.Value).DeclarationNameKey);
        var markdown = File.ReadAllText(dagPath);
        Assert.Contains("no_rational_bloch_tetrahedral_triangle", markdown);
        Assert.Contains("official axioms `[\"propext\"]`", markdown);
        Assert.Contains("strict Omega backend axioms `[]`", markdown);
        Assert.Contains("strict Omega backend libraries `[\"Mathlib\",\"OmegaMathlib\"]`", markdown);
    }

    [Fact]
    public void PublicationDoesNotProjectPairedMeasurementsFromAStaleModuleStatementPin()
    {
        using var fixture = CreateFixture(pairedFrozenState: true, stalePair: true);
        using var output = new TemporaryDirectory();
        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments());
        Assert.True(exitCode == 0, console.Error);
        var publication = TruthReleasePublicationReader.Read(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.PublicationFileName)));
        var verified = TruthReleasePublicationVerification.Verify(output.Path, publication);
        var node = Assert.Single(verified.ReadTruthExport().Nodes, node => node.RepoPath == TetrahedronPath);
        Assert.All(node.Declarations, declaration => Assert.Null(declaration.StrictOmega));
        Assert.Null(Assert.Single(verified.ReadTruthGraph().Truth.Nodes, node => node.RepoPath == TetrahedronPath).StrictOmegaDeclarations);
    }

    [Fact]
    public void PublicationRejectsACrossedOfficialStatementAddress()
    {
        using var fixture = CreateFixture(pairedFrozenState: true, crossedPair: true);
        using var output = new TemporaryDirectory();
        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments());
        Assert.Equal(2, exitCode);
        Assert.Contains("strict_omega official statement address", console.Error);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [Fact]
    public void IssuanceRejectsMalformedArgumentsWithoutReadingTheRepository()
    {
        var gateway = new FakeRepositoryGateway(RawChangeSet.Create([]), RawRepositorySnapshot.Create([]), null);

        Assert.Equal(1, global::StrataLint.Cli.TruthReleaseCommand.Run(gateway, []).ExitCode);
        Assert.Equal(0, gateway.ReadCount);
    }

    [Fact]
    public void MissingPrecomputedReportFailsClosedWithoutWritingABundle()
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();
        File.Delete(fixture.ReportPath);

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments());

        Assert.Equal(2, exitCode);
        Assert.Contains("TRUTH_RELEASE_INVALID", console.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [Fact]
    public void MissingTrustInputFailsClosedWithoutWritingABundle()
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();

        var (exitCode, console) = Run(fixture, output.Path, []);

        Assert.Equal(1, exitCode);
        Assert.Contains("--commit-on-protected-dev true|false", console.Error, StringComparison.Ordinal);
        Assert.Contains("--required-check NAME=CONCLUSION", console.Error, StringComparison.Ordinal);
        Assert.Contains("--scribe-pack FILE --scribe-pack-digest HEX64", console.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [Fact]
    public void MissingScribePackFailsClosedWithoutWritingABundle()
    {
        using var fixture = CreateFixture();
        using var output = new TemporaryDirectory();

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments(), []);

        Assert.Equal(2, exitCode);
        Assert.Contains("--scribe-pack FILE --scribe-pack-digest HEX64", console.Error,
            StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(output.Path));
    }

    [Fact]
    public void DigestionReceiptIntegrityFailureDoesNotBlockVerifiedLeanRelease()
    {
        using var fixture = Fixture.Create(receiptIntegrityMismatch: true);
        using var output = new TemporaryDirectory();

        var (exitCode, console) = Run(fixture, output.Path, GreenTrustArguments());

        Assert.True(exitCode == 0, console.Error);
        Assert.Empty(console.Error);
        var publication = TruthReleasePublicationReader.Read(File.ReadAllBytes(
            Path.Combine(output.Path, TruthReleaseBundleWriter.PublicationFileName)));
        var verified = TruthReleasePublicationVerification.Verify(output.Path, publication);
        Assert.Equal(2, verified.ReadTruthExport().Nodes.Length);
        Assert.False(File.Exists(Path.Combine(output.Path, "echo-residual-summary.md")));
    }

    [Fact]
    public void StreamedProvenanceProducesTheSameBundleAsAFullRevisionWithLargeDigestionBodies()
    {
        using var fixture = CreateFixture(largeDigestionBodies: true);
        using var streamedOutput = new TemporaryDirectory();
        using var fullOutput = new TemporaryDirectory();
        var projectedEnvironment = new ProductionCliEnvironment(fixture.RepositoryRoot,
            fixture.Gateway, fixture.MutableLeanReportSource, null);
        var fullEnvironment = new ProductionCliEnvironment(fixture.RepositoryRoot,
            new FullSnapshotGateway(fixture.Gateway), fixture.MutableLeanReportSource,
            new FakeScribeEmissionVerifier(VerifiedScribeEmissions.Empty));

        var streamed = Run(fixture, streamedOutput.Path, GreenTrustArguments(), environment: projectedEnvironment);
        var full = Run(fixture, fullOutput.Path, GreenTrustArguments(), environment: fullEnvironment);

        Assert.True(streamed.ExitCode == 0, streamed.Console.Error);
        Assert.True(full.ExitCode == 0, full.Console.Error);
        var expectedFiles = Directory.GetFiles(fullOutput.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedFiles, Directory.GetFiles(streamedOutput.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var path in expectedFiles)
            Assert.Equal(File.ReadAllBytes(Path.Combine(fullOutput.Path, path!)), File.ReadAllBytes(Path.Combine(streamedOutput.Path, path!)));
    }

    private static (int ExitCode, BufferedConsole Console) Run(
        Fixture fixture,
        string outputDirectory,
        IReadOnlyList<string> trustArguments,
        IReadOnlyList<string>? extraArguments = null,
        ICliEnvironment? environment = null)
    {
        var console = new BufferedConsole();
        var arguments = new List<string>
        {
            "truth-release",
            "--out", outputDirectory,
            "--candidate-lean-report", fixture.ReportPath,
            "--producer-package-commit", ProducerCommit,
            "--produced-at", "2026-08-23T00:00:00Z",
        };
        arguments.AddRange(trustArguments);
        string? generatedPack = null;
        if (extraArguments is not null)
        {
            arguments.AddRange(extraArguments);
        }
        else
        {
            generatedPack = Path.Combine(Path.GetTempPath(), $"scribe-pack-{Guid.NewGuid():N}.zip");
            var digest = ScribeResourcePack.Write(generatedPack, PackDefinitions(fixture)).TotalSha256;
            arguments.AddRange(PackArguments(generatedPack, digest));
        }

        try
        {
            var exitCode = CliApplication.Run(arguments, environment ?? fixture.Environment, console);
            return (exitCode, console);
        }
        finally
        {
            if (generatedPack is not null && File.Exists(generatedPack)) File.Delete(generatedPack);
        }
    }

    private static string[] GreenTrustArguments() =>
    [
        "--commit-on-protected-dev", "true",
        "--required-check", "engineering=success",
        "--required-check", "current=success",
    ];

    private static Fixture CreateFixture(bool receiptIntegrityMismatch = false, bool productionVerifier = false,
        bool additionalLocalSource = false, bool largeDigestionBodies = false, bool mismatchedFrozenState = false,
        bool annotatedFrozenState = false, bool pairedFrozenState = false, bool crossedPair = false, bool stalePair = false,
        string? snapshotToolchain = null, string? snapshotManifest = null)
    {
        var repositoryRoot = TestRepositoryLayout.FindRoot();
        var blueprintSourcePath = $"Blueprint/{BlueprintGid}.scribe.cs";
        var blueprintProjectionPath = $"Blueprint/{BlueprintGid}.md";
        var formalPath = BlueprintGid + ".lean";
        var dependencyPath = PathFor("Dependency");
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lean-toolchain"] = snapshotToolchain ?? Toolchain,
            ["lakefile.toml"] = "[package]\nname = \"fixture\"\n",
            ["lake-manifest.json"] = snapshotManifest ?? Manifest,
            [formalPath] = File.ReadAllText(Path.Combine(repositoryRoot, formalPath), Encoding.UTF8),
            [dependencyPath] = "theorem dependency : True := by trivial\n",
            [blueprintSourcePath] = File.ReadAllText(
                Path.Combine(repositoryRoot, blueprintSourcePath), Encoding.UTF8),
            [blueprintProjectionPath] = File.ReadAllText(
                Path.Combine(repositoryRoot, blueprintProjectionPath), Encoding.UTF8),
            ["Golden/Projection/statement-projection-pilot-v1.json"] = File.ReadAllText(
                Path.Combine(
                    repositoryRoot,
                    "Golden/Projection/statement-projection-pilot-v1.json"),
                Encoding.UTF8),
            ["Golden/Projection/statement-projection-expansion-v1.json"] = File.ReadAllText(
                Path.Combine(
                    repositoryRoot,
                    "Golden/Projection/statement-projection-expansion-v1.json"),
                Encoding.UTF8),
            ["Meta/FILEMAP.toml"] = FileMap(),
            ["Meta/Digestion/backfill/fixture-source/source.toml"] =
                "source_id = \"fixture-source\"\n"
                + "path = \"docs/fixture.md\"\n"
                + "atomizer = \"none\"\n"
                + "genre_registry_check = \"no-registry\"\n"
                + "unregistered_genres = []\n",
            ["docs/fixture.md"] = "# Fixture\n",
        };
        var reports = new Dictionary<string, LeanFileReport>(StringComparer.Ordinal)
        {
            [dependencyPath] = new(
                [],
                [Declaration("dependency")]),
            [formalPath] = new(
                ["D5.S0.Carrier.Dependency"],
                [Declaration("golden_spectral_marker")]),
        };
        if (annotatedFrozenState)
        {
            files[formalPath] = "import D5.S0.Carrier.Dependency\n" + files[formalPath];
            reports[formalPath] = reports[formalPath] with
            {
                Declarations = [.. reports[formalPath].Declarations,
                    Declaration("qualified"), Declaration("axiomatic"), Declaration("external"), Declaration("bare"),
                    Declaration("libraries_only"), Declaration("axioms_only"), Declaration("wrong_kind")],
            };
        }
        if (pairedFrozenState)
        {
            files[TetrahedronPath] = "theorem no_rational_bloch_tetrahedral_triangle : True := by trivial\n"
                + "theorem mixed : True := by trivial\ntheorem legacy : True := by trivial\n";
            reports[TetrahedronPath] = new([], [TetrahedronDeclaration(), Declaration("mixed"), Declaration("legacy")]);
        }
        if (receiptIntegrityMismatch)
        {
            AddReceiptIntegrityMismatch(files);
        }
        if (additionalLocalSource)
        {
            files["Blueprint/D5/S0/Carrier/LocalOnly.scribe.cs"] = "local definition outside the resource pack\n";
            files["Blueprint/D5/S0/Carrier/LocalOnly.md"] = "# Local projection\n";
        }
        var snapshotWithoutLedger = Decode(files);
        var report = LeanAxiomReport.Create(reports);
        if (productionVerifier)
        {
            files[blueprintSourcePath] = """
                using StrataLint.Scribe;

                return DocumentDefinition.Create(
                    ScribeDocument.Create(DefinitionDsl.Header("D5/S3/Midline/GoldenSpectralMarker", "Resource fixture"),
                        Heading.Create("Resource fixture"),
                        DefinitionDsl.Blocks(DefinitionDsl.Paragraph(DefinitionDsl.Text("Body")))),
                    "Blueprint/D5/S3/Midline/GoldenSpectralMarker.scribe.cs");
                """;
            files[blueprintProjectionPath] = Encoding.UTF8.GetString(CanonicalMarkdownWriter.Write(
                SimpleDefinition(BlueprintGid).Document, DeclarationCatalog.Create(report)).AsSpan());
            files["Golden/Projection/statement-projection-pilot-v1.json"] =
                "{\"schema\":\"statement-projection-pilot-fixture-v1\",\"declarations\":[]}";
            files["Golden/Projection/statement-projection-expansion-v1.json"] =
                "{\"schema\":\"statement-projection-expansion-fixture-v1\",\"declarations\":[]}";
        }
        var lean = Assert.IsType<LeanValidationOutcome.Accepted>(
            LeanClosureValidator.Validate(snapshotWithoutLedger, report)).Capability;
        var dag = TruthDagProjectionAssembler.Build(snapshotWithoutLedger, lean);
        if (largeDigestionBodies)
        {
            for (var index = 0; index < 64; index++)
                files[$"Meta/Digestion/backfill/unused{index}/atoms.jsonl"] = new string('x', 8192) + "\n";
            var large = new string('z', 4 * 1024 * 1024);
            files["Meta/Digestion/atoms/sha256/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(large)))] = large;
        }
        var temporary = new TemporaryDirectory();
        var gitRoot = Path.Combine(temporary.Path, "repository");
        Directory.CreateDirectory(gitRoot);
        InitializeGitRepository(gitRoot);
        WriteFiles(gitRoot, files);
        CommitAll(gitRoot, "fixture source");
        var originCommit = GitObject(gitRoot, "HEAD");
        var originTree = GitObject(gitRoot, "HEAD^{tree}");
        var states = LeanTruthStates.Resolve(snapshotWithoutLedger, lean);
        var adjacency = LeanImportAdjacency.Build(snapshotWithoutLedger, lean);
        var realCatalog = Assert.IsType<FrozenMaterialOutcome.Accepted>(
            FrozenContentAddress.Build(
                snapshotWithoutLedger,
                lean,
                states,
                adjacency)).Capability;
        AddLedgerFiles(files, StateFiles(realCatalog));
        if (mismatchedFrozenState)
        {
            var statePath = FrozenStatePath.FromModulePath(RepoPathFor("Dependency")).Value;
            files[statePath] = Encoding.UTF8.GetString(FrozenStateRecord.Encode(StatementId.Create("sha256:" + new string('0', 64)),
                [new FrozenDeclaration(Declaration("dependency").NameKey, "theorem", ["OmegaMath"], [])]).AsSpan());
        }
        if (annotatedFrozenState)
        {
            var material = Assert.Single(realCatalog.ClosedNodes, node => node.RepoPath.Value == formalPath);
            FrozenDeclaration Annotation(string name, ImmutableArray<string>? libraries, ImmutableArray<string>? axioms,
                string kind = "theorem") => new(Declaration(name).NameKey, kind, libraries, axioms);
            var annotations = new[]
            {
                Annotation("qualified", ["OmegaInit", "OmegaMath"], []),
                Annotation("axiomatic", ["OmegaMath"], ["propext"]),
                Annotation("external", ["Mathlib", "OmegaMath"], []),
                Annotation("bare", [], []),
                Annotation("libraries_only", ["OmegaMath"], null),
                Annotation("axioms_only", null, []),
                Annotation("golden_spectral_marker", null, null),
                Annotation("wrong_kind", ["OmegaMath"], [], kind: "def"),
                Annotation("orphan", ["OmegaMath"], []),
            }.OrderBy(row => row.DeclarationNameKey, StringComparer.Ordinal).ToImmutableArray();
            files[FrozenStatePath.FromModulePath(material.RepoPath).Value] = Encoding.UTF8.GetString(
                FrozenStateRecord.Encode(material.StatementId, annotations).AsSpan());
        }
        if (pairedFrozenState)
        {
            var material = Assert.Single(realCatalog.ClosedNodes, node => node.RepoPath.Value == TetrahedronPath);
            var tetrahedron = TetrahedronDeclaration();
            var strictType = CanonicalStatementWriter.StatementTypeAddress("Omega rational Bloch triangle statement");
            var officialType = crossedPair ? strictType : tetrahedron.StatementTypeAddress;
            var mixed = Declaration("mixed");
            var annotations = new[]
            {
                new FrozenDeclaration(tetrahedron.NameKey, tetrahedron.Kind, ["Init", "OmegaMath"], ["propext"],
                    new(tetrahedron.NameKey, tetrahedron.Kind, strictType, officialType, ["OmegaInit", "OmegaMath"], [])),
                new FrozenDeclaration(mixed.NameKey, mixed.Kind, ["Init", "Mathlib", "OmegaMathlib"], ["Classical.choice", "Quot.sound", "propext"],
                    new(mixed.NameKey, mixed.Kind, mixed.StatementTypeAddress, mixed.StatementTypeAddress, ["Mathlib", "OmegaMathlib"], ["propext"])),
                new FrozenDeclaration(Declaration("legacy").NameKey, "theorem", ["OmegaMath"], []),
            }.OrderBy(row => row.DeclarationNameKey, StringComparer.Ordinal).ToImmutableArray();
            var statement = stalePair ? StatementId.Create("sha256:" + new string('0', 64)) : material.StatementId;
            files[FrozenStatePath.FromModulePath(material.RepoPath).Value] = Encoding.UTF8.GetString(
                FrozenStateRecord.Encode(statement, annotations).AsSpan());
        }
        WriteFiles(gitRoot, files.Where(static pair => FrozenStatePath.IsUnderRoot(pair.Key)));
        CommitAll(gitRoot, "fixture frozen state");
        var sourceCommit = GitObject(gitRoot, "HEAD");
        var sourceTree = GitObject(gitRoot, "HEAD^{tree}");
        var gateway = new GitRepositoryGateway(gitRoot);
        var rawRevision = gateway.ReadRevision(sourceCommit);
        var revisionSnapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(
            SnapshotDecoder.Decode(rawRevision)).Snapshot;
        var reportPath = Path.Combine(temporary.Path, "candidate-lean-report.json");
        RawLeanReportArtifact.WriteFile(reportPath, revisionSnapshot, report);
        var reportBytes = ImmutableArray.CreateRange(File.ReadAllBytes(reportPath));
        File.WriteAllText(
            Path.Combine(gitRoot, formalPath),
            "-- mutable working tree bytes must be ignored\n" + files[formalPath],
            new UTF8Encoding(false));
        var mutableSource = new FakeLeanReportSource(null);
        var cli = new ProductionCliEnvironment(
            gitRoot,
            gateway,
            mutableSource,
            productionVerifier ? new ProductionScribeEmissionVerifier()
                : new FakeScribeEmissionVerifier(VerifiedScribeEmissions.Empty));
        return new Fixture(
            temporary,
            cli,
            gateway,
            mutableSource,
            reportPath,
            reportBytes,
            CanonicalDagWriter.Write(dag),
            sourceCommit,
            sourceTree);
    }

    private static void AddReceiptIntegrityMismatch(IDictionary<string, string> files)
    {
        const string sourcePath = "docs/fixture.md";
        const string sourceText = "x";
        var sourceBytes = Encoding.UTF8.GetBytes(sourceText);
        files[sourcePath] = sourceText;
        var id = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        files["Meta/Digestion/atoms/sha256/" + id] = sourceText;
        files[$"Meta/Digestion/backfill/fixture-source/partial-closed/{id}.yaml"] = "malformed: [\n";
    }

    private const string TetrahedronPath = "D5/S3/Quantum/AURICOmega/RationalBlochTetrahedron.lean";

    // Dependency arrays and declaration identity from the issue's official and pre-migration records.
    // The synthetic report uses distinct backend statement materials for the publication-path test.
    private static LeanDeclaration TetrahedronDeclaration() => new(
        "D5.S3.Quantum.AURICOmega.RationalBlochTetrahedron.no_rational_bloch_tetrahedral_triangle",
        "theorem", "Official rational Bloch triangle statement", ["propext"])
    {
        NameKey = "ns(ns(ns(ns(ns(ns(n0,2:D5),2:S3),7:Quantum),10:AURICOmega),24:RationalBlochTetrahedron),38:no_rational_bloch_tetrahedral_triangle)",
    };

    private static LeanDeclaration Declaration(string name) => new(
        name,
        "theorem",
        "True",
        ["propext", "Classical.choice", "Quot.sound"])
    {
        NameKey = $"ns(n0,{name.Length}:{name})",
        IncludeInStatement = true,
    };

    private static RepositorySnapshot Decode(IReadOnlyDictionary<string, string> files) =>
        Assert.IsType<SnapshotDecodeOutcome.Decoded>(
            SnapshotDecoder.Decode(RawSnapshot(files))).Snapshot;

    private static RawRepositorySnapshot RawSnapshot(IReadOnlyDictionary<string, string> files) =>
        RawRepositorySnapshot.Create(files.Select(static pair =>
            RawRepositoryEntry.FromText(pair.Key, pair.Value)));

    private static void InitializeGitRepository(string repositoryRoot)
    {
        TestGit.Run(repositoryRoot, "init");
        TestGit.Run(
            repositoryRoot,
            "config",
            "user.email",
            "truth-release@example.invalid");
        TestGit.Run(
            repositoryRoot,
            "config",
            "user.name",
            "Truth Release Tests");
    }

    private static void WriteFiles(
        string repositoryRoot,
        IEnumerable<KeyValuePair<string, string>> files)
    {
        foreach (var (path, text) in files)
        {
            var destination = Path.Combine(repositoryRoot, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, text, new UTF8Encoding(false));
        }
    }

    private static void CommitAll(string repositoryRoot, string message)
    {
        TestGit.Run(repositoryRoot, "add", ".");
        TestGit.Run(repositoryRoot, "commit", "-m", message);
    }

    private static string GitObject(string repositoryRoot, string revision) =>
        TestGit.Run(repositoryRoot, "rev-parse", revision).Trim();

    private static string FileMap() => TestFileMap.Canonical[
        ..TestFileMap.Canonical.IndexOf("[[files]]", StringComparison.Ordinal)] + """
        [[files]]
        pattern = "Blueprint/**/*.md"
        kind = "generated"
        admission_plane = "content"
        produced_by = "ScribeEmitter"
        consumed_by = ["ScribeEmitter", "reader"]
        verified_by = ["ScribeEmitter"]
        artifact_id = "none"
        runtime_disposition = "committed-source"

        [[files]]
        pattern = "Blueprint/**/*.scribe.cs"
        kind = "data"
        admission_plane = "content"
        produced_by = "none"
        consumed_by = ["ScribeEmitter"]
        verified_by = ["ScribeCompiler"]
        artifact_id = "none"
        runtime_disposition = "committed-source"
        """ + "\n";

    private sealed class Fixture(
        TemporaryDirectory temporary,
        ProductionCliEnvironment environment,
        GitRepositoryGateway gateway,
        FakeLeanReportSource mutableLeanReportSource,
        string reportPath,
        ImmutableArray<byte> reportBytes,
        ImmutableArray<byte> unannotatedDag,
        string sourceCommit,
        string sourceTree) : IDisposable
    {
        internal static Fixture Create(bool receiptIntegrityMismatch = false) =>
            CreateFixture(receiptIntegrityMismatch);

        internal ProductionCliEnvironment Environment { get; } = environment;

        internal string RepositoryRoot => Path.Combine(temporary.Path, "repository");

        internal GitRepositoryGateway Gateway { get; } = gateway;

        internal FakeLeanReportSource MutableLeanReportSource { get; } = mutableLeanReportSource;

        internal string ReportPath { get; set; } = reportPath;

        internal ImmutableArray<byte> ReportBytes { get; } = reportBytes;

        internal ImmutableArray<byte> UnannotatedDag { get; } = unannotatedDag;

        internal string SourceCommit { get; } = sourceCommit;

        internal string SourceTree { get; } = sourceTree;

        public void Dispose() => temporary.Dispose();
    }

    private sealed class FullSnapshotGateway(IRepositoryGateway inner) : IRepositoryGateway
    {
        public AdmissionTopologyOutcome InspectAdmissionTopology() => inner.InspectAdmissionTopology();
        public PreparedRepository Prepare(string? protectedBase) => inner.Prepare(protectedBase);
        public FrozenRevisionIdentity ResolveCurrentRevision() => inner.ResolveCurrentRevision();
        public RawRepositorySnapshot ReadCurrent() => inner.ReadCurrent();
        public RawRepositorySnapshot ReadCurrent(IReadOnlyList<string> paths) => inner.ReadCurrent(paths);
        public IReadOnlyList<string> SearchCurrentPaths(IReadOnlyList<string> paths) => inner.SearchCurrentPaths(paths);
        public RawRepositorySnapshot ReadRevision(string revision) => inner.ReadRevision(revision);
        public RawRepositorySnapshot ReadRevisionProjection(string revision, Func<string, bool> readContents,
            Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
        {
            var snapshot = inner.ReadRevision(revision);
            foreach (var entry in snapshot.Entries)
                observeContentDigest?.Invoke(entry.Path, SHA256.HashData(entry.Bytes.AsSpan()));
            return snapshot;
        }
        public RawChangeSet ReadCurrentChanges() => inner.ReadCurrentChanges();
        public RawChangeSet ReadChanges(string revision) => inner.ReadChanges(revision);
    }
}
