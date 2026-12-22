using System.Reflection;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class CurrentDeltaContractTests
{
    [Fact]
    public void CurrentContextHasNoHistoryCapabilities()
    {
        var history = typeof(CurrentRuleContext).FindMembers(MemberTypes.Property,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            static (member, _) => member.Name is "Baseline" or "Changes" or "RuleImplementationChanged", null);
        Assert.Empty(history);
        Assert.False(typeof(CurrentRuleContext).IsAssignableFrom(typeof(DeltaRuleContext)));
    }

    [Fact]
    public void CurrentJudgesExistingInvalidSourceWithoutChanges()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = "def invalidHeader : Nat := 0\n";
        fixture.Changes.Clear();
        var data = fixture.BuildForRuleCompatibility();
        var context = CurrentRuleContext.Create(data.Current, data.Policy, data.Lean);
        var result = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(12), context);
        Assert.Contains(result.Diagnostics, finding => finding.Path == RuleFixture.RingPath);
    }

    [Fact]
    public void Sl004PreservesFileOrderAndChecksBlueprintBeforeEvidence()
    {
        var fixture = new RuleFixture();
        var source = fixture.Files[RuleFixture.RingPath];
        const string blueprint = "D5/B/S0/Carrier/Ring";
        const string waiver = "none(waiver:pure-definition)";
        const string evidence = "D5/E/S0/Carrier/Ring.result--json";
        const string other = "D5/X_Frontier/Other.lean";
        fixture.Files.Remove(RuleFixture.BlueprintPath);
        fixture.Files[RuleFixture.RingPath] = source.Replace(waiver, evidence);
        fixture.Files[other] = source.Replace(blueprint, "none(waiver:\u0085\u3000)")
            .Replace(waiver, blueprint);
        fixture.Files["Reg/" + other] = fixture.Files[other];
        fixture.Files[RuleFixture.ValuesBindingPath] = source.Replace("digest:", "Digest:");
        fixture.Reports[other] = new([], []);
        fixture.Reports["Reg/" + other] = new([], []);
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([]));
        var id = RuleId.CreateKnown(4);
        var result = RuleCatalog.Default.EvaluateCurrentSingle(id, context.CurrentFacts).Diagnostics;
        var expected = new Dictionary<string, string[]>
        {
            [RuleFixture.RingPath] = ["missing mirror Blueprint/D5/S0/Carrier/Ring.md",
                "missing evidence mirror Evidence/D5/S0/Carrier/Ring.result.json"],
            [other] = ["mirror-B waiver has no reason", "mirror-E must be a full GID or explicit waiver"],
        };
        Assert.Equal(context.Current.Files.Keys.Where(p => expected.ContainsKey(p.Value))
            .SelectMany(p => expected[p.Value].Select(message => (p.Value, message))),
            result.Select(d => (d.Path, d.Message)));
        Assert.All(result, d => Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect));
        Assert.Empty(RuleCatalog.Default.EvaluateDeltaSingle(id, context).Diagnostics);
    }

    [Theory]
    [InlineData(" D5/B/S0/Carrier/Ring ", "D5/E/S0/Carrier/Ring.result--json", null)]
    [InlineData("none(waiver:))", "none(waiver:\u200b)", null)]
    [InlineData("D5/B/S0/Carrier/Ring.x", "none(waiver:a)", "mirror-B must be a full GID or explicit waiver")]
    [InlineData("none(waiver:a)", "none(waiver:)", "mirror-E waiver has no reason")]
    [InlineData("none(waiver:a)", "D5/E/S0/Carrier/Ring--json", "mirror-E must be a full GID or explicit waiver")]
    public void Sl004UsesCanonicalTargetsAndOnlyInspectsWaiverContents(string b, string e, string? error)
    {
        var fixture = new RuleFixture();
        fixture.Files["Evidence/D5/S0/Carrier/Ring.result.json"] = "not JSON";
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath]
            .Replace("D5/B/S0/Carrier/Ring", b).Replace("none(waiver:pure-definition)", e);
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([]));
        var result = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(4), context.CurrentFacts);
        if (error is null) Assert.Empty(result.Diagnostics);
        else Assert.Equal(error, Assert.Single(result.Diagnostics).Message);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(34)]
    public void HistoricalAdmissionScopesRemainDeltaOnly(int rule)
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.BlueprintSourcePath] = "// issue #123, digestion atom_id\n";
        fixture.Files["tools/scripts/workflow/bad.sh"] = "git show old:program | bash\n";
        fixture.Files[RuleFixture.FixtureBackfillAtomPath] = "not valid yaml: [\n";
        var data = fixture.BuildForRuleCompatibility();
        var current = CurrentRuleContext.Create(data.Current, data.Policy, data.Lean);
        Assert.Empty(RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(rule), current).Diagnostics);
    }

    [Fact]
    public void ComposedEvaluationMatchesCurrentPlusDeltaWithoutDuplicateFindings()
    {
        var fixture = new RuleFixture();
        fixture.ChangeHeartSignature();
        var delta = fixture.BuildForRuleCompatibility(RawChangeSet.Create(fixture.Changes));
        var current = CurrentRuleContext.Create(delta.Current, delta.Policy, delta.Lean);
        var id = RuleId.CreateKnown(8);
        var common = RuleCatalog.Default.EvaluateCurrentSingle(id, current).Diagnostics;
        var differences = RuleCatalog.Default.EvaluateDeltaSingle(id, delta).Diagnostics;
        var composed = RuleCatalog.Default.EvaluateSingle(id, delta).Diagnostics;
        Assert.Equal(common.Concat(differences).ToArray(), composed.ToArray());
        Assert.Single(differences, finding => finding.Path == RuleFixture.HeartsPath);
    }
}
