using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class CanonicalHeaderOrderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllBadHeadersPrecedeUniqueParsedMismatchesEvenWithScopedEvidence(bool scoped)
    {
        const string invalid = "expected the canonical Lean header at byte zero "
            + "(six-line legacy header or seven-line header with utility)";
        const string root = "D5/S0/Carrier/";
        static string Header(string leaf) => RuleFixture.HeaderFor(root + leaf, "E");
        var fixture = new RuleFixture();
        fixture.Files[root + "Bad.lean"] = "no header";
        fixture.Files[root + "BadAgain.lean"] = " " + Header("BadAgain");
        fixture.Files[root + "One.lean"] = Header("Wrong");
        fixture.Files[root + "Two.lean"] = Header("Second");
        fixture.Files[root + "A.lean"] = Header("Shared");
        fixture.Files[root + "B.lean"] = Header("Shared");
        fixture.Files[root + "Invalid.lean"] = RuleFixture.HeaderFor("not a gid", "G");
        fixture.Files[root + "Correct.lean"] = Header("Correct");
        fixture.Files["Reg/NoHeader.lean"] = "outside this scope";
        var facts = fixture.BuildForRuleCompatibility().CurrentFacts;
        var rows = new Dictionary<string, LeanFileReport>();
        var report = scoped ? LeanAxiomReport.CreateScoped(rows) : LeanAxiomReport.Create(rows);
        var context = CurrentRuleContext.Create(facts.Current, facts.Policy, AcceptedLeanClosure.Create(report));
        var diagnostics = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(12), context).Diagnostics;
        var paths = facts.Current.Files.Keys.Select(p => p.Value).ToArray();
        var expected = paths.Where(p => p is root + "Bad.lean" or root + "BadAgain.lean")
            .Select(p => (p, invalid))
            .Concat(paths.Where(p => p is root + "One.lean" or root + "Two.lean")
                .Select(p => (p, $"GID '{root}{(p == root + "One.lean" ? "Wrong" : "Second")}' does not match '{p[..^5]}'")));
        Assert.Equal(expected, diagnostics.Select(d => (d.Path, d.Message)));
        Assert.All(diagnostics, d => Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect));
    }
}
