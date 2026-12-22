using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class Sl017LiteratureScopeTests
{
    private const string InvalidQueries = """
        schema_version: 1
        queries:
          - id: bad-query
            target_gid: D5/S0/Carrier/Ring
        """;

    [Fact]
    public void Sl017DoesNotRunInCurrentPhase()
    {
        var fixture = Fixture();
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath].Replace(
            "anchors: []",
            "anchors: [mathlib/module/Mathlib.Data.Nat.Fib.Zeckendorf]",
            StringComparison.Ordinal);
        fixture.Baseline[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath];
        var current = fixture.Build().CurrentFacts;

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.ExecuteCurrent(current)).Capability;

        Assert.DoesNotContain(
            completed.Diagnostics,
            diagnostic => diagnostic.RuleId == RuleId.CreateKnown(17));
        Assert.DoesNotContain(RuleId.CreateKnown(17), completed.ExecutedRules);
    }

    [Fact]
    public void Sl017UnchangedInvalidLiteratureIsIgnoredOnManagedLeanDelta()
    {
        var fixture = Fixture();
        var changedPath = RuleFixture.ValuesBindingPath;

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(fixture.Build(RawChangeSet.Create([changedPath])))).Capability;

        Assert.Contains(RuleId.CreateKnown(17), completed.ExecutedRules);
        Assert.DoesNotContain(
            completed.Diagnostics,
            diagnostic => diagnostic.RuleId == RuleId.CreateKnown(17));
    }

    [Fact]
    public void Sl017ReportsInvalidLiteratureWhenQueriesChange()
    {
        var fixture = Fixture();

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(
                fixture.Build(RawChangeSet.Create(["Library/queries.yaml"])))).Capability;

        Assert.Contains(RuleId.CreateKnown(17), completed.ExecutedRules);
        Assert.Contains(
            completed.Diagnostics,
            diagnostic => diagnostic.RuleId == RuleId.CreateKnown(17)
                && diagnostic.Path == "Library/queries.yaml"
                && diagnostic.Message.Contains("invalid or duplicate query id", StringComparison.Ordinal));
    }

    [Fact]
    public void Sl017StillExecutesWhenItsImplementationClosureChanges()
    {
        var fixture = Fixture();
        const string implementationPath =
            "tools/StrataLint.Engine/Rules/RepositoryRules.Content.cs";

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(
                fixture.Build(RawChangeSet.Create([implementationPath])))).Capability;

        Assert.Contains(RuleId.CreateKnown(17), completed.ExecutedRules);
        Assert.Contains(
            completed.Diagnostics,
            diagnostic => diagnostic.RuleId == RuleId.CreateKnown(17)
                && diagnostic.Path == "Library/queries.yaml"
                && diagnostic.Message.Contains("invalid or duplicate query id", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "required governance document is missing")]
    [InlineData("", "document is empty")]
    [InlineData("queries: []\nqueries: []", "duplicate key 'queries' on line 2")]
    [InlineData("queries: null", "queries must be a list")]
    public void Sl017PreservesDocumentFailures(string? text, string expected)
    {
        var fixture = new RuleFixture();
        if (text is null) fixture.Files.Remove("Library/queries.yaml");
        else fixture.Files["Library/queries.yaml"] = text;
        var result = RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(17),
            fixture.BuildScopeProbe(RawChangeSet.Create(["Library/queries.yaml"])));
        Assert.Equal(expected, Assert.Single(result.Diagnostics).Message);
    }

    [Fact]
    public void Sl017ReportsInQueryOrderBeforeAnchorFindings()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath]
            .Replace("anchors: []", "anchors: [lit/sos1957threegap]", StringComparison.Ordinal);
        fixture.Files["Library/queries.yaml"] = """
            queries:
              - id: 17
                source_path: ../absent
              - id: bad
                target_gid: D5/E/S0/Carrier/Ring
                source_path: null
                pending_case: D5-T0017
              - id: D5-Q0001
                target_gid: D5/L/missing
                source_path: Library/absent.md
                pending_case: 17
              - id: D5-Q0001
                target_gid: D5/E/no--unknown
                doi: 10.1000/fixture
            """;
        var result = RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(17),
            fixture.BuildScopeProbe(RawChangeSet.Create(["Library/queries.yaml", RuleFixture.RingPath])));
        Assert.Equal(new[]
        {
            "query entry needs an id",
            "invalid or duplicate query id bad",
            "query bad has noncanonical target: Evidence GID needs an explicit supported artifact kind tag",
            "query bad source path is not workspace-relative",
            "query bad has unresolved pending case D5-T0017",
            "query D5-Q0001 source path is missing: Library/absent.md",
            "query D5-Q0001 target GID is missing: D5/L/missing",
            "query D5-Q0001 needs DOI/arXiv or a pending case",
            "invalid or duplicate query id D5-Q0001",
            "query D5-Q0001 has noncanonical target: target inverse is not an identity",
            "anchor 'lit/sos1957threegap' cannot be decided against the Lean import graph; only lake/module and mathlib/module anchors are verifiable there",
        }, result.Diagnostics.Select(d => d.Message));
        Assert.Equal(RuleFixture.RingPath, result.Diagnostics[^1].Path);
    }

    [Fact]
    public void Sl017RetainsOrdinalKeysAndIgnoresRetiredPositions()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] += "-- TASK D5-T00979\n";
        fixture.Files["Library/queries.yaml"] = """
            queries:
              - id: D5-Q0097
                target_gid: D5/L/missing
                pending_case: D5-T0097
                source_path: D5/S0/Carrier/Ring.lean
                source_line: bogus
                fragment_sha256: []
              - id: "D5-Q0097\n"
                target_gid: D5/S0/Carrier/Ring
                doi: bad
                arxiv: "ARxIV:0000.12345V01\n"
              - id: D5-Q0098
                target_gid: D5/L/missing
                pending_case: "D5-T0097\n"
            """;
        var result = RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(17),
            fixture.BuildScopeProbe(RawChangeSet.Create(["Library/queries.yaml"])));
        Assert.Equal("query D5-Q0098 has unresolved pending case D5-T0097\n",
            Assert.Single(result.Diagnostics).Message);
    }

    private static RuleFixture Fixture()
    {
        var fixture = new RuleFixture();
        fixture.Files["Library/queries.yaml"] = InvalidQueries;
        fixture.Baseline["Library/queries.yaml"] = InvalidQueries;
        return fixture;
    }
}
