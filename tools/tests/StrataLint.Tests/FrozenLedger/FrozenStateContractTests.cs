using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;
using Trureturing.Truth;

namespace StrataLint.Tests;

public sealed class FrozenStateContractTests
{
    private const string Path = "Golden/Frozen/state/D5/S0/Carrier/Probe.lean.json";
    private const string Pin = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Sl008CurrentAuthorizationPrecedesLeanEvenWithoutPins()
    {
        var fixture = new RuleFixture();
        var selection = CurrentRuleSelection.Create(
            RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), ["SL-008"]);
        SingleRuleEvaluation Check(string ledger)
        {
            fixture.Files[HeartsAuthorizationLedger.Path] = ledger;
            var data = fixture.Build();
            return RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(8),
                CurrentRuleContext.CreateWithoutLean(data.Current, data.Policy, null, selection));
        }

        var finding = Assert.Single(Check(HeartsAuthorizationLedger.Header + "invalid\n").Diagnostics);
        Assert.Equal(HeartsAuthorizationLedger.Path, finding.Path);
        Assert.Equal("Hearts authorization ledger row must have exactly four columns.", finding.Message);
        Assert.Throws<InvalidOperationException>(() => Check(HeartsAuthorizationLedger.Header));
    }

    [Fact]
    public void Sl008CurrentResolvesBeforeFirstPathOnlyForNonemptySelection()
    {
        var snapshot = new RuleFixture().Build().Current;
        var incomplete = AcceptedLeanClosure.CreateWithoutReport();
        var bad = new RepositoryFile(RepoPath.CreateKnown(FrozenStatePath.Root + "invalid"), [], "");
        Assert.Empty(RepositoryRules.FrozenStates(snapshot, incomplete, []));
        Assert.Throws<KeyNotFoundException>(() => RepositoryRules.FrozenStates(snapshot, incomplete, [bad]));
    }

    [Fact]
    public void Sl008CurrentScopedSelectionChecksRecordsAndExistenceBeforeSkippingOwner()
    {
        var fixture = new RuleFixture();
        fixture.Files[HeartsAuthorizationLedger.Path] = "invalid";
        var snapshot = fixture.Build().Current;
        var scoped = AcceptedLeanClosure.Create(LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>()));
        var bytes = FrozenStateRecord.Encode(StatementId.Create(Pin));
        var outside = new RepositoryFile(FrozenStatePath.FromModulePath(RepoPath.CreateKnown(RuleFixture.RingPath)),
            bytes, isOpaque: false, gitBlobOid: null);
        var missing = new RepositoryFile(RepoPath.CreateKnown(Path), bytes, isOpaque: false, gitBlobOid: null);
        var findings = RepositoryRules.FrozenStates(snapshot, scoped, [outside, File("bad"), missing, File("{}\n")]);
        Assert.Equal(new[]
        {
            "record must be one JSON line terminated by exactly one LF",
            "module D5/S0/Carrier/Probe.lean does not exist",
            "record keys must be exactly {statement_id, declarations}",
        }, findings.Select(finding => finding.Message));
    }

    [Fact]
    public void Sl008CurrentMissingStateRendersDefaultClosed()
    {
        var path = RepoPath.CreateKnown("Reg/D5/Owner.lean");
        var snapshot = RepositorySnapshot.Create(ImmutableDictionary<RepoPath, RepositoryFile>.Empty
            .Add(path, new RepositoryFile(path, [], "")));
        var pin = new RepositoryFile(FrozenStatePath.FromModulePath(path), FrozenStateRecord.Encode(StatementId.Create(Pin)),
            isOpaque: false, gitBlobOid: null);
        var finding = Assert.Single(RepositoryRules.FrozenStates(snapshot, AcceptedLeanClosure.CreateWithoutReport(), [pin]));
        Assert.Equal("module Reg/D5/Owner.lean has TruthState=Closed, expected Closed", finding.Message);
    }

    [Fact]
    public void Sl008CurrentKeepsInventoryStatementAndPinErrorsInOrder()
    {
        const string module = "D5/S0/Carrier/Probe.lean";
        const string key = "ns(n0,1:x)";
        var fixture = new RuleFixture();
        fixture.Files[module] = "theorem probe : True := by trivial\n";
        var report = new LeanFileReport([], [new LeanDeclaration("probe", "theorem", "True", [])
            { NameKey = "ns(n0,5:probe)" }]);
        fixture.Reports[module] = report;
        var data = fixture.Build();
        var strict = new StrictOmegaMeasurement(key, "theorem", Pin, Pin, [], []);
        var record = File(Encoding.UTF8.GetString(FrozenStateRecord.Encode(StatementId.Create(Pin),
            [new(key, "theorem", [], [], strict)]).AsSpan()));
        var actual = FrozenContentAddress.ComputeModuleStatementId(RepoPath.CreateKnown(module), report);
        var findings = RepositoryRules.FrozenStates(data.Current, data.Lean, [record]);
        Assert.Equal(new[]
        {
            $"selector {module} declaration list mismatch with current report",
            $"strict_omega official statement address does not match current report: {key}",
            $"selector {module} pin mismatch: stored={Pin} actual={actual.Value}",
        }, findings.Select(finding => finding.Message));
    }

    [Fact]
    public void Sl008CurrentPropagatesPinProducerFormatExceptionAndRecovers()
    {
        var owner = RepoPath.CreateKnown("D5/S0/Carrier/Probe.lean");
        var snapshot = RepositorySnapshot.Create(ImmutableDictionary<RepoPath, RepositoryFile>.Empty
            .Add(owner, new RepositoryFile(owner, [], "")));
        var failure = new FormatException("statement material unavailable");
        // No precomputed ID, so the statement writer must request the lazy material.
        var declaration = new LeanDeclaration("probe", "theorem", Pin, null!, [], () => throw failure)
            { NameKey = "ns(n0,5:probe)" };
        var record = File(Encoding.UTF8.GetString(FrozenStateRecord.Encode(StatementId.Create(Pin)).AsSpan()));
        ImmutableArray<RuleFinding> Check(LeanFileReport report) => RepositoryRules.FrozenStates(snapshot,
            AcceptedLeanClosure.Create(LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
            {
                [owner.Value] = report,
            })), [record]);

        Assert.Same(failure, Assert.Throws<FormatException>(() => Check(new([], [declaration]))));
        Assert.Contains("pin mismatch", Assert.Single(Check(new([], []))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StrictStateSchemaRejectsSingleFieldRecord()
    {
        Assert.Throws<FormatException>(() => FrozenStateRecordLoader.Load(File($"{{\"statement_id\":\"{Pin}\"}}\n")));
    }

    [Fact]
    public void StrictStateSchemaAcceptsOnlyStatementAndSortedDeclarations()
    {
        var text = $"{{\"statement_id\":\"{Pin}\",\"declarations\":[{{\"declaration_name_key\":\"ns(n0,5:probe)\",\"kind\":\"theorem\"}}]}}\n";
        Assert.Equal(Pin, FrozenStateRecordLoader.Load(File(text)).StatementId.Value);
    }

    [Theory]
    [InlineData("axiom")]
    [InlineData("constructor")]
    [InlineData("def")]
    [InlineData("inductive")]
    [InlineData("opaque")]
    [InlineData("quotient")]
    [InlineData("recursor")]
    [InlineData("theorem")]
    public void StrictStateSchemaAcceptsEveryProducerDeclarationKind(string kind)
    {
        var text = $"{{\"statement_id\":\"{Pin}\",\"declarations\":[{{\"declaration_name_key\":\"ns(n0,5:probe)\",\"kind\":\"{kind}\"}}]}}\n";

        var record = FrozenStateRecordLoader.Load(File(text));

        Assert.Equal(new FrozenDeclaration("ns(n0,5:probe)", kind), Assert.Single(record.Declarations));
        Assert.Equal(Encoding.UTF8.GetBytes(text), FrozenStateRecord.Encode(record.StatementId, record.Declarations).ToArray());
    }

    [Theory]
    [InlineData("quot")]
    [InlineData("definition")]
    [InlineData("unknown")]
    public void StrictStateSchemaRejectsUnsupportedDeclarationKind(string kind)
    {
        var text = $"{{\"statement_id\":\"{Pin}\",\"declarations\":[{{\"declaration_name_key\":\"ns(n0,5:probe)\",\"kind\":\"{kind}\"}}]}}\n";

        Assert.Throws<FormatException>(() => FrozenStateRecordLoader.Load(File(text)));
    }

    [Theory]
    [InlineData("[{\"declaration_name_key\":\"ns(n0,1:b)\",\"kind\":\"theorem\"},{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\"}]")]
    [InlineData("[{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\"},{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\"}]")]
    [InlineData("[{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\",\"statement_id\":\"unused\"}]")]
    [InlineData("[{\"declaration_name_key\":\"broken\",\"kind\":\"theorem\"}]")]
    public void StrictStateSchemaRejectsUnorderedDuplicateOrExtraDeclarationFields(string declarations)
    {
        Assert.Throws<FormatException>(() => FrozenStateRecordLoader.Load(File(
            $"{{\"statement_id\":\"{Pin}\",\"declarations\":{declarations}}}\n")));
    }

    [Fact]
    public void StateWriterProducesTheClosedSchema()
    {
        using var temporary = new TemporaryDirectory();
        Assert.True(FrozenStateWriter.Write(temporary.Path, RepoPath.CreateKnown("D5/S0/Carrier/Probe.lean"), StatementId.Create(Pin)));
        var wire = System.IO.File.ReadAllText(System.IO.Path.Combine(temporary.Path, Path));
        Assert.Equal($"{{\"statement_id\":\"{Pin}\",\"declarations\":[]}}\n", wire);
    }

    [Fact]
    public void LegacyAndMeasuredDeclarationsRoundTripWithDistinctEmptyAndOmittedSets()
    {
        var text = $"{{\"statement_id\":\"{Pin}\",\"declarations\":["
            + "{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\"},"
            + "{\"declaration_name_key\":\"ns(n0,1:b)\",\"kind\":\"theorem\",\"libraries\":[],\"axioms\":[]},"
            + "{\"declaration_name_key\":\"ns(n0,1:c)\",\"kind\":\"theorem\",\"libraries\":[\"Init\",\"Mathlib\"],\"axioms\":[\"propext\"]}]}\n";
        var record = FrozenStateRecordLoader.Load(File(text));
        Assert.Null(record.Declarations[0].Libraries);
        Assert.Null(record.Declarations[0].Axioms);
        Assert.Empty(record.Declarations[1].Libraries!.Value);
        Assert.Empty(record.Declarations[1].Axioms!.Value);
        Assert.Equal(Encoding.UTF8.GetBytes(text), FrozenStateRecord.Encode(record.StatementId, record.Declarations).ToArray());
    }

    [Fact]
    public void PairedRecordRoundTripsFullOfficialAndEmptyStrictAxiomArrays()
    {
        const string key = "ns(n0,1:a)";
        using var temporary = new TemporaryDirectory();
        var strict = new StrictOmegaMeasurement(key, "theorem", Pin, "sha256:" + new string('b', 64),
            ["OmegaInit", "OmegaMath"], []);
        var declarations = ImmutableArray.Create(new FrozenDeclaration(key, "theorem", ["Init", "OmegaMath"],
            ["Classical.choice", "Quot.sound", "propext"], strict), new FrozenDeclaration("ns(n0,1:b)", "theorem"));
        var module = RepoPath.CreateKnown("D5/S0/Carrier/Probe.lean");
        Assert.True(FrozenStateWriter.Write(temporary.Path, module, StatementId.Create(Pin), declarations));
        var text = System.IO.File.ReadAllText(System.IO.Path.Combine(temporary.Path, Path));
        var read = FrozenStateRecordLoader.Load(File(text));
        var measured = read.Declarations[0];
        Assert.Equal(declarations[0].Axioms!.Value.ToArray(), measured.Axioms!.Value.ToArray());
        Assert.Equal(strict.StatementTypeAddress, measured.StrictOmega!.StatementTypeAddress);
        Assert.Equal(strict.OfficialStatementTypeAddress, measured.StrictOmega.OfficialStatementTypeAddress);
        Assert.Equal(strict.Libraries.ToArray(), measured.StrictOmega.Libraries.ToArray());
        Assert.Empty(measured.StrictOmega.Axioms);
        Assert.Null(read.Declarations[1].StrictOmega);
        Assert.False(FrozenStateWriter.Write(temporary.Path, module, read.StatementId, read.Declarations));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("kind")]
    [InlineData("address")]
    [InlineData("official-address")]
    [InlineData("missing-axioms")]
    [InlineData("extra-field")]
    [InlineData("null-libraries")]
    [InlineData("duplicate-axioms")]
    [InlineData("unadmitted-axiom")]
    [InlineData("missing-primary")]
    public void RejectsInvalidPairedRecords(string defect)
    {
        const string key = "ns(n0,1:a)";
        var strict = new StrictOmegaMeasurement(key, "theorem", Pin, Pin, ["OmegaMath"], []);
        var canonical = FrozenStateRecord.Encode(StatementId.Create(Pin), [new(key, "theorem", [], [], strict)]);
        var root = System.Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString(canonical.AsSpan()))!;
        var declaration = root["declarations"]![0]!.AsObject();
        var nested = declaration["strict_omega"]!.AsObject();
        switch (defect)
        {
            case "name": nested["declaration_name_key"] = "ns(n0,1:b)"; break;
            case "kind": nested["kind"] = "def"; break;
            case "address": nested["statement_type_address"] = "sha256:bad"; break;
            case "official-address": nested["official_statement_type_address"] = "sha256:bad"; break;
            case "missing-axioms": nested.Remove("axioms"); break;
            case "extra-field": nested["replayed"] = true; break;
            case "null-libraries": nested["libraries"] = null; break;
            case "unadmitted-axiom": nested["axioms"] = new System.Text.Json.Nodes.JsonArray("sorryAx"); break;
            case "duplicate-axioms": nested["axioms"] = new System.Text.Json.Nodes.JsonArray("propext", "propext"); break;
            case "missing-primary": declaration.Remove("axioms"); break;
        }
        Assert.Throws<FormatException>(() => FrozenStateRecordLoader.Load(File(root.ToJsonString() + "\n")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStateChecksPairedOfficialStatementAddress(bool stale)
    {
        var fixture = new RuleFixture();
        const string module = "D5/S0/Carrier/Probe.lean";
        fixture.Files[module] = "theorem probe : True := by trivial\n";
        var declaration = new LeanDeclaration("probe", "theorem", "True", ["propext"]) { NameKey = "ns(n0,5:probe)" };
        var report = new LeanFileReport([], [declaration]);
        fixture.Reports[module] = report;
        var pin = FrozenContentAddress.ComputeModuleStatementId(RepoPath.CreateKnown(module), report);
        var strict = new StrictOmegaMeasurement(declaration.NameKey, declaration.Kind, Pin,
            stale ? Pin : declaration.StatementTypeAddress, ["OmegaMath"], []);
        fixture.Files[Path] = Encoding.UTF8.GetString(FrozenStateRecord.Encode(pin,
            [new(declaration.NameKey, declaration.Kind, ["Init", "OmegaMath"], ["propext"], strict)]).AsSpan());
        var result = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(8), fixture.Build(RawChangeSet.Create([Path])));
        if (stale)
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains("strict_omega official statement address", StringComparison.Ordinal));
        else
            Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("\"libraries\":null")]
    [InlineData("\"libraries\":[\"OmegaInit\",\"OmegaInit\"]")]
    [InlineData("\"libraries\":[\"OmegaMath\",\"OmegaInit\"]")]
    [InlineData("\"libraries\":[0]")]
    [InlineData("\"axioms\":[\"Classical.choice\",\"Quot.sound\",\"propext\"]")]
    [InlineData("\"axioms\":[\"sorryAx\"]")]
    [InlineData("\"axioms\":[],\"libraries\":[]")]
    public void RejectsNoncanonicalAnnotations(string optional)
    {
        var text = $"{{\"statement_id\":\"{Pin}\",\"declarations\":[{{\"declaration_name_key\":\"ns(n0,1:a)\",\"kind\":\"theorem\",{optional}}}]}}\n";
        Assert.Throws<FormatException>(() => FrozenStateRecordLoader.Load(File(text)));
    }

    [Fact]
    public void CurrentStateAllowsAgedMeasurements()
    {
        var fixture = new RuleFixture();
        const string module = "D5/S0/Carrier/Probe.lean";
        fixture.Files[module] = "theorem probe : True := by trivial\n";
        var report = new LeanFileReport([], [new LeanDeclaration("probe", "theorem", "True", ["propext"])
            { NameKey = "ns(n0,5:probe)" }]);
        fixture.Reports[module] = report;
        var pin = FrozenContentAddress.ComputeModuleStatementId(RepoPath.CreateKnown(module), report);
        fixture.Files[Path] = Encoding.UTF8.GetString(FrozenStateRecord.Encode(pin,
            [new("ns(n0,5:probe)", "theorem", ["Mathlib"], [])]).AsSpan());
        Assert.Empty(RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(8),
            fixture.Build(RawChangeSet.Create([Path]))).Diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStateChecksPinAndDeclarationInventoryIndependently(bool wrongPin)
    {
        var fixture = new RuleFixture();
        const string module = "D5/S0/Carrier/Probe.lean";
        fixture.Files[module] = "theorem probe : True := by trivial\n";
        fixture.Reports[module] = new LeanFileReport([], [new LeanDeclaration("probe", "theorem", "True", [])
        { NameKey = "ns(n0,5:probe)" }]);
        var pin = FrozenContentAddress.ComputeModuleStatementId(RepoPath.CreateKnown(module), fixture.Reports[module]).Value;
        fixture.Files[Path] = wrongPin
            ? "{\"statement_id\":\"" + Pin + "\",\"declarations\":[{\"declaration_name_key\":\"ns(n0,5:probe)\",\"kind\":\"theorem\"}]}\n"
            : "{\"statement_id\":\"" + pin + "\",\"declarations\":[]}\n";
        var findings = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(8), fixture.Build(RawChangeSet.Create([Path]))).Diagnostics;
        Assert.Contains(findings, diagnostic => diagnostic.Message.Contains(
            wrongPin ? "pin mismatch" : "declaration list mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void RepositoryStateRecordsRoundTripThroughTheStrictLoader()
    {
        var root = TestRepositoryLayout.FindRoot();
        var paths = Directory.EnumerateFiles(System.IO.Path.Combine(root, FrozenStatePath.Root), "*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            var relative = System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');
            var bytes = System.IO.File.ReadAllBytes(path);
            var record = FrozenStateRecordLoader.Load(new(RepoPath.CreateKnown(relative), ImmutableArray.CreateRange(bytes), Encoding.UTF8.GetString(bytes)));
            Assert.Equal(bytes, FrozenStateRecord.Encode(record.StatementId, record.Declarations).ToArray());
        }
    }

    private static RepositoryFile File(string text) => new(RepoPath.CreateKnown(Path),
        ImmutableArray.CreateRange(Encoding.UTF8.GetBytes(text)), text);
}
