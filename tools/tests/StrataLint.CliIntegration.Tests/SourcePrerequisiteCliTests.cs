using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.EngineeringScope;
using StrataLint.Runtime;

namespace StrataLint.CliIntegration.Tests;

public sealed class SourcePrerequisiteCliTests
{
    private const string RuleBuildBinding = "Meta/ReportProducers/source-rule-build-inputs.json";
    private const string AdmissionProfile = "Meta/current-admission/mise.toml";
    private const string EngineeringManifest = "Meta/engineering-projects.json";
    private const string LegacyPin = "Meta/tools-release.json";
    private const string EngineLock = "tools/StrataLint.Engine/packages.lock.json";

    private static T StageMethod<T>(string name) where T : Delegate =>
        typeof(ProductionCliEnvironment).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<T>();

    private static ExplicitCommandResult Render(RuleExecutionOutcome outcome,
        ImmutableArray<Diagnostic> plane = default, bool report = false) =>
        StageMethod<Func<RuleExecutionOutcome, ImmutableArray<Diagnostic>, bool, ExplicitCommandResult>>(
            "RenderStage")(outcome, plane, report);

    private static bool Blocked(RuleExecutionOutcome outcome) =>
        StageMethod<Func<RuleExecutionOutcome, bool>>("Blocked")(outcome);

    private static Diagnostic Finding(int id, AdmissionEffect effect, string path, string message) =>
        new(RuleId.CreateKnown(id), "fixture", DisplaySeverity.Warning, effect, path, message);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SourceCatalogPreservesExecutionSkipAndFindingOrder(bool delta)
    {
        const string current = "tools/fixtures/Capacity.cs";
        const string changed = "Library/notes/Note.md";
        const string invalid = "unexpected/path.txt";
        var fixture = new RuleFixture();
        fixture.Files[current] = new string('\n', 801);
        fixture.Files[changed] = new string('\n', 3001);
        fixture.Files[invalid] = "invalid path\n";
        var context = fixture.Build(RawChangeSet.CreateWithKinds([(changed, RawChangeKind.Added)]));
        var outcome = RuleCatalog.Default.ExecuteSourcePrerequisite(context.Current, context.Policy,
            delta ? context.Baseline : null, delta ? context.Changes : null);

        var rules = Assert.IsType<RuleExecutionOutcome.Completed>(outcome).Capability;
        Assert.Equal(["SL-003", "SL-015"], rules.ExecutedRules.Select(id => id.Value));
        int[] skipped = [22, 23, 2, 12, 31, 26, 6, 25, 4, 10, 11, 21, 28, 19, 8, 20, 1, 17, 30, 32, 34];
        Assert.Equal(skipped.Select(RuleId.CreateKnown), rules.SkippedRules);
        Assert.Empty(rules.DeferredRules);
        string[] paths = delta ? [current, changed, invalid] : [current, invalid];
        Assert.Equal(paths, rules.Diagnostics.Select(d => d.Path));
    }

