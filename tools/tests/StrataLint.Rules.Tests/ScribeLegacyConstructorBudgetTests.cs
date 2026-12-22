using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class ScribeLegacyConstructorBudgetTests
{
    private const string PathA = "Blueprint/Test/A.scribe.cs";
    private const string PathB = "Blueprint/Test/B.scribe.cs";

    [Fact] public void RealCallIsCounted() => Assert.Equal(1, Count("DocumentBlock.Describe.Definition(x);"));
    [Fact] public void CommentLookalikesAreIgnored() => Assert.Equal(0, Count("// DocumentBlock.Describe.Definition(x)\n/* DefinitionDsl.LeanTheorem(x) */"));
    [Fact] public void OrdinaryStringLookalikesAreIgnored() => Assert.Equal(0, Count("\"DefinitionDsl.LeanTheorem(x)\";"));
    [Fact] public void VerbatimStringLookalikesAreIgnored() => Assert.Equal(0, Count("@\"DefinitionDsl.LeanTheorem(x)\";"));
    [Fact] public void RawStringLookalikesAreIgnored() => Assert.Equal(0, Count("\"\"\"DefinitionDsl.LeanTheorem(x)\"\"\";"));
    [Fact] public void InterpolatedStringLookalikesAreIgnored() => Assert.Equal(0, Count("$\"DefinitionDsl.LeanTheorem(x)\";"));

    [Fact]
    public void QualifiedAndUsingStaticCallsAreCounted()
    {
        const string text = "using static StrataLint.Scribe.DefinitionDsl; class C { void M() { DefinitionDsl.LeanTheorem(x); LeanTheorem(x); } }";
        Assert.Equal(2, Count(text));
    }

    [Fact]
    public void SameNamedUserMethodIsNotCounted() =>
        Assert.Equal(0, Count("class C { object LeanTheorem(string x) => x; void M() { LeanTheorem(x); } }"));

    [Fact]
    public void SameNameDeclarationIsNotCountedAlongsideInvocation()
    {
        const string text = "class C { object LeanTheorem(string x) => x; void M() { DefinitionDsl.LeanTheorem(x); } }";
        Assert.Equal(1, Count(text));
    }

    [Fact]
    public void NameofIsNotCounted() =>
        Assert.Equal(0, Count("class C { string M() => nameof(LeanTheorem); }"));

    [Fact] public void NewFileUsingLegacyConstructorIsRejected() => Assert.Single(Evaluate(null, "DefinitionDsl.LeanTheorem(x);"));
    [Fact] public void DeletingCallInSameFileIsAllowed() => Assert.Empty(Evaluate("DefinitionDsl.LeanTheorem(x);", ""));

    [Fact]
    public void CrossFileOffsetsAreRejected()
    {
        var fixture = Fixture(
            (PathA, "", "DefinitionDsl.LeanTheorem(x);"),
            (PathB, "DefinitionDsl.LeanTheorem(x);", ""));
        Assert.Single(Evaluate(fixture));
    }

    [Fact]
    public void ByteIdenticalRenameOfACleanFileIsAllowed()
    {
        const string text = "ScribeNode.Create(handle);";
        Assert.Empty(Evaluate(Fixture((PathA, text, null), (PathB, null, text))));
    }

    [Fact]
    public void ByteIdenticalRenameNoLongerCarriesALegacyConstructorAcross()
    {
        // While the migration ran, moving a file that still held a legacy constructor was allowed:
        // the count had not increased, and refusing the move would have blocked bucket splits.
        // The migration is finished and every Blueprint document holds zero, so the question is no
        // longer "did this file get worse" but "does this file hold one at all". A rename cannot
        // launder one back in.
        const string text = "DefinitionDsl.LeanTheorem(x);";
        Assert.Single(Evaluate(Fixture((PathA, text, null), (PathB, null, text))));
    }

    [Fact]
    public void RenameWithEditIsRejected() =>
        Assert.Single(Evaluate(Fixture((PathA, "DefinitionDsl.LeanTheorem(x);", null), (PathB, null, "DefinitionDsl.LeanTheorem(x); DefinitionDsl.LeanTheorem(y);"))));

    [Fact]
    public void AmbiguousRenameNeedsNoSpecialCaseNow()
    {
        // The rule used to pair deleted and added files by identical bytes so that a pure move kept
        // its old budget, and it failed closed when that pairing was not unique. With the budget
        // gone there is nothing to carry across, so the ambiguity has no meaning: the surviving file
        // is judged on what it holds, exactly like any other.
        const string text = "DefinitionDsl.LeanTheorem(x);";
        var findings = Evaluate(Fixture(
            (PathA, text, null),
            ("Blueprint/Test/C.scribe.cs", text, null),
            (PathB, null, text)));
        Assert.Single(findings);
        Assert.Contains(findings, finding => finding.Message.Contains("is present", StringComparison.Ordinal));
    }

    [Fact] public void NewFileUsingOnlyNewApiIsAllowed() => Assert.Empty(Evaluate(null, "ScribeNode.Create(handle);"));
    [Fact] public void DocumentEdgeDependencyIsNotManaged() => Assert.Empty(Evaluate(null, "DocumentEdge.Dependency(x);"));

    [Fact]
    public void RawFindingsFollowSnapshotThenConstructorOrderAndKeepPerFileCounts()
    {
        const string calls = """
            using static global::Scribe.DefinitionDsl;
            DescribeProvenance.Unassessed(x);
            Header(x); DefinitionDsl.Header(x);
            LeanDeclarationRef.Create(x);
            LeanTheorem(x); DefinitionDsl.LeanTheorem(x); LeanTheorem(x);
            DocumentBlock.Describe.Lemma(x);
            DocumentBlock.Describe.Proposition(x);
            DocumentBlock.Describe.Definition(x);
            DocumentBlock.Describe.Theorem(x);
            """;
        var context = BudgetContext(("Blueprint/.scribe.cs", calls),
            ("Blueprint/nested/𝒳.md.scribe.cs", "DefinitionDsl.Header(x);"), (PathB, calls));
        (string Kind, int Count)[] all =
        [
            ("DescribeTheorem", 1), ("DescribeDefinition", 1), ("DescribeProposition", 1),
            ("DescribeLemma", 1), ("LeanTheorem", 3), ("LeanDeclarationRefCreate", 1),
            ("Header", 2), ("UnassessedProvenance", 1),
        ];
        var expected = context.Current.Files.Keys.SelectMany(path =>
        {
            (string Kind, int Count)[] kinds = path.Value == "Blueprint/nested/𝒳.md.scribe.cs" ? [("Header", 1)] : all;
            return kinds.Select(k => new Diagnostic(RuleId.CreateKnown(26), "Scribe legacy constructor budget",
                DisplaySeverity.Error, AdmissionEffect.Block, path.Value,
                $"legacy Scribe constructor {k.Kind} is present {k.Count} time(s); the Scribe migration retired it; use the report-derived interface"));
        });
        Assert.Equal(expected, RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(26), context).Diagnostics);
    }

    [Fact]
    public void OnlySelectedLexicalSourcesReadTextAndDecodeFailuresPropagate()
    {
        var context = BudgetContext(("blueprint/A.scribe.cs", null), ("Blueprint/A.scribe.CS", null),
            ("Docs/Blueprint/A.scribe.cs", null), ("Blueprint/A.md", null), (PathA, "DefinitionDsl.Header("));
        var result = Assert.IsType<RuleExecutionOutcome.Completed>(AdmissionPipeline.CheckCurrent(context));
        Assert.Equal(PathA, Assert.Single(result.Capability.Diagnostics).Path);

        var invalid = BudgetContext((PathA, null));
        var error = Assert.Throws<DecoderFallbackException>(() =>
            RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(26), invalid));
        var failure = Assert.IsType<RuleExecutionOutcome.InfrastructureFailure>(AdmissionPipeline.CheckCurrent(invalid));
        Assert.Equal("Rule catalog execution failed closed: " + error.Message, failure.Message);
        Assert.Single(Assert.IsType<RuleExecutionOutcome.Completed>(
            AdmissionPipeline.CheckCurrent(context)).Capability.Diagnostics);
    }

    [Fact]
    public void AliasesAndQualifiedReceiversDoNotChangeRoslynSyntaxClassification()
    {
        const string calls = """
            using Alias = Scribe.DefinitionDsl;
            Alias.Header(x); Scribe.DefinitionDsl.Header(x); Header(x);
            Other.DocumentBlock.Describe.Theorem(x); Other.LeanDeclarationRef.Create(x);
            DefinitionDsl.@Header(x);
            """;
        var finding = Assert.Single(Evaluate(null, calls));
        Assert.Contains("Header is present 1 time(s)", finding.Message, StringComparison.Ordinal);
    }

    private static CurrentRuleContext BudgetContext(params (string Name, string? Source)[] rows)
    {
        var files = ImmutableDictionary.CreateBuilder<RepoPath, RepositoryFile>();
        foreach (var (name, source) in rows)
        {
            var path = RepoPath.CreateKnown(name);
            files.Add(path, source is null ? new RepositoryFile(path, [255], false, null)
                : new RepositoryFile(path, [.. Encoding.UTF8.GetBytes(source)], source));
        }
        var seed = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([]));
        var selection = CurrentRuleSelection.Create(
            RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), ["SL-026"]);
        return CurrentRuleContext.CreateWithoutLean(RepositorySnapshot.Create(files.ToImmutable()), seed.Policy, null, selection);
    }

    private static int Count(string text) =>
        ScribeLegacyConstructorScanner.Count(text).Values.Sum();

    private static System.Collections.Immutable.ImmutableArray<RuleFinding> Evaluate(string? baseline, string? current) =>
        Evaluate(Fixture((PathA, baseline, current)));

    private static System.Collections.Immutable.ImmutableArray<RuleFinding> Evaluate(RuleFixture fixture) =>
        RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(26), fixture.BuildForProtectedRuleCompatibility()).Diagnostics
            .Select(d => new RuleFinding(d.Path, d.Message))
            .ToImmutableArray();

    private static RuleFixture Fixture(params (string Path, string? Baseline, string? Current)[] files)
    {
        var fixture = new RuleFixture();
        fixture.Changes.Clear();
        foreach (var (path, baseline, current) in files)
        {
            fixture.Baseline.Remove(path);
            fixture.Files.Remove(path);
            if (baseline is not null) fixture.Baseline[path] = baseline;
            if (current is not null) fixture.Files[path] = current;
            fixture.Changes.Add(path);
        }
        return fixture;
    }
}
