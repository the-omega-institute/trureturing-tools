using System.Collections.Immutable;
using StrataLint.Engine;
using static StrataLint.TestSupport.UtilityAdmissionTestSupport;

namespace StrataLint.Rules.Tests;

public sealed class UtilityAdmissionRuleTests
{
    [Fact]
    public void SelectionUsesRawBytesAndBaselinePinsInChangeOrder()
    {
        const string root = "Golden/Frozen/state/";
        var current = ImmutableDictionary.CreateBuilder<RepoPath, RepositoryFile>();
        var baseline = ImmutableDictionary.CreateBuilder<RepoPath, RepositoryFile>();
        var names = new[] { root + "invalid", "D5/Z.lean", "D5/Deleted.lean", "D5/X.Lean",
            "D5/Same.lean", "D5/Pinned.lean", root + "D5/Repeat.lean.json", "D5/.lean",
            "D5/A.lean", "D5/Empty.lean", root + "D5/A.lean.json", "Golden/Frozen/stateful/other" };
        foreach (var name in names)
        {
            var path = RepoPath.CreateKnown(name);
            if (name != "D5/Deleted.lean")
                current.Add(path, new RepositoryFile(path, name == "D5/Empty.lean" ? default : [255, 0], "text"));
            if (name is "D5/Deleted.lean" or "D5/Z.lean" or "D5/Pinned.lean" or root + "D5/Repeat.lean.json")
                baseline.Add(path, new RepositoryFile(path, [255, 1], "text"));
            if (name is "D5/Same.lean" or "D5/Empty.lean")
                baseline.Add(path, new RepositoryFile(path, name == "D5/Empty.lean" ? [] : [255, 0], "other"));
        }
        foreach (var name in new[] { "D5/Pinned.lean", "D5/.lean" })
        {
            var pin = RepoPath.CreateKnown(root + name + ".json");
            baseline.Add(pin, new RepositoryFile(pin, [], ""));
        }

        var selected = UtilityAdmissionRule.SelectInputPaths(RepositorySnapshot.Create(current.ToImmutable()),
            RepositorySnapshot.Create(baseline.ToImmutable()), RawChangeSet.Create(names));
        var expected = new[] { root + "invalid", "D5/Z.lean", "D5/.lean", "D5/A.lean", root + "D5/A.lean.json" };
        Assert.Equal(expected, selected.Select(p => p.Value));
        Assert.Equal(expected, selected.Select(p => p.Value));
    }

    [Fact]
    public void SelectionDoesNotReadPastAHitAndCanResumeAfterAFailedBodyRead()
    {
        var changes = RawChangeSet.Create(["D5/Z.lean", "D5/Bad.lean", "D5/A.lean"]);
        var paths = changes.Paths;
        var files = paths.ToImmutableDictionary(p => p, p => new RepositoryFile(p, [42], ""));
        var baseline = RepositorySnapshot.Create(ImmutableDictionary<RepoPath, RepositoryFile>.Empty
            .Add(paths[1], null!));
        var selected = UtilityAdmissionRule.SelectInputPaths(RepositorySnapshot.Create(files), baseline, changes);
        Assert.True(selected.Any());
        using var cursor = selected.GetEnumerator();
        Assert.True(cursor.MoveNext());
        Assert.Same(paths[0], cursor.Current);
        Assert.Throws<NullReferenceException>(() => cursor.MoveNext());
        Assert.True(cursor.MoveNext());
        Assert.Same(paths[2], cursor.Current);
        Assert.False(cursor.MoveNext());
        Assert.Same(paths[0], selected.First());
    }

    [Fact]
    public void ProtectedHeaderCanWakeTheRuleAfterBothInputPredicatesMiss()
    {
        var fixture = new RuleFixture();
        AddExistingFrozenState(fixture);
        var changes = RawChangeSet.Create([RuleFixture.RingPath]);
        var seed = fixture.BuildScopeProbe(changes);
        var path = changes.Paths.Single();
        var original = seed.Current.Files[path];
        var candidate = new RepositoryFile(path, original.RawBytes,
            WithUtility(original.Text, "kind=certified-instance; basis=terminal=task:D5-T0001"));
        var current = RepositorySnapshot.Create(seed.Current.Files.SetItem(path, candidate));
        var context = DeltaRuleContext.Create(current, seed.Current, seed.Policy, seed.Lean, changes,
            seed.MetaEvaluation);

        Assert.False(context.RuleImplementationChanged);
        Assert.False(DeclaredTemplateBindingRule.IsAffectedBy(context));
        Assert.Empty(UtilityAdmissionRule.SelectInputPaths(current, seed.Current, changes));
        Assert.True(UtilityAdmissionRule.IsAffectedBy(context));
    }

