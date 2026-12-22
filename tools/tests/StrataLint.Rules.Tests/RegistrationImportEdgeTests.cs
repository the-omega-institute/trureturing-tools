using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class RegistrationImportEdgeTests
{
    private const string A = "D5/A.lean";
    private const string B = "D5/B.lean";
    private const string Lake = "Reg/lakefile.toml";

    private static RepositorySnapshot Tree(params (string Path, string Source)[] files)
    {
        var builder = ImmutableDictionary.CreateBuilder<RepoPath, RepositoryFile>();
        foreach (var (name, text) in files.Append((EngineeringRegistrationFixture.Path, EngineeringRegistrationFixture.Manifest())))
        {
            var path = RepoPath.CreateKnown(name);
            builder.Add(path, new RepositoryFile(path, [.. Encoding.UTF8.GetBytes(text)], text));
        }
        return RepositorySnapshot.Create(builder.ToImmutable());
    }

    private static ImmutableArray<Diagnostic> Delta(RepositorySnapshot baseline, RepositorySnapshot current,
        Dictionary<string, LeanFileReport> rows, bool scoped = false)
    {
        var seed = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([]));
        var report = scoped ? LeanAxiomReport.CreateScoped(rows) : LeanAxiomReport.Create(rows);
        var context = DeltaRuleContext.Create(current, baseline, seed.Policy,
            AcceptedLeanClosure.Create(report), seed.Changes, seed.MetaEvaluation);
        return RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(1), context).Diagnostics;
    }

    [Fact]
    public void UniqueAdditionsPrecedePerOwnerDebtAndIndependentRegFindings()
    {
        var baseline = Tree((B, "import Reg.B\n"), (A, "import Reg.A\nimport Reg.A\n"));
        var current = Tree((B, "-- changed"), (A, "-- changed"),
            (Lake, "defaultTargets = [\"LeanInformationAudit\"]"));
        var diagnostics = Delta(baseline, current, new()
        {
            [B] = new(["Reg.", "Reg.", "RegX", "reg"], []),
            [A] = new(["Reg.\uE000", "Reg.𝒳", "Reg.𝒳"], []),
        });
        Assert.Equal(new[]
        {
            (A, "D5 may not add forbidden import Reg.𝒳", AdmissionEffect.Block),
            (A, "D5 may not add forbidden import Reg.\uE000", AdmissionEffect.Block),
            (B, "D5 may not add forbidden import Reg.", AdmissionEffect.Block),
            (A, "changed D5 module must strictly reduce its forbidden imports", AdmissionEffect.Block),
            (A, "registration import debt: base=1, candidate=2", AdmissionEffect.Observe),
            (B, "changed D5 module must strictly reduce its forbidden imports", AdmissionEffect.Block),
            (B, "registration import debt: base=1, candidate=1", AdmissionEffect.Observe),
            (Lake, "REG-IMPLEMENTATION: forbidden dependency defaultTarget:LeanInformationAudit", AdmissionEffect.Block),
        }, diagnostics.Select(d => (d.Path, d.Message, d.AdmissionEffect)));
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void OnlyScopedOmissionsInheritAndAnExplicitEmptyRowReplacesDebt(bool scoped, int remaining)
    {
        const string text = "import Reg.A\nimport Reg.B\n";
        var tree = Tree((B, text), (A, text));
        var diagnostics = Delta(tree, tree, new() { [B] = new([], []) }, scoped);
        Assert.Equal(new[]
        {
            (A, $"registration import debt: base=2, candidate={remaining}"),
            (B, "registration import debt: base=2, candidate=0"),
        }, diagnostics.Select(d => (d.Path, d.Message)));
        Assert.All(diagnostics, d => Assert.Equal(AdmissionEffect.Observe, d.AdmissionEffect));
    }

    [Fact]
    public void BaseParserPrecedesReportAccessAndOnlyFormalRowsReadImports()
    {
        var rows = new Dictionary<string, LeanFileReport>
        {
            ["Reg/A.lean"] = new(default, []),
            ["D5/B.LEAN"] = null!,
            [A] = new(default, []),
        };
        var empty = Tree();
        var failure = Assert.Throws<LeanSourceExtractionException>(() =>
            Delta(Tree((B, "import\n")), empty, rows));
        Assert.Equal("Lean import requires a module identifier.", failure.Message);
        Assert.Throws<NullReferenceException>(() => Delta(empty, empty, rows));
        rows[A] = new([null!], []);
        Assert.Throws<NullReferenceException>(() => Delta(empty, empty, rows));
        rows[A] = new(["Reg"], []);
        Assert.Equal("D5 may not add forbidden import Reg", Assert.Single(Delta(empty, empty, rows)).Message);
    }
}
