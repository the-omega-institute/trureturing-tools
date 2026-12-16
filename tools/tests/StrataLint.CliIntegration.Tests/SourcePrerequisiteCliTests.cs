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