    [Fact]
    public void FirstFreezeWithoutUtilityIsBlocked()
    {
        AssertBlockedObservationPair(
            EvaluateFirstFreeze(utility: null),
            "UTILITY-MISSING",
            "kind=unparsed basis=n/a target=n/a");
    }

    [Fact]
    public void BlockedFirstFreezeStillEmitsObserve()
    {
        var missingReport = new RuleFixture();
        missingReport.Files[RuleFixture.RingPath] = WithUtility(
            missingReport.Files[RuleFixture.RingPath],
            "kind=certified-instance; basis=terminal=task:D5-T0001");
        missingReport.Reports.Remove(RuleFixture.RingPath);

        var cases = new[]
        {
            (
                Diagnostics: EvaluateFirstFreeze(utility: null),
                BlockCode: "UTILITY-MISSING",
                ObservationFields: "kind=unparsed basis=n/a target=n/a"),
            (
                Diagnostics: EvaluateFirstFreeze(
                    "kind=certified-instance; basis=terminal=task:D5-T0001; role=answer"),
                BlockCode: "UTILITY-SYNTAX",
                ObservationFields: "kind=unparsed basis=n/a target=n/a"),
            (
                Diagnostics: EvaluateFirstFreeze(
                    "kind=checker; basis=terminal=task:D5-T0001"),
                BlockCode: "UTILITY-INSTANCE-MISSING",
                ObservationFields: "kind=checker basis=terminal target=task:D5-T0001"),
            (
                Diagnostics: EvaluateFirstFreeze(
                    "kind=numeric-reduction; basis=consumer=D5/S0/Carrier/Ring.goldenRing"),
                BlockCode: "UTILITY-PREMISES-MISSING",
                ObservationFields: "kind=numeric-reduction basis=consumer target=D5/S0/Carrier/Ring.goldenRing"),
            (
                Diagnostics: EvaluateFirstFreeze(
                    "kind=numeric-reduction; basis=consumer=D5/S0/Carrier/Ring.missing; premises=D5/S0/Carrier/Ring.goldenRing"),
                BlockCode: "UTILITY-TARGET-DANGLING",
                ObservationFields:
                    "kind=numeric-reduction basis=consumer target=D5/S0/Carrier/Ring.missing"),
            (
                Diagnostics: EvaluateFirstFreeze(missingReport, validateLean: false),
                BlockCode: "UTILITY-INPUT-UNKNOWN",
                ObservationFields:
                    "kind=certified-instance basis=terminal target=task:D5-T0001"),
            (
                Diagnostics: EvaluateFirstFreeze(AtomUtilityFixture(
                    "sha256:0000000000000000000000000000000000000000000000000000000000000000")),
                BlockCode: "UTILITY-TARGET-DANGLING",
                ObservationFields:
                    $"kind=bounded-enumeration basis=refutes target=atom:{RuleFixture.FixtureAtomId}"),
            (
                Diagnostics: EvaluateFirstFreeze(
                    "kind=numeric-reduction; "
                    + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing"),
                BlockCode: "UTILITY-CONSUMER-UNREACHABLE",
                ObservationFields:
                    "kind=numeric-reduction basis=consumer "
                    + "target=D5/S0/Carrier/ValuesBinding.fixtureValue"),
        };

        foreach (var testCase in cases)
        {
            AssertBlockedObservationPair(
                testCase.Diagnostics,
                testCase.BlockCode,
                testCase.ObservationFields);
        }
    }

    [Fact]
    public void UnknownUtilityRoleIsRejected()
    {
        AssertBlockedObservationPair(
            EvaluateFirstFreeze(
                "kind=certified-instance; basis=terminal=task:D5-T0001; role=answer"),
            "UTILITY-SYNTAX",
            "kind=unparsed basis=n/a target=n/a");
    }

    [Fact]
    public void PendingConsumerIsRejected()
    {
        AssertBlockedObservationPair(
            EvaluateFirstFreeze(
                "kind=certified-instance; basis=pending-consumer=D5/S0/Carrier/Ring.goldenRing"),
            "UTILITY-SYNTAX",
            "kind=unparsed basis=n/a target=n/a");
    }

    [Fact]
    public void CheckerWithoutInstanceIsBlocked()
    {
        AssertBlockedObservationPair(
            EvaluateFirstFreeze("kind=checker; basis=terminal=task:D5-T0001"),
            "UTILITY-INSTANCE-MISSING",
            "kind=checker basis=terminal target=task:D5-T0001");
    }

    [Fact]
    public void ReductionWithoutPremisesIsBlocked()
    {
        AssertBlockedObservationPair(
            EvaluateFirstFreeze(
                "kind=numeric-reduction; basis=consumer=D5/S0/Carrier/Ring.goldenRing"),
            "UTILITY-PREMISES-MISSING",
            "kind=numeric-reduction basis=consumer target=D5/S0/Carrier/Ring.goldenRing");
    }

    [Fact]
    public void DanglingConsumerDeclarationIsBlocked()
    {
        var diagnostics = EvaluateFirstFreeze(
            "kind=numeric-reduction; basis=consumer=D5/S0/Carrier/Ring.missing; premises=D5/S0/Carrier/Ring.goldenRing");

        var diagnostic = Assert.Single(
            diagnostics,
            item => item.AdmissionEffect is AdmissionEffect.Block);
        Assert.Contains(
            $"UTILITY-TARGET-DANGLING module={RuleFixture.RingPath}",
            diagnostic.Message,
            StringComparison.Ordinal);
        Assert.Contains("target=D5/S0/Carrier/Ring.missing", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacySixLineHeaderStillParses()
    {
        var fixture = new RuleFixture();

        Assert.True(RepositoryRules.TryHeader(
            fixture.Files[RuleFixture.RingPath],
            out var header));
        Assert.Null(header.Utility);
    }

    [Fact]
    public void SevenLineHeaderCapturesUtility()
    {
        var fixture = new RuleFixture();
        const string utility = "kind=certified-instance; basis=terminal=task:D5-T0001";

        Assert.True(RepositoryRules.TryHeader(
            WithUtility(fixture.Files[RuleFixture.RingPath], utility),
            out var header));
        Assert.Equal(utility, header.Utility);
    }

    [Fact]
    public void HeaderUtilityLineRequiresSpaceAfterColonAcrossEntries()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath].Replace(
            "   anchors: []\n",
            "   anchors: []\n   utility:none\n",
            StringComparison.Ordinal);

        Assert.False(RepositoryRules.TryHeader(
            fixture.Files[RuleFixture.RingPath],
            out _));

        var diagnostic = Assert.Single(RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(12),
            fixture.Build(RawChangeSet.Create([RuleFixture.RingPath]))).Diagnostics);
        Assert.Equal(AdmissionEffect.Block, diagnostic.AdmissionEffect);
        Assert.Equal(RuleFixture.RingPath, diagnostic.Path);
    }