    [Fact]
    public void SourceMeasuresCurrentCapacityBeforeMissingBaselineAndPropagatesCallbackFailure()
    {
        var context = new RuleFixture().Build(RawChangeSet.Create(["Library/notes/Note.md"]));
        var visited = new List<RuleId>();
        var missing = Assert.Throws<InvalidOperationException>(() =>
            RuleCatalog.Default.ExecuteSourcePrerequisite(context.Current, context.Policy, null, context.Changes,
                (id, _, evaluate) =>
                {
                    visited.Add(id);
                    return evaluate();
                }));
        Assert.Equal("source delta requires a protected snapshot", missing.Message);
        Assert.Equal(RuleId.CreateKnown(3), Assert.Single(visited));

        var failure = new InvalidOperationException("measurement");
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            RuleCatalog.Default.ExecuteSourcePrerequisite(context.Current, context.Policy, null, context.Changes,
                (_, _, _) => throw failure));
        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData(AdmissionEffect.Block)]
    [InlineData(AdmissionEffect.Observe)]
    [InlineData(AdmissionEffect.HumanGate)]
    public void StampKeepsDescriptorSeverityOnlyWhenEffectIsOmitted(AdmissionEffect defaultEffect)
    {
        var stamp = typeof(RuleCatalog).GetMethod("Stamp", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<RuleDescriptor, ImmutableArray<RuleFinding>, ImmutableArray<Diagnostic>>>();
        var id = RuleId.CreateKnown(3);
        var descriptor = new RuleDescriptor(id, "fixture", DisplaySeverity.Info, "test",
            defaultEffect, RuleLifecycle.Active, null);
        var diagnostics = stamp(descriptor, [
            new("z", "observe", AdmissionEffect.Observe), new("a", "block", AdmissionEffect.Block),
            new("a", "gate", AdmissionEffect.HumanGate), new("z", "default")]);

        Assert.Equal(new[]
        {
            new Diagnostic(id, "fixture", DisplaySeverity.Warning, AdmissionEffect.Observe, "z", "observe"),
            new Diagnostic(id, "fixture", DisplaySeverity.Error, AdmissionEffect.Block, "a", "block"),
            new Diagnostic(id, "fixture", DisplaySeverity.Warning, AdmissionEffect.HumanGate, "a", "gate"),
            new Diagnostic(id, "fixture", DisplaySeverity.Info, defaultEffect, "z", "default"),
        }, diagnostics);
    }

    [Theory]
    [InlineData(3, AdmissionEffect.Observe, 0, false, "")]
    [InlineData(22, AdmissionEffect.Observe, 0, false, "")]
    [InlineData(22, AdmissionEffect.HumanGate, 3, false, "")]
    [InlineData(15, AdmissionEffect.HumanGate, 1, false, "SL-015 path: message\n")]
    [InlineData(22, AdmissionEffect.Block, 1, true, "SL-022 path: message\n")]
    public void StageExitAndTimingBlockedHaveDistinctHumanGateSemantics(
        int id, AdmissionEffect effect, int exit, bool blocked, string error)
    {
        var diagnostic = Finding(id, effect, "path", "message");
        var outcome = new RuleExecutionOutcome.Completed(CompletedRuleSet.Create(
            [diagnostic], [], [diagnostic.RuleId], []));
        Assert.Equal(blocked, Blocked(outcome));
        var result = Render(outcome, report: true);
        Assert.Equal(exit, result.ExitCode);
        Assert.Equal(error, result.Error);
        Assert.Equal(result with { Error = "" }, Render(outcome, []));
    }

    [Fact]
    public void StagePreservesOrderAndDuplicatesAndEscapesOnlyReportedBlockingLines()
    {
        var gate = Finding(22, AdmissionEffect.HumanGate, "annotation", "review");
        var other = Finding(15, AdmissionEffect.HumanGate, "z\r\n##[warning]", "one\r##[two]\nend");
        var note = Finding(3, AdmissionEffect.Observe, "note", "observe");
        var block = Finding(3, AdmissionEffect.Block, "a", "x\u0085y\u2028z\u2029##[error]");
        var plane = Finding(29, AdmissionEffect.Observe, "plane", "last");
        var deferred = new DeferredRule(RuleId.CreateKnown(13), CaseId.CreateKnown("D5-T0001"), "later");
        var outcome = new RuleExecutionOutcome.Completed(CompletedRuleSet.Create(
            [gate, other, note, block, other], [deferred], [gate.RuleId, other.RuleId, block.RuleId],
            [RuleId.CreateKnown(21), RuleId.CreateKnown(1)]));
        var output = """{"executed":["SL-022","SL-015","SL-003"],"skipped":["SL-021","SL-001"],"deferred":"""
            + JsonSerializer.Serialize(new[] { deferred }) + ",\"diagnostics\":"
            + JsonSerializer.Serialize(new[] { gate, other, note, block, other, plane }) + "}\n";
        const string gateLine = "SL-015 z ##\\u005Bwarning]: one ##\\u005Btwo] end\n";
        const string error = gateLine + "SL-003 a: x y z ##\\u005Berror]\n" + gateLine;
        Assert.True(Blocked(outcome));
        Assert.Equal(new ExplicitCommandResult(1, output, error), Render(outcome, [plane], report: true));
        Assert.Equal(new ExplicitCommandResult(1, output, ""), Render(outcome, [plane]));
    }

    [Fact]
    public void PlanePreservesNumericEnumValuesOutsideTheNamedRange()
    {
        var renderPlane = StageMethod<Func<ImmutableArray<Diagnostic>, string>>("RenderPlaneObservations");
        ImmutableArray<Diagnostic> diagnostics = [
            new(RuleId.CreateKnown(29), "plane", (DisplaySeverity)int.MinValue,
                (AdmissionEffect)int.MaxValue, "path", "message")];
        Assert.Equal(JsonSerializer.Serialize(new { diagnostics }) + "\n", renderPlane(diagnostics));
    }

    [Fact]
    public void StageAndPlaneMatchSystemTextJsonBytesForDeferredRulesAndUtf16()
    {
        const string text = "\"\\/<>&'+\u0060\0\b\f\n\r\t\v\u001F\u007F\u0085\u2028\u2029"
            + "\u4E2D\U0001F600\uD800x\uDC00##[warning]";
        var gate = Finding(22, AdmissionEffect.HumanGate, "gate", text);
        var note = new Diagnostic(RuleId.CreateKnown(3), text, DisplaySeverity.Info, AdmissionEffect.Observe, text, "");
        var rules = CompletedRuleSet.Create([gate, note],
            [new(RuleId.CreateKnown(14), CaseId.CreateKnown("D5-T0010"), text),
             new(RuleId.CreateKnown(7), CaseId.CreateKnown("D5-T0011"), "")],
            [gate.RuleId, note.RuleId], [RuleId.CreateKnown(15)]);
        ImmutableArray<Diagnostic> plane = [
            new(RuleId.CreateKnown(29), text, DisplaySeverity.Error, AdmissionEffect.Block, "", text),
            Finding(29, AdmissionEffect.Observe, text, "last")];
        var expected = JsonSerializer.Serialize(new
        {
            executed = rules.ExecutedRules.Select(id => id.Value),
            skipped = rules.SkippedRules.Select(id => id.Value),
            deferred = rules.DeferredRules,
            diagnostics = rules.Diagnostics.AddRange(plane),
        }) + "\n";
        var result = Render(new RuleExecutionOutcome.Completed(rules), plane, report: true);
        Assert.Equal(3, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(result.Output));

        var renderPlane = StageMethod<Func<ImmutableArray<Diagnostic>, string>>("RenderPlaneObservations");
        Assert.Empty(renderPlane(default));
        Assert.Empty(renderPlane([]));
        var expectedPlane = JsonSerializer.Serialize(new { diagnostics = plane }) + "\n";
        Assert.Equal(Encoding.UTF8.GetBytes(expectedPlane), Encoding.UTF8.GetBytes(renderPlane(plane)));
    }

    [Fact]
    public void BlockingLinePreservesUtf16AndOnlyNormalizesRecognizedBreaks()
    {
        var finding = Finding(3, AdmissionEffect.Block, "p\U00010000",
            "a\r\nb\fc\vd\u0085e\u2028f\u2029g###[x##[y");
        var completed = new RuleExecutionOutcome.Completed(
            CompletedRuleSet.Create([finding], [], [finding.RuleId], []));
        Assert.Equal("SL-003 p\U00010000: a b c\vd e f g###\\u005Bx##\\u005By\n",
            Render(completed, report: true).Error);
    }

    [Fact]
    public void PlaneDiagnosticsAreOutputOnlyAndFailuresKeepTheirOriginalMessage()
    {
        var completed = new RuleExecutionOutcome.Completed(CompletedRuleSet.Create([], [], [], []));
        var plane = Finding(29, AdmissionEffect.Block, "plane", "##[warning]\r\nnext");
        var rows = JsonSerializer.Serialize(new[] { plane });
        const string prefix = """{"executed":[],"skipped":[],"deferred":[],"diagnostics":""";
        Assert.False(Blocked(completed));
        Assert.Equal(new ExplicitCommandResult(0, prefix + "[]}\n", ""), Render(completed));
        Assert.Equal(new ExplicitCommandResult(0, prefix + rows + "}\n", ""),
            Render(completed, [plane], report: true));

        const string message = "failed\r\n##[error]\n";
        var failure = new RuleExecutionOutcome.InfrastructureFailure(message);
        Assert.True(Blocked(failure));
        Assert.Equal(new ExplicitCommandResult(2, "", message + "\n"), Render(failure));
        Assert.Equal(new ExplicitCommandResult(2, "{\"diagnostics\":" + rows + "}\n", message + "\n"),
            Render(failure, [plane], report: true));
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("regular", true, true)]
    [InlineData("missing", false, true)]
    [InlineData("regular", false, true)]
    public void RetirementKeepsLogicalChangeDetectionAndRequiresInventoriedOriginals(
        string? lockState, bool bodyRead, bool inventoried)
    {
        var snapshot = RuleBuildSnapshot(lockState, bodyRead);
        var selection = ProtectedSourceRuleBuildInputs.Read(snapshot, request =>
        {
            using var json = JsonDocument.Parse(request);
            var root = json.RootElement;
            var retirement = root.GetProperty("retirement");
            Assert.Equal("""{"schema":"source-rule-build-inputs-v1"}""", retirement.GetProperty("binding").GetString());
            Assert.Equal(["binding", "inventoried"], retirement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(inventoried, retirement.GetProperty("inventoried").EnumerateArray()
                .Any(path => path.GetString() == EngineLock));
            Assert.Equal(inventoried && bodyRead, root.GetProperty("paths").EnumerateArray()
                .Any(path => path.GetString() == EngineLock));
            return new ProcessOutput(0, JsonSerializer.SerializeToUtf8Bytes(
                new[] { LegacyPin, ".editorconfig", EngineLock, EngineeringManifest, RuleBuildBinding, AdmissionProfile }), []);
        });

        foreach (var path in selection)
        {
            Assert.True(BaseFactImpact.RuleImplementationChanged(RawChangeSet.CreateWithKinds([(path, RawChangeKind.Added)]), selection));
            Assert.True(BaseFactImpact.RuleImplementationChanged(RawChangeSet.CreateWithKinds([(path, RawChangeKind.Modified)]), selection));
        }
        Assert.False(BaseFactImpact.RuleImplementationChanged(RawChangeSet.Create(["Meta/local-gate/mise.toml"]), selection));
        Assert.False(BaseFactImpact.RuleImplementationChanged(RawChangeSet.Create(["Meta/inspector-manifests/mise.toml"]), selection));
    }

    [Fact]
    public void RetirementRejectsUnreadProfileAndIncompatibleSelector()
    {
        var unreadProfile = RuleBuildSnapshot(profileRead: false);
        var invalidProfile = Assert.Throws<InvalidDataException>(() =>
            ProtectedSourceRuleBuildInputs.Read(unreadProfile, _ => throw new Xunit.Sdk.XunitException("unexpected selector call")));
        Assert.Contains(AdmissionProfile, invalidProfile.Message);

        var snapshot = RuleBuildSnapshot();
        var incompatible = Assert.Throws<InvalidOperationException>(() =>
            ProtectedSourceRuleBuildInputs.Read(snapshot, _ => new ProcessOutput(2, [], "unsupported command"u8.ToArray())));
        Assert.Contains("rule build input selector failed (2)", incompatible.Message);
        Assert.Throws<InvalidDataException>(() =>
            ProtectedSourceRuleBuildInputs.Read(snapshot, _ => new ProcessOutput(0, "[]"u8.ToArray(), [])));
    }

    private static RepositorySnapshot RuleBuildSnapshot(string? lockState = null, bool lockRead = true, bool profileRead = true)
    {
        var fixture = new RuleFixture();
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(fixture.Files[EngineeringManifest])!;
        manifest["rule_build_inputs"] = System.Text.Json.Nodes.JsonNode.Parse(
            """["Meta/tools-release.json",".editorconfig","tools/StrataLint.Engine/packages.lock.json"]""");
        var entries = new List<RawRepositoryEntry>
        {
            RawRepositoryEntry.FromText(EngineeringManifest, manifest.ToJsonString()),
            RawRepositoryEntry.FromText(RuleBuildBinding, """{"schema":"source-rule-build-inputs-v1"}"""),
            RawRepositoryEntry.FromText(AdmissionProfile, "test profile") with { ContentWasRead = profileRead },
            RawRepositoryEntry.FromText(".editorconfig", "root = true"),
        };
        var inventory = entries.Select(entry => new RepositoryPathInventoryEntry(
            entry.Path, "100644", "regular", "100644", null)).ToList();
        if (lockState is not null)
        {
            inventory.Add(new RepositoryPathInventoryEntry(EngineLock, "100644", lockState, "100644", null));
            if (lockState == "regular")
                entries.Add(RawRepositoryEntry.FromText(EngineLock, "{}") with { ContentWasRead = lockRead });
        }
        var raw = RawRepositorySnapshot.Create(entries, [.. inventory]);
        return Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
    }

    [Theory]
    [InlineData(800, false, false)]
    [InlineData(801, true, false)]
    [InlineData(1000, true, false)]
    [InlineData(1001, true, true)]
    public void SourceCapacityUsesCurrentArtifactBoundaries(int lines, bool report, bool block)
    {
        var fixture = new RuleFixture();
        const string path = "tools/fixtures/Capacity.cs";
        fixture.Files[path] = new string('\n', lines);
        var result = Source(fixture, RawChangeSet.Create([]), delta: false);
        Assert.Equal(block ? 1 : 0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var matches = json.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Where(d => d.GetProperty("Path").GetString() == path).ToArray();
        Assert.Equal(report ? 1 : 0, matches.Length);
        if (report)
            Assert.Equal(block ? 1 : 0, Assert.Single(matches).GetProperty("AdmissionEffect").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SourceCapacityMatchesNormalOwnerIncludingMaterialsAndExclusions(bool delta)
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] += new string('\n', 1001);
        fixture.Files["docs/develop/theory/Long.md"] = new string('\n', 5001);
        fixture.Files["Library/notes/Long.md"] = new string('\n', 3001);
        fixture.Files["lake-manifest.json"] = new string('\n', 1001);
        fixture.Files["Blueprint/D5/S0/Carrier/Ring.md"] = new string('\n', 1001);
        var changes = RawChangeSet.CreateWithKinds([
            ("docs/develop/theory/Long.md", RawChangeKind.Modified),
            ("Library/notes/Long.md", RawChangeKind.Added)]);
        var result = Source(fixture, changes, delta);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var messages = json.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Where(d => d.GetProperty("RuleId").GetProperty("Value").GetString() == "SL-003")
            .Select(d => d.GetProperty("Message").GetString()).Order().ToArray();
        var context = fixture.Build(changes);
        var expected = (delta ? RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(3), context)
            : RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(3), context.CurrentFacts))
            .Diagnostics.Select(d => d.Message).Order().ToArray();
        Assert.Equal(expected, messages);
    }

    [Fact]
    public void RejectedSourceReportsOnlyBlockingFindingsOnStandardErrorEvenWithLargeJson()
    {
        const int observationCount = 2200;
        const string invalidPath = "unexpected/path\r\n::notice::fixture\n##[warning]fixture.txt";
        var fixture = new RuleFixture();
        var softLimitArtifact = new string('\n', 801);
        for (var i = 0; i < observationCount; i++)
            fixture.Files[$"tools/fixtures/Group{i / 80}/Observation{i}.cs"] = softLimitArtifact;
        fixture.Files[RuleFixture.RingPath] += new string('\n', 1001);
        fixture.Files[invalidPath] = "invalid path\n";

        var result = Source(fixture, RawChangeSet.Create([]), delta: false);

        Assert.Equal(1, result.ExitCode);
        Assert.True(result.Output.Length > 402_979);
        using var json = JsonDocument.Parse(result.Output);
        var diagnostics = json.RootElement.GetProperty("diagnostics");
        Assert.Equal(observationCount, diagnostics.EnumerateArray().Count(d =>
            d.GetProperty("AdmissionEffect").GetInt32() == (int)AdmissionEffect.Observe));
        Assert.Contains(diagnostics.EnumerateArray(), d => d.GetProperty("Path").GetString() == invalidPath);

        var lines = result.Error.Split('\n');
        Assert.Equal(new[]
        {
            $"SL-003 {RuleFixture.RingPath}: artifact exceeds 1000 lines",
            @"SL-000 unexpected/path ::notice::fixture ##\u005Bwarning]fixture.txt: path must match exactly one FILEMAP entry; matches=0",
            "",
        }, lines);
    }

    [Theory]
    [InlineData(96, false, false, false)]
    [InlineData(97, true, true, false)]
    [InlineData(97, false, false, false)]
    [InlineData(192, false, false, false)]
    [InlineData(193, false, false, true)]
    public void CurrentToleranceAndDeltaMembershipAreDistinct(int count, bool introducePath, bool deltaBlocks, bool currentBlocks)
    {
        var fixture = new RuleFixture();
        for (var i = 0; i < count; i++)
        {
            var path = $"Library/notes/Note{i}.md";
            fixture.Files[path] = "note\n";
            if (!introducePath || i < count - 1) fixture.Baseline[path] = "note\n";
        }
        var changes = RawChangeSet.CreateWithKinds([($"Library/notes/Note{count - 1}.md",
            introducePath ? RawChangeKind.Added : RawChangeKind.Modified)]);
        Assert.Equal(currentBlocks ? 1 : 0, Source(fixture, changes, delta: false).ExitCode);
        Assert.Equal(currentBlocks || deltaBlocks ? 1 : 0, Source(fixture, changes, delta: true).ExitCode);
    }

    [Theory]
    [InlineData("Library/notes/Note.md", 3000, RawChangeKind.Added, 0)]
    [InlineData("Library/notes/Note.md", 3001, RawChangeKind.Added, 1)]
    [InlineData("Library/notes/Note.md", 3000, RawChangeKind.Modified, 0)]
    [InlineData("Library/notes/Note.md", 3001, RawChangeKind.Modified, 1)]
    [InlineData("Library/notes/Note.md", 3001, RawChangeKind.Deleted, 0)]
    [InlineData("Library/notes/Note.md", 3001, RawChangeKind.Copied, 0)]
    public void LibraryRespectsChangeScopeAndLineLimits(string path, int lines, RawChangeKind kind, int expected)
    {
        var fixture = new RuleFixture();
        fixture.Baseline[path] = new string('\n', lines);
        if (kind != RawChangeKind.Deleted) fixture.Files[path] = new string('\n', lines);
        var changes = RawChangeSet.CreateWithKinds([(path, kind)]);
        Assert.Equal(expected, Source(fixture, changes, delta: true).ExitCode);
        Assert.Equal(0, Source(fixture, changes, delta: false).ExitCode);
    }

    [Fact]
    public void LibraryLineLimitIgnoresExtensionCase()
    {
        var fixture = new RuleFixture();
        const string path = "Library/notes/Note.MD";
        fixture.Files[path] = new string('\n', 3001);
        var result = Source(fixture, RawChangeSet.Create([path]), delta: true);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Contains(json.RootElement.GetProperty("diagnostics").EnumerateArray(), d =>
            d.GetProperty("RuleId").GetProperty("Value").GetString() == "SL-003"
            && d.GetProperty("Path").GetString() == path
            && d.GetProperty("Message").GetString()!.Contains("3001 lines", StringComparison.Ordinal));
    }

    [Fact]
    public void DeltaIgnoresMissingLibraryBody()
    {
        var fixture = new RuleFixture();
        const string path = "Library/notes/Missing.md";
        fixture.Baseline[path] = new string('\n', 3001);
        Assert.Equal(0, Source(fixture, RawChangeSet.Create([path]), delta: true).ExitCode);
    }

    [Fact]
    public void SourceRejectsInvalidArgumentsBeforeRepositoryAccess()
    {
        var gateway = new FakeRepositoryGateway(RawChangeSet.Create([]), null, null);
        var environment = new ProductionCliEnvironment("/fixture", gateway, new FakeLeanReportSource(null));
        string[][] invalid =
        [
            [], ["--CURRENT"], ["--current", "--protected-base"],
            ["--delta", "--protected-base", "base"], ["--current", "--scope-base", "base"],
            ["--current", "--protected-base", "base", "--extra"],
        ];
        foreach (var arguments in invalid)
            Assert.Equal(new ExplicitCommandResult(2, "",
                "INFRASTRUCTURE_FAILURE USAGE: StrataLint check-source --current [--protected-base SHA]\n"),
                environment.CheckSource(arguments));
        Assert.Equal(0, gateway.ReadCount);
        Assert.Equal(0, gateway.PrepareCount);
    }

    [Theory]
    [InlineData(true, "current read")]
    [InlineData(false, "baseline read")]
    public void SourceReadsCurrentThenPreparedRevisionBeforeDecoding(bool failCurrent, string failure)
    {
        var gateway = new FakeRepositoryGateway(RawChangeSet.Create(["bad.txt"]), null, null,
            currentReader: () => failCurrent ? throw new IOException("current read")
                : RawRepositorySnapshot.Create([new RawRepositoryEntry("bad.txt", [0xff])]),
            revisionReader: _ => throw new IOException("baseline read"), addSourcePolicy: false);
        var environment = new ProductionCliEnvironment("/fixture", gateway, new FakeLeanReportSource(null));

        var result = environment.CheckSource(["--current", "--protected-base", "not-a-sha"]);

        Assert.Equal(new ExplicitCommandResult(2, "", $"INFRASTRUCTURE_FAILURE {failure}\n"), result);
        Assert.Equal(1, gateway.ReadCurrentCount);
        Assert.Equal(failCurrent ? 0 : 1, gateway.PrepareCount);
        if (failCurrent) Assert.Empty(gateway.ReadRevisionCalls);
        else Assert.Equal("baseline", Assert.Single(gateway.ReadRevisionCalls));
    }

    [Theory]
    [InlineData(false, "INFRASTRUCTURE_FAILURE Repository file must be strict UTF-8: bad.txt.\n")]
    [InlineData(true, "candidate FILEMAP is unavailable\n")]
    public void SourcePlaneFailurePrecedesDecodeOnlyWithProtectedBase(bool delta, string error)
    {
        var current = RawRepositorySnapshot.Create([new RawRepositoryEntry("bad.txt", [0xff])]);
        var gateway = new FakeRepositoryGateway(RawChangeSet.Create(["bad.txt"]), current,
            RawRepositorySnapshot.Create([]), addSourcePolicy: false);
        var environment = new ProductionCliEnvironment("/fixture", gateway, new FakeLeanReportSource(null));

        var result = environment.CheckSource(delta ? ["--current", "--protected-base", new string('a', 40)] : ["--current"]);

        Assert.Equal(new ExplicitCommandResult(2, "", error), result);
        Assert.Equal(1, gateway.ReadCurrentCount);
        Assert.Equal(delta ? 1 : 0, gateway.PrepareCount);
        Assert.Equal(delta ? 2 : 1, gateway.ReadCount);
    }

    [Fact]
    public void SourceKeepsInputAndPolicyFailuresSeparateFromRuleRejection()
    {
        var fixture = new RuleFixture();
        fixture.Files["unexpected/path.txt"] = "invalid path\n";
        Assert.Equal(1, Source(fixture, RawChangeSet.Create([]), delta: false).ExitCode);
        fixture.Files.Remove("unexpected/path.txt");
        fixture.Files["Meta/ci-checks.json"] = "{";
        Assert.Equal(1, Source(fixture, RawChangeSet.Create([]), delta: false).ExitCode);
        fixture.Files["Meta/FILEMAP.toml"] = "{";
        Assert.Equal(2, Source(fixture, RawChangeSet.Create([]), delta: false).ExitCode);
    }

    [Fact]
    public void DeltaUsesTouchedMembershipRatherThanNetCountOrUnrelatedPressure()
    {
        var fixture = new RuleFixture();
        for (var i = 0; i < 97; i++)
            fixture.Files[$"Library/notes/Note{i}.md"] = fixture.Baseline[$"Library/notes/Note{i}.md"] = "note\n";
        var unrelated = RawChangeSet.Create(["docs/develop/theory/Note.md"]);
        fixture.Files["docs/develop/theory/Note.md"] = "theory\n";
        Assert.Equal(0, Source(fixture, unrelated, delta: true).ExitCode);
        fixture.Files.Remove("Library/notes/Note0.md");
        fixture.Files["Library/notes/Renamed.md"] = "note\n";
        var rename = RawChangeSet.CreateWithKinds([("Library/notes/Note0.md", RawChangeKind.Deleted),
            ("Library/notes/Renamed.md", RawChangeKind.Added)]);
        Assert.Equal(1, Source(fixture, rename, delta: true).ExitCode);
        Assert.Equal(0, Source(fixture, rename, delta: false).ExitCode);
    }

    [Fact]
    public void ProductionGatewayReadsUntrackedAndUnstagedBytesWithoutReportOrIndexMutation()
    {
        using var directory = new TemporaryDirectory();
        var root = Path.Combine(directory.Path, "source prerequisite with spaces");
        Directory.CreateDirectory(root);
        var fixture = new RuleFixture();
        foreach (var (path, text) in fixture.Files) Write(path, text);
        string Git(params string[] args)
        {
            var result = TestProcessRunner.Run("git", args, root, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
            Assert.Equal(0, result.ExitCode);
            return Encoding.UTF8.GetString(result.StandardOutput).Trim();
        }
        Git("init", "-q");
        Git("add", ".");
        Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "base");
        var baseline = Git("rev-parse", "HEAD");
        var index = Git("ls-files", "--stage");
        var accepted = Run();
        Assert.Equal(0, accepted.ExitCode);
        AdmissionStandardError.AssertOnlyTimingEvents(accepted.StandardError);
        Write("Library/notes/Untracked.md", new string('\n', 3001));
        var rejected = Run();
        Assert.Equal(1, rejected.ExitCode);
        Assert.Contains(Encoding.UTF8.GetString(rejected.StandardError).Split('\n'),
            line => line.StartsWith("SL-003 Library/notes/Untracked.md: ", StringComparison.Ordinal));
        Write("Library/notes/Untracked.md", new string('\n', 3000));
        Assert.Equal(0, Run().ExitCode);
        Write(RuleFixture.RingPath, fixture.Files[RuleFixture.RingPath] + new string('\n', 1001));
        Assert.Equal(1, Run().ExitCode);
        Assert.Equal(index, Git("ls-files", "--stage"));
        Assert.Equal(baseline, Git("rev-parse", "HEAD"));
        Assert.False(Directory.Exists(Path.Combine(root, ".lake")));

        void Write(string path, string text)
        {
            var destination = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, text);
        }
        StrataLint.Runtime.ProcessOutput Run() => TestProcessRunner.Run("dotnet",
            [typeof(StrataLint.Cli.Program).Assembly.Location, "check-source", "--current", "--protected-base", baseline],
            root, TestBudgets.ScriptProcessHangGuard, 64 * 1024);
    }

    private static ExplicitCommandResult Source(RuleFixture fixture, RawChangeSet changes, bool delta)
    {
        static RawRepositorySnapshot Snapshot(Dictionary<string, string> files) =>
            RawRepositorySnapshot.Create(files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
        var gateway = new FakeRepositoryGateway(changes, Snapshot(fixture.Files), Snapshot(fixture.Baseline));
        var environment = new ProductionCliEnvironment("/fixture", gateway, new FakeLeanReportSource(null));
        return environment.CheckSource(delta ? ["--current", "--protected-base", new string('a', 40)] : ["--current"]);
    }
}
