using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class GeneralityClosureTests
{
    private static readonly RuleId Rule = RuleId.CreateKnown(10);

    private static CurrentRuleContext Context(RepositorySnapshot snapshot,
        IReadOnlyDictionary<string, LeanFileReport> rows, bool scoped)
    {
        var policy = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([])).Policy;
        var report = scoped ? LeanAxiomReport.CreateScoped(rows) : LeanAxiomReport.Create(rows);
        return CurrentRuleContext.Create(snapshot, policy, AcceptedLeanClosure.Create(report));
    }

    private static ImmutableArray<Diagnostic> Evaluate(CurrentRuleContext context) =>
        RuleCatalog.Default.EvaluateCurrentSingle(Rule, context).Diagnostics;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SourceAndFirstVisitOrderSurviveCyclesDiamondsAndMissingHeaders(bool scoped)
    {
        var fixture = new RuleFixture();
        foreach (var (name, kind) in new[] { ("A", "G"), ("B", "G"), ("Fact", "I"), ("End", "E"), ("Extra", "I") })
            fixture.Files[$"D5/{name}.lean"] = RuleFixture.HeaderFor("D5/" + name, kind);
        fixture.Files["D5/Bridge.lean"] = "no header";
        var snapshot = fixture.BuildForRuleCompatibility().Current;
        var context = Context(snapshot, new Dictionary<string, LeanFileReport>
        {
            ["D5/A.lean"] = new(["D5.Fact", "D5.Bridge", "D5.Bridge"], []),
            ["D5/B.lean"] = new(["D5.Extra", "D5.Fact", "D5.End", "d5.Fact", "Mathlib.Other"], []),
            ["D5/Bridge.lean"] = new(["D5.A", "D5.Fact", "D5.End"], []),
            ["D5/Fact.lean"] = new(["D5.End"], []),
            ["D5/End.lean"] = new(["D5.Fact"], []),
        }, scoped);
        var sources = (scoped ? context.Lean.Report.Files.Keys : snapshot.Files.Keys)
            .Where(p => p.Value is "D5/A.lean" or "D5/B.lean");
        var expected = sources.SelectMany(p =>
        {
            string[] targets = !scoped && p.Value == "D5/B.lean" ? ["E fact D5/End.lean", "I fact D5/Fact.lean", "I fact D5/Extra.lean"]
                : ["E fact D5/End.lean", "I fact D5/Fact.lean"];
            return targets.Select(target => (p.Value, "G artifact imports " + target));
        });
        var diagnostics = Evaluate(context);
        Assert.Equal(expected, diagnostics.Select(d => (d.Path, d.Message)));
        Assert.All(diagnostics, d => Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect));
    }

    [Fact]
    public void ScopedHeaderLookupPrecedesEvenUnrelatedImportFailures()
    {
        var snapshot = new RuleFixture().BuildForRuleCompatibility().Current;
        var rows = new Dictionary<string, LeanFileReport>
        {
            ["Reg/Other.lean"] = new(default, []),
            ["D5/Missing.lean"] = new([], []),
        };
        Assert.Throws<KeyNotFoundException>(() => Evaluate(Context(snapshot, rows, true)));
        rows.Remove("D5/Missing.lean");
        Assert.Throws<InvalidOperationException>(() => Evaluate(Context(snapshot, rows, true)));
        rows["Reg/Other.lean"] = new([null!], []);
        Assert.Throws<NullReferenceException>(() => Evaluate(Context(snapshot, rows, true)));
        rows["Reg/Other.lean"] = new([], []);
        Assert.Empty(Evaluate(Context(snapshot, rows, true)));
    }

    [Fact]
    public void ScopeReadsFormalTextButCurrentReadsOnlyTheHeaderPrefix()
    {
        var path = RepoPath.CreateKnown("D5/Probe.lean");
        var prefix = RuleFixture.HeaderFor("D5/Probe", "G") + "\n";
        var file = new RepositoryFile(path, [.. Encoding.UTF8.GetBytes(prefix), 255], false, null);
        var snapshot = RepositorySnapshot.Create(ImmutableDictionary<RepoPath, RepositoryFile>.Empty.Add(path, file));
        var context = Context(snapshot, new Dictionary<string, LeanFileReport> { [path.Value] = new([], []) }, true);
        Assert.Empty(Evaluate(context));
        var scope = RuleApplicabilityContext.Create(snapshot, context.Policy);
        var predicate = typeof(RepositoryRules).GetMethod("GeneralSource",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<RepositoryFile, RuleApplicabilityContext, bool>>();
        Assert.Throws<DecoderFallbackException>(() => predicate(file, scope));
        Assert.False(predicate(new RepositoryFile(RepoPath.CreateKnown("Reg/D5/Probe.lean"), [255], false, null), scope));
        Assert.True(predicate(new RepositoryFile(path, [], prefix), scope));
        Assert.False(predicate(new RepositoryFile(path, [], RuleFixture.HeaderFor("D5/Probe", "I")), scope));
    }
}