    [Fact]
    public void BodyOnlyFrozenLeanEditChecksRegistrationsWithoutUtilityReadmission()
    {
        var fixture = new RuleFixture();
        AddExistingFrozenState(fixture);
        fixture.Files[RuleFixture.RingPath] += "-- body-only change\n";
        var context = fixture.Build(RawChangeSet.Create([RuleFixture.RingPath]));

        Assert.True(UtilityAdmissionRule.IsAffectedBy(context));
        Assert.Empty(UtilityAdmissionRule.Evaluate(context));
    }

    [Fact]
    public void RuleImplementationChangeWakesWithoutExpandingFirstFreezeSet()
    {
        const string implementation =
            "tools/StrataLint.Engine/Rules/TheoryGeneration/UtilityAdmissionRule.cs";
        var fixture = new RuleFixture();
        fixture.Files[implementation] = "// candidate rule implementation\n";
        var context = fixture.Build(RawChangeSet.Create([implementation]));

        Assert.True(UtilityAdmissionRule.IsAffectedBy(context));
        Assert.Empty(RuleCatalog.Default.EvaluateSingle(UtilityAdmissionTestSupport.UtilityRuleId, context).Diagnostics);
    }

    [Theory]
    [InlineData("atom:0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("task:D5-T0099")]
    public void DanglingSoftTargetIsBlocked(string target)
    {
        var diagnostic = Assert.Single(EvaluateFirstFreeze(
            $"kind=checker; basis=terminal={target}; instance=D5/S0/Carrier/Ring.goldenRing"),
            item => item.AdmissionEffect is AdmissionEffect.Block);

        Assert.Contains(
            $"UTILITY-TARGET-DANGLING module={RuleFixture.RingPath} target={target}",
            diagnostic.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RefutesGidIsObservedNotBlocked()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = WithUtility(fixture.Files[RuleFixture.RingPath],
            AddRefutationEvidence(fixture, "kind=bounded-enumeration; basis=refutes=gid:" + UtilityAdmissionTestSupport.Claim));
        var diagnostics = EvaluateFirstFreeze(fixture);

        AssertSoftObservation(
            diagnostics,
            "kind=bounded-enumeration basis=refutes "
            + "target=gid:" + UtilityAdmissionTestSupport.Claim);
    }
}
