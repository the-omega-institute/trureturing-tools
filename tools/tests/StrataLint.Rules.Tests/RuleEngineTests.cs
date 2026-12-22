using System.Collections.Immutable;
using System.Text;
using StrataLint.Engine;

namespace StrataLint.Rules.Tests;

public sealed class RuleEngineTests
{
    public static TheoryData<int, string> BlockingCases => new()
    {
        { 1, "upward-import" },
        { 2, "sorry" },
        { 3, "file-capacity" },
        { 4, "mirror" },
        { 6, "badge" },
        { 8, "heart" },
        { 10, "generality" },
        { 11, "domain" },
        { 12, "header" },
        { 15, "formula" },
        { 17, "query" },
        { 19, "anomaly" },
        { 20, "axiom" },
        { 21, "future" },
        { 25, "blueprint-skeleton" },
        { 26, "legacy-scribe" },
        { 30, "base-judge" },
    };

    public static TheoryData<int, string> AffectedInputs => new()
    {
        { 11, RuleFixture.RingPath },
        { 15, "notes/new-artifact.txt" },
        { 22, RuleFixture.SyntheticProtectedPath },
        { 23, RuleFixture.BlueprintSourcePath },
        { 23, "Directory.Build.props" },
        { 25, RuleFixture.BlueprintPath },
        { 30, RuleFixture.StageScriptPath },
    };

    public static TheoryData<int, string?> UnaffectedInputs => new()
    {
        { 1, RuleFixture.BlueprintPath },
        { 2, RuleFixture.BlueprintPath },
        { 3, RuleFixture.BlueprintPath },
        { 4, "Chronicle/2026/07/10-old.md" },
        { 6, "tools/README.md" },
        { 8, RuleFixture.BlueprintPath },
        { 10, RuleFixture.BlueprintPath },
        { 11, "Chronicle/2026/07/10-old.md" },
        { 12, RuleFixture.BlueprintPath },
        { 15, null },
        { 17, "Chronicle/2026/07/10-old.md" },
        { 19, RuleFixture.BlueprintPath },
        { 20, RuleFixture.BlueprintPath },
        { 21, RuleFixture.BlueprintPath },
        { 22, RuleFixture.BlueprintPath },
        { 23, "Chronicle/2026/07/10-old.md" },
        { 25, "Chronicle/2026/07/10-old.md" },
        { 26, "Chronicle/2026/07/10-old.md" },
        { 30, RuleFixture.BlueprintPath },
    };

    [Theory]
    [MemberData(nameof(BlockingCases))]
    public void ActiveRuleHasGreenAndRedExecutableFixtures(int number, string mutation)
    {
        var green = new RuleFixture();
        if (number == 16)
        {

        }
        var greenContext = number == 3
            ? green.Build()
            : green.BuildScopeProbe(RawChangeSet.Create(green.Changes));
        var greenResult = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(number), greenContext);
        Assert.All(greenResult.Diagnostics, diagnostic =>
        {
            Assert.Equal(1, number);
            Assert.Equal(AdmissionEffect.Observe, diagnostic.AdmissionEffect);
            Assert.StartsWith("REG-IMPLEMENTATION debt:", diagnostic.Message, StringComparison.Ordinal);
        });
        Assert.Null(greenResult.DeferredCase);

