using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class DescribeLatexRuleTests
{
    [Fact]
    public void SelectionKeepsOrdinalNodeOrderAndBlocksIndependentlyOfValidity()
    {
        const string gid = "D5/S3/Weil/LatexFixture";
        const string path = "Blueprint/D5/S3/Weil/LatexFixture.scribe.cs";
        static ScribeDescribeLatexRecord Row(
            string id, string kind, string origin, string? failure = null, bool valid = true) =>
            new($"{gid}#describe/{id}", path, kind, valid, origin, failure);
        var emissions = VerifiedScribeEmissions.Create([], [], [
            Row("β", "lemma", null!, valid: false),
            Row("z", "proposition", "Lean-derived"),
            Row("A", "theorem", "lean-derived\0"),
            Row("ignored1", "theorem", "hand-authored", ""),
            Row("ignored2", "lemma", "hand-authored", "failed"),
            Row("ignored3", "theorem", "lean-derived", valid: false),
            Row("ignored4", "Lemma", "hand-authored"),
        ]);
        var actual = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(23),
            new RuleFixture().Build(verifiedScribeEmissions: emissions)).Diagnostics;
        Assert.Equal(new[] { "A", "z", "β" }.Select(id =>
            $"theorem-class Describe {gid}#describe/{id} is projectable and its formula must be Lean-derived"),
            actual.Select(d => d.Message));
        Assert.All(actual, d =>
        {
            Assert.Equal(path, d.Path);
            Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect);
        });
    }

    [Theory]
    [InlineData("Blueprint/.scribe.cs", true)]
    [InlineData("Blueprint/子/a.md.scribe.cs", true)]
    [InlineData("blueprint/example.scribe.cs", false)]
    [InlineData("Blueprint/x.scribe.CS", false)]
    [InlineData("Docs/Blueprint/a.scribe.cs", false)]
    public void ScopeIsSharedWithNarrativeAndDoesNotRequireAGid(string path, bool expected)
    {
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create([RawRepositoryEntry.FromText(path, "")]))).Snapshot;
        var policy = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([])).Policy;
        var scope = RuleApplicabilityContext.Create(snapshot, policy);
        var ids = RuleCatalog.Default.ApplicableTo(snapshot.Files.Values.Single(), scope)
            .Select(d => d.Id).ToArray();
        Assert.Equal(expected, ids.Contains(RuleId.CreateKnown(23)));
        Assert.Equal(expected, ids.Contains(RuleId.CreateKnown(32)));
    }

    [Fact]
    public void ProjectableHandAuthoredTheoremIsBlocked()
    {
        var capability = VerifiedScribeEmissions.Create(
            [],
            [],
            [
                new ScribeDescribeLatexRecord(
                    "D5/S3/Weil/LatexFixture#describe/critical-line",
                    "Blueprint/D5/S3/Weil/LatexFixture.scribe.cs",
                    Kind: "theorem",
                    HasValidLatex: true,
                    FormulaProvenance: "hand-authored",
                    ProjectionFailureReason: null),
            ]);

        var evaluation = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(23),
            new RuleFixture().Build(verifiedScribeEmissions: capability));

        var diagnostic = Assert.Single(evaluation.Diagnostics);
        Assert.Equal("SL-023", diagnostic.RuleId.Value);
        Assert.Equal(DisplaySeverity.Error, diagnostic.DisplaySeverity);
        Assert.Equal(AdmissionEffect.Block, diagnostic.AdmissionEffect);
        Assert.Contains("must be Lean-derived", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("critical-line", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandEpochAcceptsValidLatexAndNonTheoremDescribeNodes()
    {
        var capability = VerifiedScribeEmissions.Create(
            [],
            [],
            [
                new ScribeDescribeLatexRecord(
                    "D5/S3/Weil/LatexFixture#describe/critical-line",
                    "Blueprint/D5/S3/Weil/LatexFixture.scribe.cs",
                    Kind: "theorem",
                    HasValidLatex: true,
                    FormulaProvenance: "lean-derived",
                    ProjectionFailureReason: null),
                new ScribeDescribeLatexRecord(
                    "D5/S3/Weil/LatexFixture#describe/context",
                    "Blueprint/D5/S3/Weil/LatexFixture.scribe.cs",
                    Kind: "remark",
                    HasValidLatex: false,
                    FormulaProvenance: "hand-authored",
                    ProjectionFailureReason: null),
            ]);

        var evaluation = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(23),
            new RuleFixture().Build(verifiedScribeEmissions: capability));

        Assert.Empty(evaluation.Diagnostics);
    }
}
