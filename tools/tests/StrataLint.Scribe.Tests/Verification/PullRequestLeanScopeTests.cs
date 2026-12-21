using StrataLint.Engine;
using StrataLint.Scribe;

namespace StrataLint.Scribe.Tests;

public sealed class PullRequestLeanScopeTests
{
    [Theory]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    public void DeletedBlueprintPairUsesOnlyCandidateFiles(bool ignoreMarkdown, bool leaveIgnoredScript, int expected)
    {
        using var temporary = new TemporaryRoot();
        void Write(string path, string contents) => TemporaryFileSystem.File.WriteAllText(temporary.Resolve(path), contents);
        const string markdown = "Blueprint/D5/Missing.md";
        const string script = "Blueprint/D5/Missing.scribe.cs";
        TemporaryFileSystem.Directory.CreateDirectory(temporary.Resolve(".git/objects"));
        TemporaryFileSystem.Directory.CreateDirectory(temporary.Resolve(".git/refs/heads"));
        Write(".git/HEAD", "ref: refs/heads/fixture\n");
        Write("global.json", "{}");
        Write(".gitignore", script + "\n" + (ignoreMarkdown ? markdown + "\n" : ""));
        Write(markdown, "# Orphan");
        if (leaveIgnoredScript) Write(script, "invalid script outside candidate");
        Write("Meta/ReportProducers/scribe-content.json", """
            {"schema":"report-producer-scope-v2","registration":"lean-report-inputs.json","scope":"scribe-content","projects":[]}
            """);
        Write("lean-report-inputs.json", """
            {"inspector_sources":{"include":[],"exclude":[]},"producer_scopes":{
             "lean-report":{"include":[],"exclude":[]},"scribe-content":{"include":[],"exclude":[]}}}
            """);
        Write(EngineeringRegistrationFixture.Path, EngineeringRegistrationFixture.Manifest());
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = ScribeCli.Run(["lean-inputs", "--affected", "--paths-from", "-"], temporary.Path,
            output, error, new StringReader(markdown + "\0" + script + "\0"));
        Assert.True(code == expected, error.ToString());
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            GitRepositorySnapshotReader.ReadCurrent(temporary.Path))).Snapshot;
        if (expected == 2)
        {
            Assert.Contains("no matching .scribe.cs source", error.ToString(), StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, RawChangeSet.Create([markdown, script])));
        }
        else
        {
            using var plan = System.Text.Json.JsonDocument.Parse(output.ToString());
            Assert.Empty(plan.RootElement.GetProperty("paths").EnumerateArray());
            Assert.Empty(plan.RootElement.GetProperty("targets").EnumerateArray());
            var admission = PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, RawChangeSet.Create([markdown, script]));
            Assert.Empty(admission.Paths);
            Assert.Empty(admission.Targets);
        }
    }

    [Fact]
    public void ScopedProofCheckRejectsUnfrozenSorryAndPreservesFrontierException()
    {
        var incomplete = new LeanFileReport([], [new LeanDeclaration("probe", "theorem", "True", ["sorryAx"])]);
        var report = LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>
        {
            ["D5/Incomplete.lean"] = incomplete, ["D5/X_Frontier/Allowed.lean"] = incomplete,
        });
        var finding = Assert.Single(PullRequestLeanChecks.ProofFindings(report));
        Assert.Equal("D5/Incomplete.lean", finding.Path);
        Assert.Contains("sorryAx", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InstalledInspectorEquivalenceOnlyFiltersSyntheticImports()
    {
        using var temporary = new TemporaryRoot();
        const string inspector = "tools/lean-inspector/LeanInformationAudit/A.lean";
        const string explicitPath = "D5/Explicit.lean";
        var raw = RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText(explicitPath, "def n := 1"),
            RawRepositoryEntry.FromText("D5/Consumer.lean", "import D5.Explicit"),
            RawRepositoryEntry.FromText("D5/Catalog.lean", "import LeanInformationAudit.A"),
        ]);
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
        var changed = RawChangeSet.Create([inspector, explicitPath]);
        var original = PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, changed, () => false);
        Assert.Contains("D5.Catalog", original.Targets);
        var plan = PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, changed, () => false,
            new HashSet<string>(StringComparer.Ordinal) { inspector }, snapshot);
        Assert.Equal<string>(["D5.Consumer", "D5.Explicit"], plan.Targets);
        Assert.True(changed.ContainsPath(inspector));
    }

    [Fact]
    public void ConstantsUseOrdinaryLeanDependenciesAndOnlyNonemptyReportsNeedAxiomDebt()
    {
        using var temporary = new TemporaryRoot();
        const string owner = "D5/S3/Constants/Values.lean";
        var sources = RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText(owner, "def ah := 1"),
            RawRepositoryEntry.FromText("D5/Consumer.lean", "import D5.S3.Constants.Values"),
            RawRepositoryEntry.FromText(RepositoryRules.AxiomDebtPath, ""),
            RawRepositoryEntry.FromText("Meta/ReportProducers/scribe-content.json", """
                {"schema":"report-producer-scope-v2","registration":"lean-report-inputs.json","scope":"scribe-content","projects":[]}
                """),
            RawRepositoryEntry.FromText("lean-report-inputs.json", """
                {"inspector_sources":{"include":[],"exclude":[]},"producer_scopes":{
                 "lean-report":{"include":[],"exclude":[]},"scribe-content":{"include":[],"exclude":[]}}}
                """),
            RawRepositoryEntry.FromText(EngineeringRegistrationFixture.Path, EngineeringRegistrationFixture.Manifest()),
        ]);
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(sources)).Snapshot;
        var configOnly = PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, RawChangeSet.Create(["lakefile.toml"]));
        Assert.Empty(configOnly.Targets);
        var changedSource = PullRequestLeanChecks.CreatePlan(temporary.Path, snapshot, RawChangeSet.Create([owner]));
        Assert.Equal<string>(["D5.Consumer", "D5.S3.Constants.Values", "D5.X_Assumptions.AxiomDebt"], changedSource.Targets);
    }

    [Fact]
    public void FrozenAnnotationUpdateKeepsOwnerAndLeavesSourceChangesInScope()
    {
        using var temporary = new TemporaryRoot();
        const string owner = "D5/Owner.lean";
        const string state = "Golden/Frozen/state/D5/Owner.lean.json";
        const string pin = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string replacementPin = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string identity = "ns(n0,5:probe)";
        string Record(string hash = pin, string kind = "theorem", string annotations = "") =>
            $"{{\"statement_id\":\"{hash}\",\"declarations\":[{{\"declaration_name_key\":\"{identity}\",\"kind\":\"{kind}\"{annotations}}}]}}\n";
        RepositorySnapshot Snapshot(params RawRepositoryEntry[] entries) =>
            Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(RawRepositorySnapshot.Create(entries))).Snapshot;
        RepositorySnapshot Candidate(string record) => Snapshot(
            RawRepositoryEntry.FromText(owner, "theorem probe : True := trivial\n"),
            RawRepositoryEntry.FromText("D5/Consumer.lean", "import D5.Owner\n"),
            RawRepositoryEntry.FromText(state, record),
            RawRepositoryEntry.FromText("Meta/ReportProducers/scribe-content.json", """
                {"schema":"report-producer-scope-v2","registration":"lean-report-inputs.json","scope":"scribe-content","projects":[]}
                """),
            RawRepositoryEntry.FromText("lean-report-inputs.json", """
                {"inspector_sources":{"include":[],"exclude":[]},"producer_scopes":{
                 "lean-report":{"include":[],"exclude":[]},"scribe-content":{"include":[],"exclude":[]}}}
                """),
            RawRepositoryEntry.FromText(EngineeringRegistrationFixture.Path, EngineeringRegistrationFixture.Manifest()));

        var baseline = Snapshot(RawRepositoryEntry.FromText(state, Record()));
        var annotation = Candidate(Record(annotations: ",\"axioms\":[]"));
        var changedState = RawChangeSet.Create([state]);
        var changedSourceAndState = RawChangeSet.Create([owner, state]);
        Assert.Equal<string>(["D5.Owner"], PullRequestLeanChecks.CreatePlan(temporary.Path, annotation, changedState, baseline: baseline).Targets);
        string[] expanded = ["D5.Consumer", "D5.Owner"];
        Assert.Equal<string>(expanded, PullRequestLeanChecks.CreatePlan(temporary.Path, annotation, changedSourceAndState, baseline: baseline).Targets);
        Assert.Equal<string>(expanded, PullRequestLeanChecks.CreatePlan(temporary.Path, annotation, changedState).Targets);
        Assert.Equal<string>(expanded, PullRequestLeanChecks.CreatePlan(temporary.Path, annotation, changedState, baseline: Snapshot()).Targets);
        Assert.Equal<string>(expanded, PullRequestLeanChecks.CreatePlan(temporary.Path, Candidate(Record(replacementPin)), changedState, baseline: baseline).Targets);
        Assert.Equal<string>(expanded, PullRequestLeanChecks.CreatePlan(temporary.Path, Candidate(Record(kind: "def")), changedState, baseline: baseline).Targets);
        Assert.Throws<FormatException>(() => PullRequestLeanChecks.CreatePlan(temporary.Path, Candidate("{}\n"), changedState, baseline: baseline));
    }

    [Fact]
    public void InternalLibraryChangeSelectsItsDependentsAcrossSourceRoots()
    {
        var sources = RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText("src/Example/Basic.lean", "module\nprelude\n"),
            RawRepositoryEntry.FromText("src/Example/Topic.lean", "module\npublic import Example.Basic\n"),
            RawRepositoryEntry.FromText("D5/Consumer.lean", "import Example.Topic\n"),
            RawRepositoryEntry.FromText("src/Unrelated.lean", "module\nprelude\n"),
        ]);
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(sources)).Snapshot;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var programs = new HashSet<string>(StringComparer.Ordinal);
        PullRequestLeanChecks.AddAffectedModules(snapshot, ["Example.Basic"], targets, programs, includeInternal: true);
        Assert.Equal(["Example.Basic", "Example.Topic"], programs.Order(StringComparer.Ordinal));
        Assert.Equal("D5.Consumer", Assert.Single(targets));
    }

    [Fact]
    public void DeletedModuleReachesSurvivingImportersAndAuditorWithoutSelectingUnrelatedModules()
    {
        var sources = RawRepositorySnapshot.Create([
            RawRepositoryEntry.FromText("D5/Middle.lean", "public meta import all D5.Removed\n"),
            RawRepositoryEntry.FromText("Reg/Top.lean", "/- ignored import D5.Other -/\nimport D5.Middle\n"),
            RawRepositoryEntry.FromText("tools/lean-inspector/LeanInformationAuditRegTests/Probe.lean", "import Reg.Top\n"),
            RawRepositoryEntry.FromText("src/Example/Test.lean", "import D5.Middle\n"),
            RawRepositoryEntry.FromText("D5/Other.lean", "def other := 1\n"),
        ]);
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(sources)).Snapshot;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var programs = new HashSet<string>(StringComparer.Ordinal);
        PullRequestLeanChecks.AddAffectedModules(snapshot, ["D5.Removed"], targets, programs, includeInternal: false);
        Assert.Equal(["D5.Middle", "Reg.Top"], targets.Order(StringComparer.Ordinal));
        Assert.Equal("LeanInformationAuditRegTests.Probe", Assert.Single(programs));
    }
}