        var red = new RuleFixture();
        if (number == 16)
        {

        }
        red.Apply(mutation);
        var changedPath = RuleFixture.ChangedPathForMutation(mutation);
        red.Changes.Clear();
        red.Changes.Add(changedPath);
        var redContext = number switch
        {
            3 => red.Build(RawChangeSet.Create([changedPath])),
            20 => red.BuildForRuleCompatibility(),
            _ => red.BuildScopeProbe(RawChangeSet.Create([changedPath])),
        };
        var redResult = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(number), redContext);

        Assert.NotEmpty(redResult.Diagnostics);
        if (number == 1)
            Assert.Contains(redResult.Diagnostics, diagnostic => diagnostic.AdmissionEffect == AdmissionEffect.Block);
        Assert.All(
            redResult.Diagnostics,
            diagnostic => Assert.Equal(RuleId.CreateKnown(number), diagnostic.RuleId));
        Assert.Null(redResult.DeferredCase);
    }

    [Theory]
    [MemberData(nameof(BlockingCases))]
    public void CandidateThatChangesBlockingRuleInputStillWakesAndRejects(
        int number,
        string mutation)
    {
        var fixture = new RuleFixture();
        if (number == 16)
        {

        }
        fixture.Apply(mutation);
        var changedPath = RuleFixture.ChangedPathForMutation(mutation);
        fixture.Changes.Clear();
        fixture.Changes.Add(changedPath);
        var context = number == 20
            ? fixture.BuildForRuleCompatibility()
            : number == 3
                ? fixture.Build(RawChangeSet.Create([changedPath]))
                : fixture.BuildScopeProbe(RawChangeSet.Create([changedPath]));

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(context)).Capability;

        Assert.Contains(RuleId.CreateKnown(number), completed.ExecutedRules);
        Assert.Contains(completed.Diagnostics, diagnostic => diagnostic.RuleId == RuleId.CreateKnown(number));
    }

    [Fact]
    public void Sl017ExecutesWhenAReferencedQueryTargetIsDeleted()
    {
        const string targetPath = "Library/notes/fixture-target.md";
        const string queries = """
            schema_version: 1
            queries:
              - id: D5-Q0099
                target_gid: D5/L/fixture-target
                doi: 10.1000/fixture
            """;
        var fixture = new RuleFixture();
        fixture.Files["Library/queries.yaml"] = queries;
        fixture.Baseline["Library/queries.yaml"] = queries;
        fixture.Baseline[targetPath] = "# Fixture target\n";

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(fixture.BuildScopeProbe(RawChangeSet.Create([targetPath])))).Capability;

        Assert.Contains(RuleId.CreateKnown(17), completed.ExecutedRules);
        Assert.Contains(completed.Diagnostics, diagnostic =>
            diagnostic.RuleId == RuleId.CreateKnown(17)
            && diagnostic.Path == "Library/queries.yaml"
            && diagnostic.Message.Contains("target GID is missing", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(15, "formula")]
    [InlineData(17, "query")]
    public void SourceFindingsSurviveAnEmptyScopedReport(int number, string mutation)
    {
        var fixture = new RuleFixture();
        fixture.Apply(mutation);
        var full = fixture.Build(RawChangeSet.Create([number == 17 ? "Library/queries.yaml" : "tools/scripts/workflow/ci-entry.sh"]));
        var scoped = DeltaRuleContext.Create(full.Current, full.Baseline, full.Policy,
            AcceptedLeanClosure.Create(LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>())),
            full.Changes, full.MetaEvaluation);
        var result = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(number), scoped);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.AdmissionEffect == AdmissionEffect.Block);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(17)]
    public void ScopedImportRulesCheckReportedOwnersAndDependenciesAcrossCandidateChanges(int number)
    {
        const string owner = "D5/S0/Carrier/Owner";
        const string dependency = "D5/S0/Carrier/Dependency";
        const string unrelated = "D5/S0/Carrier/Unrelated";
        const string higher = "D5/S1/Phase/Higher";
        var fixture = new RuleFixture();
        var rows = new Dictionary<string, LeanFileReport>();
        foreach (var gid in new[] { owner, dependency, unrelated, higher })
        {
            var path = gid + ".lean";
            var header = RuleFixture.HeaderFor(gid, gid == higher ? "I" : "G");
            if (gid != higher)
                header = header.Replace("anchors: []", "anchors: [mathlib/module/Mathlib.Data.Nat.Basic]", StringComparison.Ordinal);
            string[] imports = gid == higher ? [] : gid == owner
                ? [dependency.Replace('/', '.'), higher.Replace('/', '.')] : [higher.Replace('/', '.')];
            fixture.Files[path] = header + "\n" + string.Concat(imports.Select(module => "import " + module + "\n"));
            fixture.Baseline[path] = fixture.Files[path];
            rows[path] = fixture.Reports[path] = new([.. imports], []);
        }
        foreach (var change in new[] { owner + ".lean", dependency + ".lean", RuleFixture.StageScriptPath })
        {
            var full = fixture.Build(RawChangeSet.Create([change]));
            var covered = rows.Where(row => row.Key != unrelated + ".lean").ToDictionary();
            var scoped = DeltaRuleContext.Create(full.Current, full.Baseline, full.Policy,
                AcceptedLeanClosure.Create(LeanAxiomReport.CreateScoped(covered)), full.Changes, full.MetaEvaluation);
            var rule = RuleId.CreateKnown(number);
            var diagnostics = RuleCatalog.Default.EvaluateSingle(rule, scoped).Diagnostics;
            Assert.Contains(diagnostics, finding => finding.Path == owner + ".lean" && finding.AdmissionEffect == AdmissionEffect.Block);
            if (number == 17 && change == owner + ".lean")
                Assert.DoesNotContain(diagnostics, finding => finding.Path == dependency + ".lean");
            else
                Assert.Contains(diagnostics, finding => finding.Path == dependency + ".lean" && finding.AdmissionEffect == AdmissionEffect.Block);
            Assert.DoesNotContain(diagnostics, finding => finding.Path == unrelated + ".lean" || finding.Path == higher + ".lean");
            if (change == RuleFixture.StageScriptPath)
                Assert.Contains(RuleCatalog.Default.EvaluateSingle(rule, full).Diagnostics,
                    finding => finding.Path == unrelated + ".lean" && finding.AdmissionEffect == AdmissionEffect.Block);
        }
    }

    [Theory]
    [MemberData(nameof(AffectedInputs))]
    public void ActiveRuleExecutesWhenItsInputClosureChanges(int number, string path)
    {
        var fixture = new RuleFixture();
        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(fixture.BuildScopeProbe(RawChangeSet.Create([path])))).Capability;

        Assert.Contains(RuleId.CreateKnown(number), completed.ExecutedRules);
    }

    [Theory]
    [MemberData(nameof(UnaffectedInputs))]
    public void DeltaPredicateIsRecordedAsSkippedWhenItsInputClosureDoesNotChange(
        int number,
        string? path)
    {
        var fixture = new RuleFixture();
        var changes = RawChangeSet.Create(path is null ? [] : [path]);
        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.ExecuteDelta(fixture.BuildScopeProbe(changes))).Capability;
        Assert.DoesNotContain(RuleId.CreateKnown(number), completed.ExecutedRules);
        Assert.Contains(RuleId.CreateKnown(number), completed.SkippedRules);
    }

    [Fact]
    public void Sl021ScopeAndFindingsUseTheSameComponentAndUtf16Digits()
    {
        var rejected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Metallic"] = "Metallic",
            ["Blueprint/Moduli/Notes.md"] = "Moduli",
            ["Evidence/D05"] = "D05",
            ["D5\u0660/mixed"] = "D5\u0660",
            ["Blueprint/D\uff15/Note"] = "D\uff15",
            ["Evidence/D\u096b/More/D5"] = "D\u096b",
            ["Moduli/Second"] = "Moduli",
        };
        string[] allowed = ["Blueprint", "Evidence", "D", "D5/Only", "D5x/Other",
            "Blueprint/D5", "Evidence/D\U0001D7D3/Note", "D\u00b2", "blueprint/D8/Note",
            "Blueprint/Evidence/D6", "Other/Metallic", "moduli/Lower", "MetallicX"];
        var fixture = new RuleFixture();
        foreach (var path in rejected.Keys.Concat(allowed)) fixture.Files[path] = "";
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([]));
        var scope = RuleApplicabilityContext.Create(context.Current, context.Policy);
        var id = RuleId.CreateKnown(21);
        foreach (var path in rejected.Keys.Concat(allowed))
        {
            var file = context.Current.Files[RepoPath.CreateKnown(path)];
            Assert.Equal(rejected.ContainsKey(path), RuleCatalog.Default.ApplicableTo(file, scope).Any(d => d.Id == id));
        }

        var findings = RuleCatalog.Default.EvaluateCurrentSingle(id, context.CurrentFacts).Diagnostics;
        var expected = context.Current.Files.Keys.Select(p => p.Value).Where(rejected.ContainsKey);
        Assert.Equal(expected, findings.Select(d => d.Path));
        Assert.All(findings, d =>
        {
            Assert.Equal($"{rejected[d.Path]} 未实例化(压力未至,D5-T0009)", d.Message);
            Assert.Equal(AdmissionEffect.Block, d.AdmissionEffect);
            Assert.Equal(DisplaySeverity.Error, d.DisplaySeverity);
        });
        Assert.Empty(RuleCatalog.Default.EvaluateDeltaSingle(id, context).Diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sl021FollowsCurrentSelectionWithoutLeanEvidence(bool selected)
    {
        var fixture = new RuleFixture();
        fixture.Files["Evidence/D7/report"] = "";
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([]));
        var id = RuleId.CreateKnown(21);
        var selection = CurrentRuleSelection.Create(
            RuleCatalog.Default.CurrentPredicateIds.Select(r => r.Value).ToArray(), selected ? [id.Value] : []);
        var result = Assert.IsType<RuleExecutionOutcome.Completed>(AdmissionPipeline.CheckCurrent(
            CurrentRuleContext.CreateWithoutLean(context.Current, context.Policy, null, selection))).Capability;
        Assert.Equal(selected, result.ExecutedRules.Contains(id));
        if (selected) Assert.Equal("Evidence/D7/report", Assert.Single(result.Diagnostics).Path);
        else Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void MetaSplitScriptIsAnUnknownArtifactRatherThanAnInstantiationTicket()
    {
        Assert.True(RuleId.TryCreate("SL-000", out var sl000));
        const string path = "Meta/split.py";
        var fixture = new RuleFixture();
        fixture.Files[path] = "print('split')\n";

        var completed = Assert.IsType<RuleExecutionOutcome.Completed>(
            RuleCatalog.Default.Execute(
                fixture.BuildScopeProbe(RawChangeSet.Create([path]))));

        Assert.DoesNotContain(
            completed.Capability.Diagnostics,
            diagnostic => diagnostic.Path == path
                && diagnostic.RuleId == RuleId.CreateKnown(21)
                && diagnostic.Message == "Meta/split.py 未实例化(案号 D5-T0004)");
        var diagnostic = Assert.Single(
            completed.Capability.Diagnostics,
            diagnostic => diagnostic.Path == path && diagnostic.RuleId == sl000);
        Assert.Equal("path must match exactly one FILEMAP entry; matches=0", diagnostic.Message);
        Assert.Equal(AdmissionEffect.Block, diagnostic.AdmissionEffect);
    }

    [Fact]
    public void Sl019TraversalKeepsOrdinalDuplicatesAndResumesSiblingsAfterStops()
    {
        var messages = LedgerMessages("Evidence/D5/S0/Carrier/Result.run.json", """
            [
              {"z":0,"case_id":false,"failure":true},
              {"a":{"case":false,"failure":true},"type":"failure"},
              {"a.b":[{"failure":true}],"a.b":{"failure":true}},
              {"\uD800\uDC00":{"failure":true},"\uE000":0},
              {"\uE000":0,"\uD800\uDC00":1}
            ]
            """);
        Assert.Equal<string>([
            "object keys are not sorted at $[0]", "unknown anomaly-bearing schema at $[1]",
            "unledgered anomaly at $[2].a.b[0]", "unledgered anomaly at $[2].a.b",
            "unledgered anomaly at $[3].\U00010000",
            "object keys are not sorted at $[4]",
        ], messages);
    }

    [Fact]
    public void Sl019TraversalLooksUpTheLastCaseIdAndFallsBackOnlyOnAbsence()
    {
        var messages = LedgerMessages("Unknown/cases.json", """
            [
              {"failure":true,"case":false,"case_id":42,"case_id":"D5-T0097"},
              {"failure":true,"case":"D5-T0097"},
              {"failure":true,"case":"D5-T0097","case_id":null,"child":{"failure":true}},
              {"failure":true,"case":"D5-T0097","case_id":"D5-T9999"},
              {"kind":"failure","state":"resolved","case_id":{},"resolution":{"failure":true},"b":{"failure":true}}
            ]
            """);
        Assert.Equal<string>([
            "unledgered anomaly at $[2]", "unledgered anomaly at $[2].child",
            "unledgered anomaly at $[3]", "unledgered anomaly at $[4].b",
        ], messages);
    }

    [Theory]
    [InlineData("""{"z":0,"a":1,"\uD800":2}""")]
    [InlineData("""{"case":"D5-T0097","case_id":false,"failure":true}""")]
    [InlineData("""{"case":[],"failure":true}""")]
    public void Sl019TraversalPreservesFirstReadFailureAndRecovers(string json)
    {
        const string path = "Evidence/D5/S0/Carrier/Result.run.json";
        Assert.Throws<InvalidOperationException>(() => LedgerMessages(path, json));
        Assert.Empty(LedgerMessages(path, """{"case":"D5-T0097","failure":true}"""));
    }

    [Fact]
    public void Sl019TraversalKeepsYamlAndEmbeddedStringLocations()
    {
        var messages = LedgerMessages("Unknown/ledger.yaml", """
            records:
              - case_id: D5-T0097
                failure: true
              - note: '{"z":1,"a":{"failure":true}}'
              - type: exception
            """);
        Assert.Equal<string>([
            "unledgered anomaly at $.records[1].note.a",
            "unknown anomaly-bearing schema at $.records[2]",
        ], messages);
    }

    private static string[] LedgerMessages(string path, string payload)
    {
        var fixture = new RuleFixture();
        fixture.AddTask("D5/X_Frontier/FreeProseTask.lean", "D5/X_Frontier/FreeProseTask", "D5-T0097");
        fixture.Files[path] = payload + "\n";
        return RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(19), fixture.Build().CurrentFacts)
            .Diagnostics.Where(item => item.Path == path).Select(item => item.Message).ToArray();
    }

    [Fact]
    public void Sl019ClassifiesBeforeDescendingAndPreservesTheFirstMatchingField()
    {
        const string path = "Unknown/classification.json";
        var fixture = new RuleFixture();
        fixture.Files[path] = """
            [
              {"kind":"test-failure","state":"resolved","anomaly":true,"failures":null},
              {"category":"failure","kind":"anomaly","state":"unresolved"},
              {"tension":true,"type":"Failure","anomaly":"\uD800"},
              {"failure":true,"anomalies":false},
              {"failure":false,"anomaly":true,"exception":"\uD800"},
              {"kind":"exception","kind":"extension","state":0,"failure":0},
              {"kind":"anomaly","state":"resolved","child":{"unresolved":true}},
              {"kind":"failure\n","state":"resolved"},
              {"kind":"failure","state":null},
              {"kind":false,"category":1,"record_type":"TENSION"}
            ]
            """;
        var diagnostics = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create([path]))).Diagnostics.Where(d => d.Path == path);
        Assert.Equal(new[]
        {
            "unledgered anomaly at $[1]", "unknown anomaly-bearing schema at $[2]",
            "unknown anomaly-bearing schema at $[3]", "unledgered anomaly at $[4]",
            "unledgered anomaly at $[5]", "unledgered anomaly at $[6].child",
            "unknown anomaly-bearing schema at $[8]", "unknown anomaly-bearing schema at $[9]",
        }, diagnostics.Select(d => d.Message));
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("0", true)]
    [InlineData("\"\"", false)]
    [InlineData("\"none\"", false)]
    [InlineData("\"resolved\"", false)]
    [InlineData("\"None\"", true)]
    [InlineData("\"resolved\\u0000\"", true)]
    [InlineData("[]", false)]
    [InlineData("[null]", true)]
    [InlineData("{}", false)]
    [InlineData("{\"k\":false}", true)]
    public void Sl019OpennessUsesJsonShapeAndExactStrings(string value, bool open)
    {
        const string path = "Unknown/value.json";
        var fixture = new RuleFixture();
        fixture.Files[path] = "{\"unresolved\":" + value + "}";
        var result = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create([path])));
        Assert.Equal(open ? new[] { "unledgered anomaly at $" } : Array.Empty<string>(),
            result.Diagnostics.Where(d => d.Path == path).Select(d => d.Message));
    }

    [Theory]
    [InlineData("{\"kind\":\"failure\",\"state\":false,\"type\":\"failure\"}")]
    [InlineData("{\"category\":\"failure\",\"type\":\"\\uD800\"}")]
    [InlineData("{\"unresolved\":true,\"anomaly\":\"\\uD800\"}")]
    public void Sl019PropagatesFirstJsonErrorAndCanEvaluateTheNextRecord(string json)
    {
        const string path = "Unknown/error.json";
        var fixture = new RuleFixture();
        var changes = RawChangeSet.Create([path]);
        SingleRuleEvaluation Check() =>
            RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(19), fixture.BuildScopeProbe(changes));
        fixture.Files[path] = json;
        Assert.Throws<InvalidOperationException>(() => Check());
        fixture.Files[path] = "{\"kind\":\"failure\",\"state\":\"unresolved\"}";
        Assert.Equal("unledgered anomaly at $", Assert.Single(Check().Diagnostics, d => d.Path == path).Message);
    }

    [Fact]
    public void Sl019AcceptsAFreeProseTaskAsAnAnomalyCaseAddress()
    {
        const string path = "D5/X_Frontier/FreeProseTask.lean";
        var fixture = new RuleFixture();
        fixture.AddTask(path, "D5/X_Frontier/FreeProseTask", "D5-T0097");
        fixture.Files["Evidence/D5/S0/Carrier/Result.run.json"] =
            "{\"anomaly\":\"fixture drift\",\"case_id\":\"D5-T0097\"}\n";

        var diagnostics = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create(fixture.Changes))).Diagnostics;

        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("\uFEFF{} \r\n", "structured artifact must not start with a BOM")]
    [InlineData("{}\rX\n", "structured artifact has trailing whitespace on line 0")]
    [InlineData("{}\nline\t\nnext \n", "structured artifact has trailing whitespace on line 2")]
    [InlineData("{}\n\n", "structured artifact must end with exactly one LF")]
    [InlineData("{} ", "structured artifact has trailing whitespace on line 1")]
    [InlineData("!", "structured artifact must end with exactly one LF")]
    [InlineData("!\n", "structured anomaly scan cannot parse JSON")]
    public void Sl019PreservesFirstGovernedTextFailure(string text, string expected)
    {
        const string path = "Evidence/D5/S0/Carrier/Result.run.json";
        var fixture = new RuleFixture();
        fixture.Files[path] = text;
        var context = fixture.BuildScopeProbe(RawChangeSet.Create([path]));
        var result = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(19), context);
        Assert.Equal(expected, Assert.Single(result.Diagnostics, d => d.Path == path).Message);
    }

    [Theory]
    [InlineData("Chronicle/x.JSON", true)]
    [InlineData("chronicle/x.JSON", false)]
    [InlineData("tools/TOWER.yaml", true)]
    [InlineData("Meta/BACKFILL.yaml", false)]
    [InlineData("Meta/Digestion/atoms/one.json", false)]
    [InlineData("docs/develop/theory/example.yaml", false)]
    [InlineData("Unknown/x.yml", true)]
    [InlineData("Unknown/x.YML", false)]
    public void Sl019ScopeIsLexicalAfterHistoricalExclusion(string path, bool expected)
    {
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create([RawRepositoryEntry.FromText(path, "{}\n")]))).Snapshot;
        var policy = new RuleFixture().BuildScopeProbe(RawChangeSet.Create([])).Policy;
        var scope = RuleApplicabilityContext.Create(snapshot, policy);
        var ids = RuleCatalog.Default.ApplicableTo(snapshot.Files.Values.Single(), scope)
            .Select(d => d.Id).ToArray();
        Assert.Equal(expected, ids.Contains(RuleId.CreateKnown(19)));
    }

    [Theory]
    [InlineData("outer-comment")]
    [InlineData("five-digit")]
    public void RepositoryRulesTaskTokenRecognitionRetainsDevSemantics(string scenario)
    {
        const string path = "D5/X_Frontier/DevTaskTokenSemantics.lean";
        const string gid = "D5/X_Frontier/DevTaskTokenSemantics";
        const string caseId = "D5-T0097";
        var fixture = new RuleFixture();
        fixture.AddTask(path, gid, scenario == "five-digit" ? caseId + "0" : caseId);
        if (scenario == "outer-comment")
        {
            fixture.Files[path] = fixture.Files[path].Replace(
                "/-- TASK D5-T0097",
                "/-\n/-- TASK D5-T0097",
                StringComparison.Ordinal) + "-/\n";
        }

        fixture.Files["Evidence/D5/S0/Carrier/Result.run.json"] =
            $"{{\"anomaly\":\"fixture drift\",\"case_id\":\"{caseId}\"}}\n";

        var diagnostics = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create(fixture.Changes))).Diagnostics;

        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("xTASK\t\u3000D5-T00979", true)]
    [InlineData("TASK TASK D5-T0097TASK D5-T0097", true)]
    [InlineData("TASK D5-T1234\0TASK\u0085D5-T0097", true)]
    [InlineData("TASKD5-T0097", false)]
    [InlineData("Task D5-T0097", false)]
    [InlineData("TASK\u200bD5-T0097", false)]
    [InlineData("TASK D5-T００９７", false)]
    public void Sl019TaskTokensUseExactClrWhitespaceAndFourAsciiDigits(string text, bool known)
    {
        const string path = "Evidence/D5/S0/Carrier/Result.run.json";
        var fixture = new RuleFixture();
        const string source = "D5/X_Frontier/FreeProseTask.lean";
        fixture.AddTask(source, "D5/X_Frontier/FreeProseTask", "D5-T0097");
        fixture.Files[source] = fixture.Files[source].Replace("TASK D5-T0097", text, StringComparison.Ordinal);
        fixture.Files[path] = "{\"anomaly\":\"fixture\",\"case_id\":\"D5-T0097\"}\n";
        var diagnostics = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create([path]))).Diagnostics;
        Assert.Equal(!known, diagnostics.Any(d => d.Path == path && d.Message == "unledgered anomaly at $"));
    }

    [Fact]
    public void Sl001AllowsContentToImportTheAssumptionFoundationButNotTheReverse()
    {
        // Stratum content -> X_Assumptions (carrying a registered classical debt): allowed.
        var allowed = new RuleFixture();
        allowed.AddAssumptionImport();
        Assert.DoesNotContain(RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(1),
            allowed.BuildScopeProbe(RawChangeSet.Create(allowed.Changes))).Diagnostics,
            diagnostic => diagnostic.AdmissionEffect == AdmissionEffect.Block);

        // X_Assumptions -> stratum content: forbidden, so the foundation stays a sink.
        var forbidden = new RuleFixture();
        forbidden.AddAssumptionImportingStratum();
        var diagnostic = Assert.Single(
            RuleCatalog.Default.EvaluateSingle(
                RuleId.CreateKnown(1),
                forbidden.BuildScopeProbe(RawChangeSet.Create([RuleFixture.AssumptionDebtPath]))).Diagnostics
                .Where(diagnostic => diagnostic.AdmissionEffect == AdmissionEffect.Block));
        Assert.Equal(RuleId.CreateKnown(1), diagnostic.RuleId);
        Assert.Equal(RuleFixture.AssumptionDebtPath, diagnostic.Path);
        Assert.Contains("may not import", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sl025DoesNotGovernBlueprintMarkdownContent()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.BlueprintPath] = "# Arbitrary reader snapshot\n";

        Assert.Empty(EvaluateSl025(fixture));
        Assert.Equal(
            "Blueprint source-projection skeleton",
            RuleCatalog.Default.Descriptors.Single(
                descriptor => descriptor.Id == RuleId.CreateKnown(25)).Title);
    }

    [Fact]
    public void Sl025RejectsBlueprintMarkdownWithoutMatchingScribeSource()
    {
        var fixture = new RuleFixture();
        fixture.Files.Remove(RuleFixture.BlueprintSourcePath);

        var diagnostic = Assert.Single(EvaluateSl025(fixture), item =>
            item.Path == RuleFixture.BlueprintPath);

        Assert.Equal("Blueprint markdown has no matching .scribe.cs source", diagnostic.Message);
    }

    [Fact]
    public void Sl025RejectsScribeSourceWithoutMatchingMarkdownProjection()
    {
        var fixture = new RuleFixture();
        fixture.Files.Remove(RuleFixture.BlueprintPath);

        var diagnostic = Assert.Single(EvaluateSl025(fixture), item =>
            item.Path == RuleFixture.BlueprintSourcePath);

        Assert.Equal("Blueprint Scribe source has no matching .md projection", diagnostic.Message);
    }

    [Fact]
    public void Sl025CurrentUsesOrdinalStemsAndLeavesProtectedSourcesToDelta()
    {
        var fixture = new RuleFixture();
        string[] missing = ["Blueprint/.md", "Blueprint/A.md", "Blueprint/A!.md",
            "Blueprint/Nested/Name.md", "Blueprint/\U00010000.md", "Blueprint/\uE000.md"];
        foreach (var path in missing.Reverse()) fixture.Files[path] = "";
        fixture.Files["Blueprint/Nested/name.scribe.cs"] = "";
        fixture.Files["Blueprint/P.scribe.cs.md"] = "";
        fixture.Files["Blueprint/P.scribe.cs.scribe.cs"] = "";
        fixture.Files["blueprint/Elsewhere.md"] = "";
        fixture.Files["Blueprint/Ignore.MD"] = "";
        var current = fixture.BuildForRuleCompatibility(RawChangeSet.Create([])).CurrentFacts;
        var findings = RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(25), current).Diagnostics;
        Assert.Equal(missing, findings.Select(item => item.Path));
        Assert.All(findings, item => Assert.Equal(AdmissionEffect.Block, item.AdmissionEffect));
    }

    [Fact]
    public void Sl022RetainsRawChangeOrderAndHumanGateForAllChangeKinds()
    {
        var changes = RawChangeSet.CreateWithKinds([
            ("tools/deleted", RawChangeKind.Deleted),
            ("README.md", RawChangeKind.Modified),
            ("Makefile", RawChangeKind.Copied),
            ("Meta/GOLDEN/test", RawChangeKind.Added),
            ("Library/Hearts.lean", RawChangeKind.Modified),
        ]);
        var context = new RuleFixture().BuildForRuleCompatibility(changes);
        var result = RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(22), context);
        Assert.Equal(new[] { "tools/deleted", "Makefile", "Meta/GOLDEN/test", "Library/Hearts.lean" },
            result.Diagnostics.Select(d => d.Path));
        Assert.All(result.Diagnostics, d =>
        {
            Assert.Equal(AdmissionEffect.HumanGate, d.AdmissionEffect);
            Assert.Equal("protected-surface change detected (SL-022)", d.Message);
        });
    }

    [Fact]
    public void Sl025DeltaKeepsCandidateOrderAndOnlyExemptsChangedCandidateOnlyGrowth()
    {
        var fixture = new RuleFixture();
        const string fresh = "Blueprint/New.scribe.cs";
        const string copied = "Blueprint/Copy.scribe.cs";
        const string unlisted = "Blueprint/Unlisted.scribe.cs";
        const string existing = "Blueprint/Old.scribe.cs";
        foreach (var path in new[] { fresh, copied, unlisted, existing }) fixture.Files[path] = "";
        fixture.Baseline[existing] = "";
        fixture.Files.Remove(RuleFixture.BlueprintPath);
        var changes = RawChangeSet.CreateWithKinds([
            (fresh, RawChangeKind.Added), (copied, RawChangeKind.Copied),
            (existing, RawChangeKind.Copied), (RuleFixture.BlueprintPath, RawChangeKind.Deleted)]);
        var ordinary = fixture.BuildForRuleCompatibility(changes);
        var revised = DeltaRuleContext.Create(ordinary.Current, ordinary.Baseline, ordinary.Policy,
            ordinary.Lean, changes, ordinary.MetaEvaluation,
            ruleInputChanges: RawChangeSet.Create(["tools/StrataLint.Engine/Rules/RepositoryRules.cs"]));

        Check(ordinary, [existing, RuleFixture.BlueprintSourcePath]);
        Check(revised, [existing, unlisted, RuleFixture.BlueprintSourcePath]);
        static void Check(DeltaRuleContext context, string[] expected)
        {
            var result = RuleCatalog.Default.EvaluateDeltaSingle(RuleId.CreateKnown(25), context).Diagnostics;
            Assert.Equal(context.Current.Files.Keys.Select(x => x.Value).Where(expected.Contains),
                result.Select(x => x.Path));
        }
    }

    [Theory]
    [InlineData("Blueprint/.scribe.cs", RawChangeKind.Copied, true)]
    [InlineData("Blueprint/Vanished.md", RawChangeKind.Deleted, true)]
    [InlineData("Blueprint/Vanished.MD", RawChangeKind.Deleted, false)]
    [InlineData("blueprint/Elsewhere.scribe.cs", RawChangeKind.Added, false)]
    public void Sl025DeltaTriggerUsesRawPathsEvenWhenAbsent(string path, RawChangeKind kind, bool selected)
    {
        var context = new RuleFixture().BuildForRuleCompatibility(RawChangeSet.CreateWithKinds([(path, kind)]));
        var result = Assert.IsType<RuleExecutionOutcome.Completed>(AdmissionPipeline.CheckDelta(context)).Capability;
        Assert.Equal(selected, result.ExecutedRules.Contains(RuleId.CreateKnown(25)));
        Assert.DoesNotContain(result.Diagnostics, item => item.RuleId == RuleId.CreateKnown(25));
    }

    private static ImmutableArray<Diagnostic> EvaluateSl025(RuleFixture fixture)
    {
        Assert.True(RuleId.TryCreate("SL-025", out var ruleId));
        var context = fixture.Changes.Any(path =>
                path.EndsWith(".scribe.cs", StringComparison.Ordinal))
            ? fixture.BuildForProtectedRuleCompatibility()
            : fixture.BuildScopeProbe(RawChangeSet.Create(fixture.Changes));
        return RuleCatalog.Default.EvaluateSingle(ruleId!, context).Diagnostics;
    }

    [Theory]
    [InlineData(7, "D5-T0011")]
    [InlineData(9, "D5-T0012")]
    [InlineData(14, "D5-T0010")]
    public void DeferredRulesNeverMasqueradeAsPass(int number, string caseId)
    {
        var result = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(number),
            new RuleFixture().BuildScopeProbe(
                RawChangeSet.Create([RuleFixture.BlueprintPath])));

        Assert.Empty(result.Diagnostics);
        Assert.Equal(CaseId.CreateKnown(caseId), result.DeferredCase);
    }

    [Fact]
    public void CoverageManifestNamesEveryRuleWithARealRedOrDeferredBranch()
    {
        var exercised = BlockingCases.Select(item => (int)item[0])
            .Concat(new[] { 7, 9, 13, 14, 22, 23 })
            .Order()
            .ToArray();

        Assert.Equal(Enumerable.Range(1, 23).Except([5, 16, 18]).Append(25).Append(26).Append(30), exercised);
    }

    [Fact]
    public void Sl019AcceptsAValidTowerManifestAsAKnownGovernanceSchema()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.TowerManifestPath] = """
            schema_version: 1
            components:
              - id: failure-detector
                kind: repository-files
                members:
                  - tools/TOWER.yaml
                judged_by:
                  - bootstrap-pr-1
                verification: verified
            bootstrap:
              id: bootstrap-pr-1
              judge: open
              reason: "Godel boundary."
              commit: f3f471846dd81cfcc39ecaa386966fcf0b058464
              pull_request: 1
              verification: ASSUMED-UNVERIFIED
            """ + "\n";

        var evaluation = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create(fixture.Changes)));

        Assert.Empty(evaluation.Diagnostics);
    }

    [Fact]
    public void Sl019RejectsMalformedTowerManifestThroughItsSchemaParser()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.TowerManifestPath] = """
            schema_version: 1
            components:
              - id: component
                kind: repository-files
                members: []
                judged_by:
                  - bootstrap-pr-1
            bootstrap:
              id: bootstrap-pr-1
              judge: open
              reason: "Godel boundary."
              commit: f3f471846dd81cfcc39ecaa386966fcf0b058464
              pull_request: 1
              verification: ASSUMED-UNVERIFIED
            """ + "\n";

        var evaluation = RuleCatalog.Default.EvaluateSingle(
            RuleId.CreateKnown(19),
            fixture.BuildScopeProbe(RawChangeSet.Create([RuleFixture.TowerManifestPath])));

        var diagnostic = Assert.Single(evaluation.Diagnostics);
        Assert.Contains(
            "invalid TOWER schema: tower components[0] keys are not canonical",
            diagnostic.Message,
            StringComparison.Ordinal);
    }
}
