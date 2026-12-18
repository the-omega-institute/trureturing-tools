using System.Text;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed class RawLeanReportArtifactTests
{
    private const string Source = "axiom probe : False\n";

    private const string CanonicalReport =
        "{\"modules\": [{\"declarations\": [{\"axioms\": [], \"include_in_statement\": true, "
        + "\"kind\": \"axiom\", \"name\": \"probe\", \"name_key\": \"ns(n0,5:probe)\", "
        + "\"statement_id\": \"sha256:452d97f1469d85ac204ab83dbbb919e19289c28674b14ab9df96586c535b1763\", "
        + "\"type_sha256\": \"sha256:5f53330fdefb1897242ca642a5528fb5eefbf7ae094afd313bb56570e981095a\"}], "
        + "\"imports\": [], \"information_registration_errors\": [], \"module\": \"Trureturing\", "
        + "\"source_path\": \"Trureturing.lean\", \"source_sha256\": "
        + "\"sha256:da33f5efbd5a92bd6c18a7a11a36dfbcd0ac00fbe05c267a85dec98370deadd4\"}], "
        + "\"schema\": \"stratalint-raw-lean-report-v4\"}\n";

    [Fact]
    public void PublicationReaderCrossesBufferBoundariesAndBindsExactBytes()
    {
        var bytes = Encoding.UTF8.GetBytes(CanonicalReport.Replace(
            "\"information_registration_errors\": []",
            "\"information_registration_errors\": [\"" + new string('x', 400_000) + "\"]",
            StringComparison.Ordinal));
        using var input = new MemoryStream(bytes);
        var snapshot = Snapshot();
        var read = RawLeanReportArtifact.ReadForPublication(input, snapshot, out var digest);

        Assert.Equal(RawLeanReportArtifact.ContentAddress(bytes), digest);
        Assert.Equal(bytes, RawLeanReportArtifact.Write(snapshot, read).ToArray());
    }

    [Fact]
    public void PublicationReaderRejectsInvalidBytesAndModuleCoverage()
    {
        var module = CanonicalReport["{\"modules\": [".Length..CanonicalReport.IndexOf("], \"schema\":", StringComparison.Ordinal)];
        foreach (var invalid in new[]
        {
            CanonicalReport.TrimEnd(),
            CanonicalReport.Replace("\"declarations\": ", "\"declarations\":", StringComparison.Ordinal),
            CanonicalReport.Replace(module, "", StringComparison.Ordinal),
            CanonicalReport.Replace(module, module + ", " + module, StringComparison.Ordinal),
            CanonicalReport + " ",
        })
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(invalid));
            Assert.Throws<FormatException>(() => RawLeanReportArtifact.ReadForPublication(input, Snapshot(), out _));
        }
    }

    [Fact]
    public void ReportRoundTripPreservesDeclarationsAndRegistrationEvidence()
    {
        const string templates = "{\"inventory\": [], \"records\": [], \"registered\": [], \"schema_version\": 1}";
        const string registrationError = "fixture registration error";
        var bytes = Encoding.UTF8.GetBytes(CanonicalReport.Replace("\"information_registration_errors\": [], ",
            $"\"information_registration_errors\": [\"{registrationError}\"], \"information_templates\": {templates}, ",
            StringComparison.Ordinal));
        var snapshot = Snapshot();
        var read = RawLeanReportArtifact.Read(bytes, snapshot);
        var file = read.Files.Single().Value;
        Assert.Equal(templates, file.InformationTemplates!.Value.GetRawText());
        Assert.Equal(registrationError, Assert.Single(file.InformationRegistrationErrors!.Value));
        Assert.Equal("probe", Assert.Single(file.Declarations).Name);
        Assert.Equal(bytes, RawLeanReportArtifact.Write(snapshot, read).ToArray());
    }

    [Fact]
    public void PreviousReportFormatIsRejected()
    {
        // The strict reader accepts only the current extraction format.
        var previous = CanonicalReport.Replace("stratalint-raw-lean-report-v4",
            "stratalint-raw-lean-report-v3", StringComparison.Ordinal);
        Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(previous), Snapshot()));
    }

    [Fact]
    public void ScopedSchemaIsReadOnlyThroughTheScopedConsumer()
    {
        var snapshot = Snapshot();
        var scope = LeanReportScope.Create(snapshot, [RepoPath.CreateKnown("Trureturing.lean")]);
        var scoped = CanonicalReport.Replace(
            "stratalint-raw-lean-report-v4",
            "stratalint-scoped-lean-report-v2",
            StringComparison.Ordinal).Replace("\"imports\": []", "\"imports\": [\"Init\"]", StringComparison.Ordinal);

        var report = RawLeanReportArtifact.ReadForScope(
            Encoding.UTF8.GetBytes(scoped), scope);

        Assert.True(report.IsScoped);
        Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(scoped), snapshot));
    }

    [Fact]
    public void ProtectedRowsReuseStatementIdentityAndKeepNamedMaterialAddressed()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "scoped.json");
        var contents = "statement-v1(test)";
        WriteMaterialFixture(path, contents);
        var singleton = File.ReadAllText(path)
            .Replace("\"imports\": []", "\"imports\": [\"Init\"]", StringComparison.Ordinal);
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(singleton)));
        var scoped = singleton.Replace(RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedFactSchema,
            StringComparison.Ordinal);
        File.WriteAllText(path, scoped);
        var selection = Path.Combine(temporary.Path, "protected.json");
        var scope = LeanReportScope.Create(Snapshot(), [RepoPath.CreateKnown("Trureturing.lean")]);
        const string variable = "STRATALINT_REPORT_FACT_SELECTION";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            File.WriteAllText(selection, System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "lean-report-fact-selection-v1", rows = new Dictionary<string, string> { ["Trureturing"] = sha }
            }));
            Environment.SetEnvironmentVariable(variable, selection);
            var report = RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true);
            Assert.Equal(contents, report.Files.Single().Value.Declarations.Single().LoadTypeRepresentation());
            File.WriteAllText(path, scoped.Replace("\"name\": \"probe\"", "\"name\": \"altered\"", StringComparison.Ordinal));
            Assert.Throws<FormatException>(() => RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
            File.WriteAllText(path, scoped);
            Environment.SetEnvironmentVariable(variable, null);
            Assert.Throws<FormatException>(() => RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("material")]
    [InlineData("statement")]
    [InlineData("imports")]
    public void ScopedReportRejectsInvalidMembersSourcesMaterialsAndImports(string defect)
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "scoped.json");
        WriteMaterialFixture(path, "statement-v1(test)");
        var bytes = File.ReadAllText(path).Replace(RawLeanReportArtifact.Schema,
            RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal)
            .Replace("\"imports\": []", "\"imports\": [\"Init\"]", StringComparison.Ordinal);
        var snapshot = Snapshot();
        switch (defect)
        {
            case "missing":
                bytes = "{\"modules\": [], \"schema\": \"stratalint-scoped-lean-report-v2\"}\n";
                File.Delete(RawLeanReportArtifact.MaterialsPath(path));
                using (var archive = ZipFile.Open(RawLeanReportArtifact.MaterialsPath(path), ZipArchiveMode.Create)) { }
                break;
            case "stale":
                snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
                    RawRepositorySnapshot.Create([RawRepositoryEntry.FromText("Trureturing.lean", Source + "-- changed\n")]))).Snapshot;
                break;
            case "material":
                File.WriteAllBytes(RawLeanReportArtifact.MaterialsPath(path), [0xff]);
                break;
            case "statement":
                bytes = bytes.Replace("sha256:452d97f1469d85ac204ab83dbbb919e19289c28674b14ab9df96586c535b1763",
                    "sha256:" + new string('0', 64), StringComparison.Ordinal);
                break;
            case "imports":
                bytes = bytes.Replace("\"imports\": [\"Init\"]", "\"imports\": [\"Init\", \"Mathlib\"]", StringComparison.Ordinal);
                break;
        }
        File.WriteAllText(path, bytes);
        var scope = LeanReportScope.Create(snapshot, [RepoPath.CreateKnown("Trureturing.lean")]);

        if (defect == "missing")
        {
            var exception = Assert.Throws<FormatException>(() =>
                RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
            Assert.Contains("Raw Lean report is missing modules: Trureturing", exception.Message, StringComparison.Ordinal);
        }
        else
            Assert.ThrowsAny<Exception>(() => RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
    }

    [Fact]
    public void ScopedReportRequiresIndependentNonemptyResolvableTargets()
    {
        Assert.Throws<ArgumentException>(() => LeanReportScope.Create(Snapshot(), []));
        Assert.Throws<InvalidOperationException>(() => LeanReportScope.Create(Snapshot(), [RepoPath.CreateKnown("D5/Missing.lean")]));
    }

    [Fact]
    public void ScopeIncludesRefutationClaimInputsAndTheirImports()
    {
        var fixture = UtilityAdmissionTestSupport.InstanceFixture(
            "kind=certified-instance; basis=refutes=gid:D5/S0/Carrier/Claim.claim; "
            + "result=D5/S0/Carrier/Ring.refuted_law; claim=D5/S0/Carrier/Claim.claim");
        fixture.Files["D5/S0/Carrier/Claim.lean"] = "import D5.S0.Carrier.ClaimSupport\ndef claim : Prop := False\n";
        fixture.Files["D5/S0/Carrier/ClaimSupport.lean"] = "def support : Nat := 0\n";
        fixture.Files["D5/S0/Carrier/Sibling.lean"] = "def sibling : Nat := 0\n";
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            UtilityAdmissionTestSupport.Raw(fixture.Files))).Snapshot;

        var scope = LeanReportScope.Create(snapshot, [RepoPath.CreateKnown(RuleFixture.RingPath)]);

        Assert.Contains(RepoPath.CreateKnown("D5/S0/Carrier/Claim.lean"), scope.Paths);
        Assert.Contains(RepoPath.CreateKnown("D5/S0/Carrier/ClaimSupport.lean"), scope.Paths);
        Assert.DoesNotContain(RepoPath.CreateKnown("D5/S0/Carrier/Sibling.lean"), scope.Paths);
    }

    [Fact]
    public void ScopeIncludesTargetUtilityInputsAndImportsWithoutFollowingDependencyConsumers()
    {
        var fixture = UtilityAdmissionTestSupport.InstanceFixture(
            "kind=numeric-reduction; basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; "
            + "premises=D5/S0/Carrier/Premise.fact");
        fixture.Files[RuleFixture.ValuesBindingPath] = fixture.Files[RuleFixture.ValuesBindingPath]
            .Replace("   anchors: []\n", "   anchors: []\n   utility: kind=checker; "
                + "basis=consumer=D5/S0/Carrier/Sibling.sibling; instance=D5/S0/Carrier/Sibling.sibling\n",
                StringComparison.Ordinal)
            .Replace("def fixtureValue", "import D5.S0.Carrier.ConsumerSupport\n\ndef fixtureValue", StringComparison.Ordinal);
        fixture.Files["D5/S0/Carrier/ConsumerSupport.lean"] = "def support := 0\n";
        fixture.Files["D5/S0/Carrier/Premise.lean"] = "def fact := 0\n";
        fixture.Files["D5/S0/Carrier/Sibling.lean"] = "def sibling := 0\n";
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            UtilityAdmissionTestSupport.Raw(fixture.Files))).Snapshot;

        var scope = LeanReportScope.Create(snapshot, [RepoPath.CreateKnown(RuleFixture.RingPath)]);

        Assert.Contains(RepoPath.CreateKnown(RuleFixture.ValuesBindingPath), scope.Paths);
        Assert.Contains(RepoPath.CreateKnown("D5/S0/Carrier/ConsumerSupport.lean"), scope.Paths);
        Assert.Contains(RepoPath.CreateKnown("D5/S0/Carrier/Premise.lean"), scope.Paths);
        Assert.DoesNotContain(RepoPath.CreateKnown("D5/S0/Carrier/Sibling.lean"), scope.Paths);
        fixture.Files.Remove("D5/S0/Carrier/Premise.lean");
        var missing = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            UtilityAdmissionTestSupport.Raw(fixture.Files))).Snapshot;
        Assert.Throws<InvalidOperationException>(() =>
            LeanReportScope.Create(missing, [RepoPath.CreateKnown(RuleFixture.RingPath)]));
    }

    [Fact]
    public void CanonicalReportFeedsLeanFileReportAndTheExistingStatementWriter()
    {
        var snapshot = Snapshot();

        var report = RawLeanReportArtifact.Read(
            Encoding.UTF8.GetBytes(CanonicalReport),
            snapshot);

        Assert.True(RepoPath.TryCreate("Trureturing.lean", out var path));
        var file = Assert.Single(report.Files).Value;
        var declaration = Assert.Single(file.Declarations);
        Assert.Equal("probe", declaration.Name);
        Assert.Equal(
            "sha256:5f53330fdefb1897242ca642a5528fb5eefbf7ae094afd313bb56570e981095a",
            declaration.StatementTypeAddress);
        var statement = Assert.Single(CanonicalStatementWriter.DeclarationStatementIds(path, file));
        Assert.Equal(
            "sha256:452d97f1469d85ac204ab83dbbb919e19289c28674b14ab9df96586c535b1763",
            statement.StatementId.Value);
        Assert.Contains(
            "material source",
            Assert.Throws<InvalidDataException>(() => _ = declaration.LoadTypeRepresentation()).Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StatementIdentityPreservesEscapingAcrossStringChunks()
    {
        var value = new string('a', 65535) + "🌍\b\f\r\n\t\\\"<>&\u2028\u2029";
        var declaration = new LeanDeclaration("probe", "theorem", value, []);
        var expected = Trureturing.Truth.StructuredCanonicalWriter.WriteJson(
            System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                declaration_name_key = "probe",
                kind = "theorem",
                module_path = "Trureturing.lean",
                schema = "declaration-statement-v1",
                statement_material = value,
            }));

        Assert.Equal(FrozenContentHash.Compute(FrozenHashDomains.Statement, expected.AsSpan()),
            CanonicalStatementWriter.DeclarationStatementId(RepoPath.CreateKnown("Trureturing.lean"), declaration));
    }

    [Fact]
    public void StatementIdentitySupportsMaterialBeyondSingleJsonStringLimit()
    {
        var declaration = new LeanDeclaration("probe", "theorem", new string('x', 134217728), []);

        Assert.Equal("sha256:83714a491db201c9df4f16c82c0fcbeda982b868c3c3d58da56b2a672fe073da",
            CanonicalStatementWriter.DeclarationStatementId(RepoPath.CreateKnown("Trureturing.lean"), declaration));
    }

    [Fact]
    public void WriterIsByteStableAndUsesTheStructuredCanonicalJsonShape()
    {
        var snapshot = Snapshot();
        var report = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
        {
            ["Trureturing.lean"] = new(
                [],
                [new LeanDeclaration("probe", "axiom", "statement-v1(test)", [])
                {
                    NameKey = "ns(n0,5:probe)",
                }]),
        });

        var first = RawLeanReportArtifact.Write(snapshot, report);
        var second = RawLeanReportArtifact.Write(snapshot, report);

        var actual = Encoding.UTF8.GetString(first.AsSpan());
        Assert.True(
            string.Equals(CanonicalReport, actual, StringComparison.Ordinal),
            $"expected:\n{CanonicalReport}\nactual:\n{actual}");
        Assert.True(first.AsSpan().SequenceEqual(second.AsSpan()));
        Assert.Matches("^sha256:[0-9a-f]{64}$", RawLeanReportArtifact.ContentAddress(first.AsSpan()));

        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        RawLeanReportArtifact.WriteFile(path, snapshot, report);
        var fromDisk = RawLeanReportArtifact.ReadFile(path, snapshot);
        Assert.Equal(
            "statement-v1(test)",
            fromDisk.Files.Single().Value.Declarations.Single().LoadTypeRepresentation());

        var materialArchive = RawLeanReportArtifact.MaterialsPath(path);
        var replacementArchive = materialArchive + ".replacement";
        // Keep loaded archives immutable; publish corrupt fixtures by replacement
        // just as report producers replace a completed material archive.
        File.Copy(materialArchive, replacementArchive);
        using (var archive = ZipFile.Open(replacementArchive, ZipArchiveMode.Update))
        {
            var entry = Assert.Single(archive.Entries);
            var name = entry.FullName;
            entry.Delete();
            var replacement = archive.CreateEntry(name, CompressionLevel.SmallestSize);
            using var writer = new StreamWriter(
                replacement.Open(), new UTF8Encoding(false), leaveOpen: false);
            writer.Write("statement-v1(tampered)");
        }
        File.Move(replacementArchive, materialArchive, overwrite: true);
        var tampered = RawLeanReportArtifact.ReadFile(path, snapshot);
        Assert.Contains(
            "hash",
            Assert.Throws<InvalidDataException>(() =>
                _ = tampered.Files.Single().Value.Declarations.Single().LoadTypeRepresentation()).Message,
            StringComparison.OrdinalIgnoreCase);
        File.Copy(materialArchive, replacementArchive);
        using (var archive = ZipFile.Open(replacementArchive, ZipArchiveMode.Update))
        {
            Assert.Single(archive.Entries).Delete();
        }
        File.Move(replacementArchive, materialArchive, overwrite: true);
        var missingReport = RawLeanReportArtifact.ReadFile(path, snapshot);
        var missingMaterial = missingReport.Files.Single().Value.Declarations.Single();
        Assert.Contains(
            "missing",
            Assert.Throws<InvalidDataException>(() => missingMaterial.LoadTypeRepresentation()).Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal("statement-v1(test)",
            fromDisk.Files.Single().Value.Declarations.Single().LoadTypeRepresentation());
    }

    [Fact]
    public void MaterialBundleIsOneArchiveAndItsAbsenceFailsOnFirstMaterialUse()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var snapshot = Snapshot();
        var report = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
        {
            ["Trureturing.lean"] = new(
                [],
                [new LeanDeclaration("probe", "axiom", "statement-v1(test)", [])
                {
                    NameKey = "ns(n0,5:probe)",
                }]),
        });

        RawLeanReportArtifact.WriteFile(path, snapshot, report);

        var archive = RawLeanReportArtifact.MaterialsPath(path);
        Assert.True(File.Exists(archive), $"material archive is absent: {archive}");
        Assert.False(Directory.Exists(archive), $"material bundle is still a directory: {archive}");
        File.Delete(archive);
        var reportFromMissingArchive = RawLeanReportArtifact.ReadFile(path, snapshot);
        var declaration = reportFromMissingArchive.Files.Single().Value.Declarations.Single();
        var exception = Assert.Throws<InvalidDataException>(() => declaration.LoadTypeRepresentation());
        Assert.Contains("material archive", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullMaterialValidationDoesNotPopulateTheDemandReadCache()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var address = WriteMaterialFixture(path, "statement-v1(test)");
        var read = RawLeanReportArtifact.OpenStatementMaterialSource(path, [address, address]);

        // Inspect reachable material directly: GC timing and machine speed must
        // not decide whether full validation retains every expanded string.
        var archive = read.Target!;
        ValidateAllMaterials(archive);
        var cache = MaterialCache(archive);
        Assert.Empty(cache);

        var value = read(address);
        Assert.Equal("statement-v1(test)", value);
        Assert.Same(value, read(address));
        Assert.Single(cache);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedValidationChecksSharedMaterialWithoutForcingDemandReads(bool invalidSecondIdentity)
    {
        const string sourcePath = "Trureturing.lean";
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "scoped.json");
        // The first byte of the supplementary scalar ends the first input chunk.
        var value = new string('a', 65535) + "🌍\b\f\r\n\t\\\"<>&\u2028\u2029" + new string('z', 65536);
        var first = new LeanDeclaration("first", "theorem", value, []);
        var second = new LeanDeclaration("second", "def", value, []) { IncludeInStatement = false };
        var snapshot = Snapshot();
        RawLeanReportArtifact.WriteFile(path, snapshot, LeanAxiomReport.Create(
            new Dictionary<string, LeanFileReport> { [sourcePath] = new(["Init"], [first, second]) }));
        var bytes = File.ReadAllText(path).Replace(RawLeanReportArtifact.Schema,
            RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal);
        var target = RepoPath.CreateKnown(sourcePath);
        if (invalidSecondIdentity)
        {
            bytes = bytes.Replace(CanonicalStatementWriter.DeclarationStatementId(target, second),
                CanonicalStatementWriter.DeclarationStatementId(target, first), StringComparison.Ordinal);
        }
        File.WriteAllText(path, bytes);
        var scope = LeanReportScope.Create(snapshot, [target]);

        if (invalidSecondIdentity)
        {
            var exception = Assert.Throws<InvalidDataException>(() =>
                RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
            Assert.Contains("statement identity does not match material: Trureturing.lean:second",
                exception.Message, StringComparison.Ordinal);
            return;
        }

        var report = RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true);
        var declarations = report.Files[target].Declarations;
        Assert.All(declarations, declaration => Assert.False(DeclarationMaterial(declaration)!.IsValueCreated));
        Assert.Equal(value, declarations[0].LoadTypeRepresentation());
        Assert.Same(declarations[0].LoadTypeRepresentation(), declarations[1].LoadTypeRepresentation());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileReaderReturnsTheExactBytesValidatedBeforeTheFileChanges(bool validateMaterials)
    {
        const string material = "statement-v1(∀ α, Ω𝒪😀)";
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        WriteMaterialFixture(path, material);
        var expected = File.ReadAllBytes(path);
        var previousReading = RawLeanReportArtifact.Reading.Value;
        var readingCount = 0;
        RawLeanReportArtifact.Reading.Value = () =>
        {
            readingCount++;
            File.WriteAllText(path, "{}\n");
        };
        try
        {
            var report = RawLeanReportArtifact.ReadFile(path, Snapshot(), out var rawBytes, validateMaterials);

            Assert.Equal(1, readingCount);
            Assert.Equal(expected, rawBytes.ToArray());
            Assert.Equal("{}\n", File.ReadAllText(path));
            var declaration = Assert.Single(Assert.Single(report.Files).Value.Declarations);
            Assert.Equal("probe", declaration.Name);
            Assert.Equal(material, declaration.LoadTypeRepresentation());
            Assert.Same(declaration.LoadTypeRepresentation(), declaration.LoadTypeRepresentation());
        }
        finally
        {
            RawLeanReportArtifact.Reading.Value = previousReading;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileReaderWithBytesPreservesTheOriginalMalformedBytesWhenValidationThrows(bool validateMaterials)
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var expected = Encoding.UTF8.GetBytes("{\"modules\":");
        File.WriteAllBytes(path, expected);
        var originalException = Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.ReadFile(path, Snapshot(), validateMaterials));
        var previousReading = RawLeanReportArtifact.Reading.Value;
        RawLeanReportArtifact.Reading.Value = () => File.WriteAllText(path, "{}\n");
        try
        {
            System.Collections.Immutable.ImmutableArray<byte> rawBytes = default;
            var exception = Assert.Throws<FormatException>(() =>
                RawLeanReportArtifact.ReadFile(path, Snapshot(), out rawBytes, validateMaterials));

            Assert.Equal("Raw Lean report is not valid JSON.", exception.Message);
            Assert.Equal(originalException.Message, exception.Message);
            Assert.Equal(originalException.InnerException!.GetType(), exception.InnerException!.GetType());
            Assert.Equal(expected, rawBytes.ToArray());
            Assert.Equal("{}\n", File.ReadAllText(path));
        }
        finally
        {
            RawLeanReportArtifact.Reading.Value = previousReading;
        }
    }

    [Theory]
    [InlineData("canonical", false)]
    [InlineData("canonical", true)]
    [InlineData("snapshot", false)]
    [InlineData("snapshot", true)]
    [InlineData("scope", false)]
    [InlineData("scope", true)]
    public void FileReaderWithBytesPreservesStrictFullReportValidation(string defect, bool validateMaterials)
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        WriteMaterialFixture(path, "statement-v1(test)");
        var snapshot = Snapshot();
        switch (defect)
        {
            case "canonical":
                File.WriteAllText(path, " " + File.ReadAllText(path));
                break;
            case "snapshot":
                snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
                    RawRepositorySnapshot.Create([RawRepositoryEntry.FromText("Trureturing.lean", Source + "\n")]))).Snapshot;
                break;
            case "scope":
                File.WriteAllText(path, File.ReadAllText(path).Replace(
                    RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal));
                break;
        }

        Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.ReadFile(path, snapshot, out _, validateMaterials));
    }

    [Fact]
    public void FileReaderWithBytesPreservesLazyAndEagerMaterialValidation()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        WriteMaterialFixture(path, "statement-v1(test)");
        var expected = File.ReadAllBytes(path);
        File.Delete(RawLeanReportArtifact.MaterialsPath(path));

        var report = RawLeanReportArtifact.ReadFile(path, Snapshot(), out var rawBytes, validateMaterials: false);
        Assert.Equal(expected, rawBytes.ToArray());
        var declaration = Assert.Single(Assert.Single(report.Files).Value.Declarations);
        Assert.Throws<InvalidDataException>(() => declaration.LoadTypeRepresentation());
        System.Collections.Immutable.ImmutableArray<byte> failedBytes = default;
        Assert.Throws<InvalidDataException>(() =>
            RawLeanReportArtifact.ReadFile(path, Snapshot(), out failedBytes, validateMaterials: true));
        Assert.Equal(expected, failedBytes.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaterialValidationPreservesUnicodeAndLazyReads(bool validateMaterials)
    {
        const string material = "statement-v1(∀ α, Ω𝒪😀)";
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        WriteMaterialFixture(path, material);

        var report = RawLeanReportArtifact.ReadFile(path, Snapshot(), validateMaterials);
        var declaration = Assert.Single(Assert.Single(report.Files).Value.Declarations);
        Assert.Equal(material, declaration.LoadTypeRepresentation());
        Assert.Same(declaration.LoadTypeRepresentation(), declaration.LoadTypeRepresentation());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaterialReaderAcceptsAnArchiveLargerThanTheManagedArrayLimit(bool validateMaterials)
    {
        const string material = "statement-v1(∀ α, Ω𝒪😀)";
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var address = WriteMaterialFixture(path, material);
        var materials = RawLeanReportArtifact.MaterialsPath(path);
        using (var output = File.Create(materials))
        {
            // A sparse prefix exercises both the 2 GiB array boundary and
            // ZIP64 offsets without writing gigabytes of fixture content.
            output.Position = (long)uint.MaxValue + 1;
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            var entry = archive.CreateEntry("sha256/" + address[7..]);
            using var destination = entry.Open();
            destination.Write(Encoding.UTF8.GetBytes(material));
        }
        Assert.True(new FileInfo(materials).Length > uint.MaxValue);

        var report = RawLeanReportArtifact.ReadFile(path, Snapshot(), validateMaterials);
        var declaration = Assert.Single(Assert.Single(report.Files).Value.Declarations);
        Assert.Equal(material, declaration.LoadTypeRepresentation());
        Assert.Same(declaration.LoadTypeRepresentation(), declaration.LoadTypeRepresentation());
    }

    [Fact]
    public void MaterialReaderKeepsTheOpenedArchiveAfterItsPathIsReplaced()
    {
        const string first = "statement-v1(first)";
        const string second = "statement-v1(second Ω)";
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var firstAddress = WriteMaterialFixture(path, first);
        var secondAddress = WriteMaterialFixture(Path.Combine(temporary.Path, "second.json"), second);
        var materials = RawLeanReportArtifact.MaterialsPath(path);
        using (var archive = ZipFile.Open(materials, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("sha256/" + secondAddress[7..]);
            using var destination = entry.Open();
            destination.Write(Encoding.UTF8.GetBytes(second));
        }
        var read = RawLeanReportArtifact.OpenStatementMaterialSource(path, [firstAddress, secondAddress]);
        Assert.Equal(first, read(firstAddress));

        File.Move(materials, materials + ".previous");
        File.WriteAllBytes(materials, [0xff]);

        Assert.Equal(second, read(secondAddress));
        Assert.Equal(first, read(firstAddress));
    }

    [Fact]
    public void InvalidMaterialArchiveReleasesItsFileHandle()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        var address = WriteMaterialFixture(path, "statement-v1(test)");
        var materials = RawLeanReportArtifact.MaterialsPath(path);
        using (var archive = ZipFile.Open(materials, ZipArchiveMode.Update))
            archive.CreateEntry("sha256/" + address[7..]);

        Assert.Throws<InvalidDataException>(() =>
            RawLeanReportArtifact.ReadFile(path, Snapshot(), validateMaterials: true));

        using var exclusive = new FileStream(materials, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.CanRead);
    }

    [Theory]
    [InlineData("hash", "hash mismatch")]
    [InlineData("utf8", "strict UTF-8")]
    [InlineData("utf8-incomplete", "strict UTF-8")]
    [InlineData("missing", "missing")]
    [InlineData("extra", "unreferenced")]
    [InlineData("duplicate", "duplicate")]
    [InlineData("address", "malformed")]
    [InlineData("truncated", "invalid")]
    public void FullMaterialValidationRejectsCorruptionBeforeAnyDemandRead(string corruption, string diagnostic)
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "raw-lean-report.json");
        WriteMaterialFixture(path, "statement-v1(test)");
        var materials = RawLeanReportArtifact.MaterialsPath(path);
        if (corruption == "truncated")
        {
            var bytes = TemporaryFileSystem.File.ReadAllBytes(materials);
            File.WriteAllBytes(materials, bytes[..^8]);
        }
        else
        {
            using var archive = ZipFile.Open(materials, ZipArchiveMode.Update);
            var entry = Assert.Single(archive.Entries);
            var name = entry.FullName;
            if (corruption is "hash" or "utf8" or "utf8-incomplete" or "missing" or "address") entry.Delete();
            if (corruption != "missing")
            {
                var replacement = archive.CreateEntry(corruption switch
                {
                    "extra" => "sha256/" + new string('0', 64),
                    "address" => "sha256/not-an-address",
                    _ => name,
                });
                using var stream = replacement.Open();
                stream.Write(corruption switch
                {
                    "utf8" => [0xff],
                    "utf8-incomplete" => [0xf0, 0x9f, 0x8c],
                    _ => Encoding.UTF8.GetBytes("statement-v1(changed)"),
                });
            }
        }

        var exception = Assert.Throws<InvalidDataException>(() =>
            RawLeanReportArtifact.ReadFile(path, Snapshot(), validateMaterials: true));
        Assert.Contains(diagnostic, exception.ToString(), StringComparison.OrdinalIgnoreCase);

        var scoped = File.ReadAllText(path).Replace(RawLeanReportArtifact.Schema,
            RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal)
            .Replace("\"imports\": []", "\"imports\": [\"Init\"]", StringComparison.Ordinal);
        File.WriteAllText(path, scoped);
        var scope = LeanReportScope.Create(Snapshot(), [RepoPath.CreateKnown("Trureturing.lean")]);
        exception = Assert.Throws<InvalidDataException>(() =>
            RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true));
        Assert.Contains(diagnostic, exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReaderRejectsSemanticallyValidButNoncanonicalJsonBytes()
    {
        var noncanonical = CanonicalReport.Replace(": ", ":", StringComparison.Ordinal);

        var exception = Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(noncanonical), Snapshot()));

        Assert.Contains("canonical", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("", "0x0a", "end-of-file")]
    [InlineData("\n ", "end-of-file", "0x20")]
    public void ReaderReportsCanonicalMismatchAtEndOfDocument(string suffix, string expected, string actual)
    {
        var body = CanonicalReport.TrimEnd('\n');
        var bytes = Encoding.UTF8.GetBytes(body + suffix);
        var mismatch = Encoding.UTF8.GetByteCount(body) + (suffix.Length == 0 ? 0 : 1);
        var exception = Assert.Throws<FormatException>(() => RawLeanReportArtifact.Read(bytes, Snapshot()));
        Assert.Contains($"byte {mismatch}: expected {expected}, actual {actual}.", exception.Message);
    }

    [Fact]
    public void ReaderRejectsAReportWhoseSourceHashDoesNotMatchTheSnapshot()
    {
        var raw = RawRepositorySnapshot.Create(new[]
        {
            RawRepositoryEntry.FromText("Trureturing.lean", "axiom changed : False\n"),
        });
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;

        var exception = Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(CanonicalReport), snapshot));

        Assert.Contains("source hash", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReaderRejectsAPoisonedCachedModuleWhoseKeyWasIncorrectlyReused()
    {
        var poisoned = CanonicalReport.Replace(
            "da33f5efbd5a92bd6c18a7a11a36dfbcd0ac00fbe05c267a85dec98370deadd4",
            "0a33f5efbd5a92bd6c18a7a11a36dfbcd0ac00fbe05c267a85dec98370deadd4",
            StringComparison.Ordinal);

        var exception = Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(poisoned), Snapshot()));

        Assert.Contains("source hash", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReaderRejectsACachedReportMissingAManagedModule()
    {
        var raw = RawRepositorySnapshot.Create(new[]
        {
            RawRepositoryEntry.FromText("Trureturing.lean", Source),
            RawRepositoryEntry.FromText("D5/Extra.lean", "def extra : Nat := 1\n"),
        });
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;

        var exception = Assert.Throws<FormatException>(() =>
            RawLeanReportArtifact.Read(Encoding.UTF8.GetBytes(CanonicalReport), snapshot));

        Assert.Contains("module", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StandaloneLeanInspectorWritesAConsumerAcceptedArtifact()
    {
        const string unicodeSource = "def term𝒪φ : Nat := 1\n";
        using var repository = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(repository.Path, "lakefile.toml"),
            "name = \"producer_probe\"\nversion = \"0.1.0\"\ndefaultTargets = [\"Trureturing\"]\n\n[[lean_lib]]\nname = \"Trureturing\"\n",
            new UTF8Encoding(false));
        File.Copy(Path.Combine(TestRepositoryLayout.FindRoot(), "lean-toolchain"),
            Path.Combine(repository.Path, "lean-toolchain"));
        var raw = RawRepositorySnapshot.Create(new[]
        {
            RawRepositoryEntry.FromText("Trureturing.lean", unicodeSource),
        });
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
        var report = new StandaloneLeanInspectorTests.TestLeanReportProducer(repository.Path).Inspect(snapshot);
        Assert.Contains(
            report.Files.Single().Value.Declarations,
            declaration => declaration.Name == "term𝒪φ");
    }

    // Fixed CLR member access keeps the observed object and operations explicit;
    // it neither discovers members nor dispatches through a reflection wrapper.
    private const string MaterialArchiveType =
        "StrataLint.Engine.RawLeanReportArtifact+StatementMaterialArchive, StrataLint.Engine";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ValidateAll")]
    private static extern void ValidateAllMaterials([UnsafeAccessorType(MaterialArchiveType)] object archive);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "material")]
    private static extern ref ConcurrentDictionary<string, Lazy<string>> MaterialCache(
        [UnsafeAccessorType(MaterialArchiveType)] object archive);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "typeMaterial")]
    private static extern ref Lazy<string>? DeclarationMaterial(LeanDeclaration declaration);

    private static string WriteMaterialFixture(string path, string material)
    {
        var declaration = new LeanDeclaration("probe", "axiom", material, [])
        {
            NameKey = "ns(n0,5:probe)",
        };
        RawLeanReportArtifact.WriteFile(path, Snapshot(), LeanAxiomReport.Create(
            new Dictionary<string, LeanFileReport> { ["Trureturing.lean"] = new([], [declaration]) }));
        return declaration.StatementTypeAddress;
    }

    private static RepositorySnapshot Snapshot()
    {
        var raw = RawRepositorySnapshot.Create(new[]
        {
            RawRepositoryEntry.FromText("Trureturing.lean", Source),
        });
        return Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
    }

}
