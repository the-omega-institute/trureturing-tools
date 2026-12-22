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
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(12)]
    public void RegHasNoStratumMirrorOrHeaderDuty(int rule)
    {
        var current = Current(Snapshot(PathName), Report(PathName, []));
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(rule), current).Diagnostics);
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
