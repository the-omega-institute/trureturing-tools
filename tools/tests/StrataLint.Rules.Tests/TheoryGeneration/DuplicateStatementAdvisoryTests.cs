using System.Collections.Immutable;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class DuplicateStatementAdvisoryTests
{
    // Names Lean generates. Each entry is the clause of the closed marker
    // vocabulary it pins: dropping that clause makes this case report.
    public static TheoryData<string> GeneratedNames => new()
    {
        "D5.S1.Phase.DuplicateRight._simp_1",
        "D5.S1.Phase.DuplicateRight._proof_2",
        "_private.D5.S1.Phase.DuplicateRight.0.dup",
        "D5.S1.Phase.DuplicateRight.eq_1",
        "D5.S1.Phase.DuplicateRight.eq_def",
        "D5.S1.Phase.DuplicateRight.match_1",
        "D5.S1.Phase.DuplicateRight.congr_simp",
        "D5.S1.Phase.DuplicateRight.instIsTransNatLeHAddOfNat_d5",
    };

    // Names a human writes that resemble the generated ones above. Widening any
    // marker clause to cover these turns the advisory silent on real duplicates,
    // which is the failure this rule exists to prevent.
    public static TheoryData<string> HumanNamesResemblingGeneratedOnes => new()
    {
        "D5.S1.Phase.DuplicateRight.simp_lemma",
        "D5.S1.Phase.DuplicateRight.proof_irrel",
        "D5.S1.Phase.DuplicateRight.private_core",
        "D5.S1.Phase.DuplicateRight.eq_zero",
        "D5.S1.Phase.DuplicateRight.eq_def_of_lt",
        "D5.S1.Phase.DuplicateRight.match_cons",
        "D5.S1.Phase.DuplicateRight.congr_simp_of_eq",
        "D5.S1.Phase.DuplicateRight.instability_bound",
        "D5.S1.Phase.DuplicateRight.instΔLemma",
    };

    [Fact]
    public void CandidateTheoremRepeatingAnUntouchedModulesStatementIsObserved()
    {
        var diagnostic = Assert.Single(Evaluate(CollidingCandidate()));

        Assert.Equal(RuleId.CreateKnown(28), diagnostic.RuleId);
        Assert.Equal(RuleFixture.DuplicateRightGid + ".lean", diagnostic.Path);
    }

    [Fact]
    public void ObservedDuplicateNamesBothDeclarations()
    {
        var diagnostic = Assert.Single(Evaluate(CollidingCandidate()));

        Assert.Contains("duplicate-statement", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains(
            "D5.S1.Phase.DuplicateRight.dpi_defect",
            diagnostic.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "D5.S0.Carrier.DuplicateLeft.channel_monotone",
            diagnostic.Message,
            StringComparison.Ordinal);
        Assert.Contains(
            RuleFixture.DuplicateLeftGid + ".lean",
            diagnostic.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateStatementNeverBlocksAdmission()
    {
        var diagnostic = Assert.Single(Evaluate(CollidingCandidate()));

        Assert.Equal(AdmissionEffect.Observe, diagnostic.AdmissionEffect);
        Assert.Equal(DisplaySeverity.Warning, diagnostic.DisplaySeverity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedComparisonDisclosesUnknownPeersAndReportsOnlyWitnessedCollisions(bool includePeer)
    {
        var complete = CollidingCandidate().Build();
        var included = complete.Lean.Report.Files.Where(item =>
            item.Key.Value == RuleFixture.DuplicateRightGid + ".lean"
            || includePeer && item.Key.Value == RuleFixture.DuplicateLeftGid + ".lean")
            .ToDictionary(item => item.Key.Value, item => item.Value);
        var context = DeltaRuleContext.Create(complete.Current, complete.Baseline, complete.Policy,
            AcceptedLeanClosure.Create(LeanAxiomReport.CreateScoped(included)),
            RawChangeSet.Create([RuleFixture.DuplicateRightGid + ".lean"]), complete.MetaEvaluation);
        var findings = DuplicateStatementAdvisory.Evaluate(context);
        Assert.Contains(findings, finding => finding.Effect == AdmissionEffect.Observe
            && finding.Message.Contains("outside the scoped evidence", StringComparison.Ordinal));
        Assert.Equal(includePeer, findings.Any(finding =>
            finding.Message.Contains("duplicate-statement", StringComparison.Ordinal)));
    }

    [Fact]
    public void ScopedGroupsKeepFirstNameKeyAndUseOrdinalOwnerNameAndAddressOrder()
    {
        const string first = "D5/\U00010000.lean";
        const string last = "D5/\uE000.lean";
        const string omitted = "Reg/D5/Omitted.lean";
        static LeanDeclaration Row(string name, string kind, char address) =>
            new(name, kind, "sha256:" + new string(address, 64), "sha256:" + new string('f', 64),
                [], () => throw new InvalidOperationException("unexpected material read"));
        var fixture = new RuleFixture();
        foreach (var path in new[] { last, first, omitted }) fixture.Files[path] = "prelude\n";
        fixture.Reports[omitted] = new([], []);
        fixture.Reports[first] = new([], [
            Row("later", "theorem", 'b'), Row("earlier", "theorem", 'a'),
            Row("\uE000", "def", 'a'), Row("\U00010000", "def", 'a') with { NameKey = "key" },
            Row("ignored", "def", 'a') with { NameKey = "key" },
            Row("\uE000", "def", 'a') with { NameKey = "other" }]);
        fixture.Reports[last] = new([], [
            Row("B", "theorem", 'b'), Row("A", "theorem", 'a'), Row("Z", "def", 'a')]);
        var complete = fixture.Build();
        fixture.Reports.Remove(omitted);
        var context = DeltaRuleContext.Create(complete.Current, complete.Baseline, complete.Policy,
            AcceptedLeanClosure.Create(LeanAxiomReport.CreateScoped(fixture.Reports)),
            RawChangeSet.Create([last, first]), complete.MetaEvaluation);

        var findings = DuplicateStatementAdvisory.Evaluate(context);
        Assert.All(findings, finding =>
        {
            Assert.Equal(first, finding.Path);
            Assert.Equal(AdmissionEffect.Observe, finding.Effect);
        });
        Assert.Equal([
            $"duplicate comparison covers {fixture.Reports.Count} reported modules; 1 candidate modules are outside the scoped evidence",
            $"duplicate-definition: \U00010000 repeats the elaborated def type-and-value material of {first}:\uE000, {first}:\uE000, {last}:Z",
            $"duplicate-statement: earlier repeats the elaborated statement of {last}:A",
            $"duplicate-statement: later repeats the elaborated statement of {last}:B",
        ], findings.Select(finding => finding.Message));
    }

    [Fact]
    public void OnlyImplementationRecheckSelectsUntouchedRegOwners()
    {
        var fixture = new RuleFixture();
        const string reg = "Reg/D5/Owner.lean";
        fixture.Files[reg] = "prelude\n";
        fixture.Reports[reg] = new([], [new("A", "theorem", "same", []), new("B", "theorem", "same", [])]);
        var ordinary = fixture.Build(RawChangeSet.CreateWithKinds([
            (RuleFixture.RingPath, RawChangeKind.Copied), ("D5/Absent.lean", RawChangeKind.Deleted),
            (reg, RawChangeKind.Modified)]));
        Assert.False(DuplicateStatementAdvisory.IsAffectedBy(ordinary));
        Assert.Empty(DuplicateStatementAdvisory.Evaluate(ordinary));
        var recheck = DeltaRuleContext.Create(ordinary.Current, ordinary.Baseline, ordinary.Policy,
            ordinary.Lean, ordinary.Changes, ordinary.MetaEvaluation,
            ruleInputChanges: RawChangeSet.Create(["tools/StrataLint.Engine/Rules/RepositoryRules.cs"]));
        Assert.True(DuplicateStatementAdvisory.IsAffectedBy(recheck));
        Assert.Equal(reg, Assert.Single(DuplicateStatementAdvisory.Evaluate(recheck)).Path);
    }

    [Fact]
    public void FilterPrecedesAddressAccessAndMalformedEligibleRowStillFails()
    {
        var seed = new RuleFixture().Build();
        DeltaRuleContext Context(params LeanDeclaration[] rows) =>
            DeltaRuleContext.Create(seed.Current, seed.Baseline, seed.Policy,
                AcceptedLeanClosure.Create(LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>
                    { [RuleFixture.RingPath] = new([], [.. rows]) })),
                RawChangeSet.Create([RuleFixture.RingPath]), seed.MetaEvaluation);
        var malformed = new LeanDeclaration("authored", "theorem", null!, []);
        var excluded = Context(malformed with { IncludeInStatement = false, Name = null! },
            malformed with { Kind = "axiom", Name = null! }, malformed with { Name = "x.match_1_2.y" });
        Assert.Empty(DuplicateStatementAdvisory.Evaluate(excluded));
        var broken = Context(malformed);
        Assert.True(DuplicateStatementAdvisory.IsAffectedBy(broken));
        Assert.Throws<NullReferenceException>(() => DuplicateStatementAdvisory.Evaluate(broken));
        Assert.Empty(DuplicateStatementAdvisory.Evaluate(Context()));
    }

    [Fact]
    public void CollidingCandidateIsStillAdmittedUnderTheFullActiveCatalog()
    {
        var fixture = CollidingCandidate();
        fixture.AddDigestionCoverageTarget();

        var completed = Execute(fixture);

        var diagnostic = Assert.Single(completed.Diagnostics.Where(d => d.RuleId == RuleId.CreateKnown(28)));
        Assert.Equal(RuleId.CreateKnown(28), diagnostic.RuleId);
        Assert.Null(AdmissionEngine.RejectIfNeeded(
            completed,
            MetaEvaluationProfile.ForClear(Clear())));
    }

    [Fact]
    public void PreexistingDuplicateInUntouchedModulesIsSilent()
    {
        var fixture = Pair(leftTouched: false, rightTouched: false);
        fixture.AddStatementModule(
            "D5/S3/Weil/TouchedElsewhere",
            "D5.S3.Weil.TouchedElsewhere.unrelated",
            RuleFixture.DistinctStatementType,
            touched: true);

        Assert.Empty(Evaluate(fixture));
    }

    [Fact]
    public void PreexistingDuplicateFixtureIsLawfulUnderTheFullActiveCatalog()
    {
        var fixture = Pair(leftTouched: false, rightTouched: false);
        fixture.AddDigestionCoverageTarget();

        var completed = Execute(fixture);

        Assert.Empty(completed.Diagnostics);
        var active = RuleCatalog.Default.Descriptors
            .Where(static descriptor => descriptor.Lifecycle is RuleLifecycle.Active)
            .Select(static descriptor => descriptor.Id)
            .OrderBy(static id => id.Value, StringComparer.Ordinal);
        var accounted = completed.ExecutedRules
            .Concat(completed.SkippedRules)
            .OrderBy(static id => id.Value, StringComparer.Ordinal);
        Assert.Equal(active, accounted);
    }

    [Fact]
    public void AdvisoryIsSkippedWhenNoManagedLeanSourceChanged()
    {
        var completed = Execute(Pair(leftTouched: false, rightTouched: false));

        Assert.Contains(RuleId.CreateKnown(28), completed.SkippedRules);
        Assert.DoesNotContain(RuleId.CreateKnown(28), completed.ExecutedRules);
    }

    [Fact]
    public void DuplicateAcrossTwoTouchedModulesIsObservedOnce()
    {
        var diagnostic = Assert.Single(Evaluate(Pair(leftTouched: true, rightTouched: true)));

        Assert.Equal(RuleFixture.DuplicateLeftGid + ".lean", diagnostic.Path);
    }

    [Fact]
    public void DistinctStatementsInTouchedModulesAreSilent()
    {
        var fixture = new RuleFixture();
        fixture.AddStatementModule(
            RuleFixture.DuplicateLeftGid,
            "D5.S0.Carrier.DuplicateLeft.channel_monotone",
            RuleFixture.DuplicateStatementType);
        fixture.AddStatementModule(
            RuleFixture.DuplicateRightGid,
            "D5.S1.Phase.DuplicateRight.dpi_defect",
            RuleFixture.DistinctStatementType,
            touched: true);

        Assert.Empty(Evaluate(fixture));
    }

    [Theory]
    [MemberData(nameof(GeneratedNames))]
    public void GeneratedNamesAreOutsideTheAdvisory(string declarationName)
    {
        Assert.Empty(Evaluate(CollidingCandidate(declarationName)));
    }

    [Theory]
    [MemberData(nameof(HumanNamesResemblingGeneratedOnes))]
    public void HumanNamesResemblingGeneratedOnesStillReportTheDuplicate(string declarationName)
    {
        var diagnostic = Assert.Single(Evaluate(CollidingCandidate(declarationName)));

        Assert.Contains(declarationName, diagnostic.Message, StringComparison.Ordinal);
    }

    // The census that motivated this rule found automatic instances to be the
    // largest source of colliding statements; the inspector records the Prop-valued
    // ones as theorems (caught by the inst marker clause), and this case pins the
    // def-recorded direction. Neither is proof work anybody duplicated.
    [Fact]
    public void AutomaticInstanceDefinitionsAreOutsideTheAdvisory()
    {
        var fixture = new RuleFixture();
        fixture.AddStatementModule(
            RuleFixture.DuplicateLeftGid,
            "D5.S0.Carrier.DuplicateLeft.instFixtureLeft",
            RuleFixture.DuplicateStatementType,
            kind: "def");
        fixture.AddStatementModule(
            RuleFixture.DuplicateRightGid,
            "D5.S1.Phase.DuplicateRight.instFixtureRight",
            RuleFixture.DuplicateStatementType,
            kind: "def",
            touched: true);

        Assert.Empty(Evaluate(fixture));
    }

    [Fact]
    public void TheoremExcludedFromStatementIdentityIsOutsideTheAdvisory()
    {
        var fixture = new RuleFixture();
        fixture.AddStatementModule(
            RuleFixture.DuplicateLeftGid,
            "D5.S0.Carrier.DuplicateLeft.channel_monotone",
            RuleFixture.DuplicateStatementType);
        fixture.AddStatementModule(
            RuleFixture.DuplicateRightGid,
            "D5.S1.Phase.DuplicateRight.dpi_defect",
            RuleFixture.DuplicateStatementType,
            includeInStatement: false,
            touched: true);

        Assert.Empty(Evaluate(fixture));
    }

    private static RuleFixture CollidingCandidate(
        string declarationName = "D5.S1.Phase.DuplicateRight.dpi_defect")
    {
        var fixture = new RuleFixture();
        fixture.AddStatementModule(
            RuleFixture.DuplicateLeftGid,
            "D5.S0.Carrier.DuplicateLeft.channel_monotone",
            RuleFixture.DuplicateStatementType);
        fixture.AddStatementModule(
            RuleFixture.DuplicateRightGid,
            declarationName,
            RuleFixture.DuplicateStatementType,
            touched: true);
        return fixture;
    }

    private static RuleFixture Pair(bool leftTouched, bool rightTouched)
    {
        var fixture = new RuleFixture();
        fixture.AddStatementModule(
            RuleFixture.DuplicateLeftGid,
            "D5.S0.Carrier.DuplicateLeft.channel_monotone",
            RuleFixture.DuplicateStatementType,
            touched: leftTouched);
        fixture.AddStatementModule(
            RuleFixture.DuplicateRightGid,
            "D5.S1.Phase.DuplicateRight.dpi_defect",
            RuleFixture.DuplicateStatementType,
            touched: rightTouched);
        return fixture;
    }

    private static ImmutableArray<Diagnostic> Evaluate(RuleFixture fixture) =>
        RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(28), fixture.Build()).Diagnostics;

    private static CompletedRuleSet Execute(RuleFixture fixture) =>
        Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(fixture.Build())).Capability;

    private static MetaClear Clear() =>
        Assert.IsType<BootstrapOutcome.Clear>(
            BootstrapGate.Evaluate(RawChangeSet.Create([RuleFixture.BlueprintPath]))).Capability;
}
