using TestProjectTopologyPolicy = StrataLint.Engine.RepositoryRules;

namespace StrataLint.Engine.Tests;

public sealed partial class TestProjectTopologyPolicyTests
{
    [Fact]
    public void DuplicateIdentityKeepsFirstPathSpellingInEachSnapshot()
    {
        var last = Production("Zulu", "SHARED");
        var first = Production("Alpha", "Shared");
        var respelled = Production("Alpha", "shared") with { Content = first.Content };
        var result = TestProjectTopologyPolicy.Evaluate(Snapshot(last, first), Snapshot(last, respelled));

        // Debt equality itself ignores the spelling of both identities.
        Assert.Equal(new[] { ("Shared", "Shared"), ("Shared", "Shared.Tests") },
            result.BaseDebt.Select(item => (item.Subject, item.Related)));
        Assert.Equal(new[] { ("shared", "shared"), ("shared", "shared.Tests") },
            result.CandidateDebt.Select(item => (item.Subject, item.Related)));
        Assert.Empty(result.IntroducedDebt);
        Assert.Empty(result.RemovedDebt);
        Assert.True(result.RequiresStrictReduction);
        Assert.False(result.IsAccepted);
    }

    [Fact]
    public void EqualSizedReplacementReportsIntroductionsBeforeStrictReductionInOrdinalOrder()
    {
        var lower = Production("alpha", "alpha");
        var upper = Production("Beta", "Beta");
        var result = TestProjectTopologyPolicy.Evaluate(
            Snapshot(lower, upper),
            Snapshot(lower, upper, OwnedTest("alpha.Tests", "alpha.Tests"), OwnedTest("Beta.Tests", "Beta.Tests")));

        Assert.True(result.RequiresStrictReduction);
        Assert.False(result.IsAccepted);
        Assert.Equal([
            Debt("missing-owned-project", "Beta", "Beta.Tests"),
            Debt("missing-owned-project", "alpha", "alpha.Tests"),
        ], result.RemovedDebt.ToArray());
        Assert.Equal("candidate introduces topology debt: missing-expected-production-reference Beta.Tests -> Beta, "
            + "missing-expected-production-reference alpha.Tests -> alpha", result.Message);
    }

    [Fact]
    public void ReorderingOnlyRegisteredReferencesTouchesInheritedOwnershipDebt()
    {
        var product = Production("Core", "Core");
        var test = OwnedTest("Core.Tests", "Core.Tests", "../../Core/Core.csproj", "../../NewProduct/NewProduct.csproj");
        var references = test.Registration.References;
        var reordered = test with
        {
            Registration = test.Registration with { References = [references[1], references[0]] },
        };
        var result = TestProjectTopologyPolicy.Evaluate(HarnessWorld(product, test), HarnessWorld(product, reordered));

        Assert.Equal([Debt("extra-production-reference", "Core.Tests", "NewProduct")], result.BaseDebt.ToArray());
        Assert.Equal(result.BaseDebt.ToArray(), result.CandidateDebt.ToArray());
        Assert.True(result.RequiresStrictReduction);
        Assert.False(result.IsAccepted);
        Assert.Equal("candidate touches inherited topology debt without strictly reducing it", result.Message);
    }

    [Fact]
    public void OwnedTestReferencesToHarnessAreDistinctByExactPathAndDoNotTriggerStrictReduction()
    {
        const string reference = "../StrataLint.ArchitectureTests/StrataLint.ArchitectureTests.csproj";
        var product = Production("Core", "Core");
        var harness = CrossCuttingHarness("../../Core/Core.csproj");
        var before = Snapshot(product, harness,
            OwnedTest("Core.Tests", "Core.Tests", "../../Core/Core.csproj", reference, reference));
        var after = Snapshot(product, harness,
            OwnedTest("Core.Tests", "Core.Tests", "../../Core/Core.csproj", reference.ToLowerInvariant()));

        Assert.Equal([Debt("owned-test-to-owned-test-reference", "Core.Tests", "StrataLint.ArchitectureTests")],
            TestProjectTopologyPolicy.CalculateDebt(before).ToArray());
        var result = TestProjectTopologyPolicy.Evaluate(before, after);
        Assert.Empty(result.CandidateDebt);
        Assert.False(result.RequiresStrictReduction);
        Assert.True(result.IsAccepted);
        Assert.Equal("candidate debt remains within the 1-identity protected-base set", result.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EitherParticipantInMergedOrphanDebtRequiresAGlobalReduction(int edited)
    {
        var tests = new[] { OwnedTest("A.Tests", "Lost.Tests"), OwnedTest("Z.Tests", "LOST.tests") };
        var harness = CrossCuttingHarness("../NewProduct.Tests/NewProduct.Tests.csproj");
        var before = HarnessWorld(harness, tests[0], tests[1]);
        tests[edited] = tests[edited] with { Content = tests[edited].Content + "\n" };

        var unchanged = TestProjectTopologyPolicy.Evaluate(before, HarnessWorld(harness, tests[0], tests[1]));
        Assert.True(unchanged.RequiresStrictReduction);
        Assert.False(unchanged.IsAccepted);

        var reduced = TestProjectTopologyPolicy.Evaluate(before, HarnessWorld(CrossCuttingHarness(), tests[0], tests[1]));
        Assert.True(reduced.RequiresStrictReduction);
        Assert.True(reduced.IsAccepted);
        Assert.Equal([Debt("orphan-owned-project", "Lost.Tests", "Lost")], reduced.CandidateDebt.ToArray());
        Assert.Equal("candidate debt strictly contracts from 2 to 1", reduced.Message);
    }

    [Fact]
    public void NewMissingTestIdentityTriggersReductionEvenWhenOwnerPathCaseDoesNotMatch()
    {
        var product = Production("Widget", "Widget");
        var result = TestProjectTopologyPolicy.Evaluate(Snapshot(product),
            Snapshot(product, OwnedTest("Widget.Tests", "widget.tests", "../../widget/Widget.csproj")));

        Assert.True(result.RequiresStrictReduction);
        Assert.False(result.IsAccepted);
        Assert.Empty(result.RemovedDebt);
        Assert.Equal([Debt("orphan-owned-project", "widget.tests", "widget")], result.IntroducedDebt.ToArray());
    }
}
