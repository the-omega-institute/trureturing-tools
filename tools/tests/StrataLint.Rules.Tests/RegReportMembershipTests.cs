using StrataLint.Configuration;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class RegReportMembershipTests
{
    private const string PathName = "Reg/D5/S3/Arith/X.lean";
    private const string Source = "theorem support : True := True.intro\n";
    private const string Hex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Digest = "sha256:" + Hex;

    [Fact]
    public void RegModuleIsRequiredInClosureAndRoundTripsInRawReport()
    {
        var snapshot = Snapshot(PathName);
        Assert.True(LeanClosureValidator.IsReportLean(PathName));
        Assert.Equal($"Lean environment report is missing for {PathName}.",
            Failure(LeanClosureValidator.Validate(snapshot, LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>()))));
        var report = Report(PathName, []);
        var raw = RawLeanReportArtifact.Write(snapshot, report);
        Assert.Contains("Reg.D5.S3.Arith.X", Encoding.UTF8.GetString(raw.AsSpan()), StringComparison.Ordinal);
        var read = RawLeanReportArtifact.Read(raw.AsSpan(), snapshot);
        Assert.Equal(PathName, Assert.Single(read.Files).Key.Value);
        var closure = Assert.IsType<LeanValidationOutcome.Accepted>(LeanClosureValidator.Validate(snapshot, read)).Capability;
        Assert.Empty(LeanTruthStates.Resolve(snapshot, closure));
        Assert.False(LeanClosureValidator.IsManagedLean(PathName));
        Assert.False(Gid.TryParse("Reg/D5/S3/Arith/X.support", out _));
    }

    [Fact]
    public void ScopedChecksReportSourcesWhileFullChecksSnapshotCoverage()
    {
        const string missing = "Reg/Support/Missing.lean";
        var snapshot = Snapshot(PathName);
        var files = new Dictionary<string, LeanFileReport> { [missing] = new([" "], []) };

        Assert.Equal($"Lean environment report source is missing for {missing}.",
            Failure(LeanClosureValidator.Validate(snapshot, LeanAxiomReport.CreateScoped(files))));
        Assert.Equal($"Lean environment report is missing for {PathName}.",
            Failure(LeanClosureValidator.Validate(snapshot, LeanAxiomReport.Create(files))));

        files[PathName] = FileReport([]);
        Assert.IsType<LeanValidationOutcome.Accepted>(LeanClosureValidator.Validate(snapshot, LeanAxiomReport.Create(files)));
        Assert.IsType<LeanValidationOutcome.Accepted>(LeanClosureValidator.Validate(snapshot,
            LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport> { ["Reg.lean"] = new([], []) })));
    }

    [Theory]
    [InlineData("import")]
    [InlineData("name")]
    [InlineData("nameKey")]
    [InlineData("kind")]
    [InlineData("axiom")]
    public void ClosureRejectsBlankReportFields(string field)
    {
        var file = FileReport([]);
        var declaration = Assert.Single(file.Declarations);
        var malformed = field switch
        {
            "import" => file with { Imports = [.. file.Imports, "\u0085"] },
            "name" => file with { Declarations = [declaration with { Name = " " }] },
            "nameKey" => file with { Declarations = [declaration with { NameKey = "\t" }] },
            "kind" => file with { Declarations = [declaration with { Kind = "" }] },
            "axiom" => file with { Declarations = [declaration with { Axioms = ["sorryAx", "\u00a0"] }] },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        Assert.Equal($"Lean environment report is malformed for {PathName}.", Failure(Validate(malformed)));
    }

    [Theory]
    [InlineData(Digest, null, true)]
    [InlineData(Digest + "\n", Digest + "\n", true)]
    [InlineData(Hex, Digest, false)]
    [InlineData(Digest + "0", null, false)]
    [InlineData(Digest + "\r\n", Digest, false)]
    [InlineData(Digest, "", false)]
    [InlineData(Digest, "sha256:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData(Digest, Digest + "\n\n", false)]
    public void ClosureChecksPrecomputedAddressesWithoutLoadingMaterial(string address, string? id, bool accepted)
    {
        var declaration = new LeanDeclaration("support", "theorem", address, Digest, [],
            () => throw new InvalidOperationException("unexpected material read")) { PrecomputedStatementId = id };
        var result = Validate(new LeanFileReport([], [declaration]));
        if (accepted)
            Assert.IsType<LeanValidationOutcome.Accepted>(result);
        else
            Assert.Equal($"Lean environment report is malformed for {PathName}.", Failure(result));
    }

    [Fact]
    public void ClosureStopsAtFirstBadImportBeforeDeclarationsAndLaterFiles()
    {
        var snapshot = Snapshot(PathName, "D5/S3/Arith/X.lean");
        var paths = snapshot.Files.Keys.ToArray();
        // Neither declaration can be dereferenced after the first import fails.
        var report = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
        {
            [paths[0].Value] = new([" "], [null!]),
            [paths[1].Value] = new([], [null!]),
        });
        Assert.Equal($"Lean environment report is malformed for {paths[0].Value}.",
            Failure(LeanClosureValidator.Validate(snapshot, report)));
    }

    [Theory]
    [InlineData("Reg/D5/S3/Arith/X.lean", "sorryAx", 2)]
    [InlineData("Reg/D5/X_Frontier/X.lean", "sorryAx", 2)]
    [InlineData("Reg/Support/X.lean", "privateAxiom", 20)]
    public void RegProofsRemainSubjectToAxiomChecks(string path, string axiom, int rule)
    {
        var current = Current(Snapshot(path), Report(path, [axiom]));
        var id = RuleId.CreateKnown(rule);
        var diagnostics = RuleCatalog.Default.EvaluateCurrentSingle(id, current).Diagnostics;
        Assert.NotEmpty(diagnostics);
        if (rule == 20)
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal(id, diagnostic.RuleId);
            Assert.Equal(path, diagnostic.Path);
            Assert.Equal("unregistered transitive axiom closure: privateAxiom", diagnostic.Message);
        }
    }

    [Theory]
    [InlineData("D5/X_Frontier/Proof.lean", false)]
    [InlineData("Reg/X_Frontier/Proof.lean", true)]
    [InlineData("D5/X_Frontier2/Proof.lean", true)]
    public void SorryUsesOrdinalNamesOncePerDeclaration(string path, bool blocked)
    {
        var row = Assert.Single(FileReport(["sorryAx", "sorryAx"]).Declarations);
        var report = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
        {
            [path] = new([], [row with { Name = "\ue000" }, row with { Name = "\U00010000" },
                row with { Name = "\ue000" }, row with { Axioms = ["SorryAx"] }]),
        });
        var diagnostics = RuleCatalog.Default.EvaluateCurrentSingle(
            RuleId.CreateKnown(2), Current(Snapshot(path), report)).Diagnostics;
        if (!blocked) Assert.Empty(diagnostics);
        else Assert.Equal("sorryAx occurs in declaration closure: \U00010000, \ue000, \ue000",
            Assert.Single(diagnostics).Message);
    }

    [Fact]
    public void AxiomFindingsPreserveReportOrderAndTheIndependentReportOnlyResults()
    {
        const string owner = RepositoryRules.AxiomDebtPath;
        const string failing = "D5/Example/Broken.lean";
        var row = new LeanDeclaration("local", "axiom", Digest, Digest,
            ["local", "known", "sorryAx", "propext", "Classical.choice", "Quot.sound", "extra", "extra", "Extra"],
            () => throw new InvalidOperationException("unexpected material read"));
        var files = new Dictionary<string, LeanFileReport>
        {
            [owner] = new([], [row with { Name = "known", Axioms = [] }]),
            [PathName] = new([], [row, row, row with { Kind = "Axiom", Name = "extra" }]),
            [failing] = new([], [row], "bad inspection"),
        };
        var report = LeanAxiomReport.CreateScoped(files);
        var context = Current(Snapshot(owner, PathName, failing), report);
        var findings = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(20), context).Diagnostics;
        Assert.Equal(RepositoryRules.Axioms(report).Select(x => (x.Path, x.Message)),
            findings.Select(x => (x.Path, x.Message)));
        Assert.Equal(["axiom declarations are confined to AxiomDebt.lean: local",
                "unregistered transitive axiom closure: Extra, extra"],
            findings.Where(x => x.Path == PathName).Select(x => x.Message).ToArray());
        Assert.Equal("Lean environment inspection failed: bad inspection",
            Assert.Single(findings, x => x.Path == failing).Message);
        Assert.DoesNotContain(findings, x => x.Path == owner);
        Assert.Equal(RepositoryRules.Sorry(report).Select(x => (x.Path, x.Message)),
            RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(2), context)
                .Diagnostics.Select(x => (x.Path, x.Message)));
    }

    [Fact]
    public void InMemoryNonReportEntriesKeepNullAndEmptyNamesDistinct()
    {
        // Reg.lean itself is outside IsReportLean. The in-memory API accepts
        // fields here that an authenticated module would already have rejected.
        var declaration = Assert.Single(FileReport(["sorryAx", null!, ""]).Declarations);
        var report = LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>
        {
            ["Reg.lean"] = new([], [declaration with { Kind = null!, Name = null! },
                declaration with { Kind = "axiom", Name = "" }]),
        });
        var context = Current(Snapshot("Reg.lean"), report);
        var sorry = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(2), context).Diagnostics;
        var axioms = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(20), context).Diagnostics;
        Assert.Equal("sorryAx occurs in declaration closure: , ", Assert.Single(sorry).Message);
        Assert.Equal(RepositoryRules.Axioms(report).Select(x => x.Message), axioms.Select(x => x.Message));
        Assert.Equal(2, axioms.Length);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(20)]
    public void DefaultDeclarationArrayRetainsItsEnumerationFailure(int rule)
    {
        var report = LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>
        {
            ["Reg.lean"] = new([], default),
        });
        var context = Current(Snapshot("Reg.lean"), report);
        var expected = Assert.Throws<NullReferenceException>(() =>
            rule == 2 ? RepositoryRules.Sorry(report) : RepositoryRules.Axioms(report));
        var actual = Assert.Throws<NullReferenceException>(() =>
            RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(rule), context));
        Assert.Equal(expected.Message, actual.Message);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(20)]
    public void DefaultAxiomArrayRetainsItsEnumerationFailure(int rule)
    {
        var declaration = Assert.Single(FileReport([]).Declarations);
        var report = LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>
        {
            ["Reg.lean"] = new([], [declaration with { Axioms = default }]),
        });
        var context = Current(Snapshot("Reg.lean"), report);
        var expected = Assert.Throws<InvalidOperationException>(() =>
            rule == 2 ? RepositoryRules.Sorry(report) : RepositoryRules.Axioms(report));
        var actual = Assert.Throws<InvalidOperationException>(() =>
            RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(rule), context));
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public void OnlyNonemptyScopedAxiomChecksRequireTheRegisteredOwner()
    {
        var files = new Dictionary<string, LeanFileReport> { [PathName] = FileReport([]) };
        var report = LeanAxiomReport.CreateScoped(files);
        var snapshot = Snapshot(PathName, RepositoryRules.AxiomDebtPath);
        var context = Current(snapshot, report);
        var id = RuleId.CreateKnown(20);
        Assert.Equal("scoped Lean evidence is missing the registered axiom owner D5/X_Assumptions/AxiomDebt.lean",
            Assert.Throws<InvalidDataException>(() => RuleCatalog.Default.EvaluateCurrentSingle(id, context)).Message);
        Assert.Empty(RepositoryRules.Axioms(report));
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(2), context).Diagnostics);
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(id, Current(Snapshot(PathName), report)).Diagnostics);
        files.Clear();
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(
            id, Current(snapshot, LeanAxiomReport.CreateScoped(files))).Diagnostics);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(12)]
    public void RegHasNoStratumMirrorOrHeaderDuty(int rule)
    {
        var current = Current(Snapshot(PathName), Report(PathName, []));
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(rule), current).Diagnostics);
    }

    [Fact]
    public void StratumImportsPreserveMembershipOrdinalOrderAndRepeatedMissingEdges()
    {
        const string root = "Trureturing.lean";
        const string low = "D5/S0/A.lean";
        const string high = "D5/S4/Z.lean";
        const string nested = "D5/S0/X_Frontier/X.lean";
        var snapshot = Snapshot(root, high, low, nested, PathName, "D5/Short.lean", "D5/X_Frontier/A.lean");
        var report = LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>
        {
            [root] = new(["D5.S0.X_Frontier.X", "D5.Short"], []),
            [PathName] = new(["D5.No.Edge"], []),
            [high] = new(["D5.S0.A", "D5.X_Frontier.A"], []),
            [low] = new(["d5.ignore", "D5", "D5.S4.Z", "D5.S0.X_Frontier.X", "D5.缺", "D5.缺", "D5..End"], []),
        });
        var context = Current(snapshot, report);
        var findings = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(1), context).Diagnostics;
        Assert.Equal(new (string, string)[]
        {
            (low, "stratum closure may not import D5/S4/Z.lean"),
            (low, "managed import D5/缺.lean does not exist"),
            (low, "managed import D5/缺.lean does not exist"),
            (low, "managed import D5//End.lean does not exist"),
            (high, "stratum closure may not import D5/X_Frontier/A.lean"),
            (root, "stratum closure may not import D5/S0/X_Frontier/X.lean"),
        }, findings.Select(d => (d.Path, d.Message)));
        var scope = RuleApplicabilityContext.Create(snapshot, context.Policy);
        foreach (var (path, file) in snapshot.Files)
        {
            var ids = RuleCatalog.Default.ApplicableTo(file, scope).Select(d => d.Id).ToArray();
            foreach (var number in new[] { 1, 28 })
                Assert.Equal(path.Value != PathName, ids.Contains(RuleId.CreateKnown(number)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncheckedImportsKeepOriginalFailuresAndSkipNonManagedRows(bool defaultArray)
    {
        const string path = "D5/S0/Test.lean";
        var bad = defaultArray ? new LeanFileReport(default, []) : new LeanFileReport([null!], []);
        var snapshot = Snapshot();
        var report = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport> { [path] = bad });
        var rule = RuleId.CreateKnown(1);
        Assert.Throws<NullReferenceException>(() =>
            RuleCatalog.Default.EvaluateCurrentSingle(rule, Current(snapshot, report)));
        var skipped = LeanAxiomReport.Create(new Dictionary<string, LeanFileReport> { [PathName] = bad });
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(rule, Current(snapshot, skipped)).Diagnostics);
    }

    private static RepositorySnapshot Snapshot(params string[] paths) =>
        Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create(paths.Select(path => RawRepositoryEntry.FromText(path, Source))))).Snapshot;

    private static string Failure(LeanValidationOutcome outcome) =>
        Assert.IsType<LeanValidationOutcome.InfrastructureFailure>(outcome).Message;

    private static LeanValidationOutcome Validate(LeanFileReport file) =>
        LeanClosureValidator.Validate(Snapshot(PathName),
            LeanAxiomReport.Create(new Dictionary<string, LeanFileReport> { [PathName] = file }));

    private static LeanFileReport FileReport(string[] axioms) =>
        new(["D5.S3.Arith.X"], [new LeanDeclaration("support", "theorem", "statement-v1(test)", [.. axioms])
            { NameKey = "ns(n0,7:support)" }]);

    private static LeanAxiomReport Report(string path, string[] axioms) =>
        LeanAxiomReport.Create(new Dictionary<string, LeanFileReport> { [path] = FileReport(axioms) });

    private static CurrentRuleContext Current(RepositorySnapshot snapshot, LeanAxiomReport report)
    {
        var policy = PolicyLoadAssert.Accepted(RepositoryPolicyLoader.Load(
            Encoding.UTF8.GetBytes(TestFileMap.Canonical), Encoding.UTF8.GetBytes(TestFileMap.Domains))).Policy;
        var lean = Assert.IsType<LeanValidationOutcome.Accepted>(LeanClosureValidator.Validate(snapshot, report)).Capability;
        return CurrentRuleContext.Create(snapshot, policy, lean);
    }
}
