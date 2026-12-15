using static StrataLint.TestSupport.TransactionFixture;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Cli;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed class DepositHeaderCommandTests
{
    [Theory]
    [InlineData("D5/S0/Carrier/Ring", false, false, true, 0)]
    [InlineData("D5/S0/Carrier/Other", false, false, true, 1)]
    [InlineData("D5/S0/Carrier/Other", false, true, true, 0)]
    [InlineData("not-a-gid", false, false, false, 0)]
    [InlineData("D5/S0/Carrier/Ring", true, false, true, 1)]
    public void PrepareReturnsRawInputsEvenWhenSl012Rejects(
        string gid, bool wrapped, bool duplicate, bool valid, int legacyExit)
    {
        var fixture = new RuleFixture();
        const string declaration = "def goldenRing : Nat := 0\n";
        var text = wrapped ? SevenLineWrappedDigest(gid, declaration) : ExactSixLineLean(gid + ".goldenRing", declaration);
        fixture.Files[RuleFixture.RingPath] = text;
        if (duplicate) fixture.Files["D5/S0/Carrier/Other.lean"] = text;
        fixture.Files[FrozenStatePath.FromModulePath(RepoPath.CreateKnown(RuleFixture.RingPath)).Value] = "{}\n";
        var snapshot = UtilityAdmissionTestSupport.Raw(fixture.Files);
        var repository = new FakeRepositoryGateway(RawChangeSet.Create([RuleFixture.RingPath]), snapshot, snapshot);
        var report = new FakeLeanReportSource(null);
        string[] arguments = ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40)];

        var legacy = DepositHeaderCheckCommand.Run(repository, report, arguments);
        var result = DepositHeaderCheckCommand.Run(repository, report, [.. arguments, "--prepare-header"]);
        Assert.Equal(legacyExit, legacy.ExitCode);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        using var json = JsonDocument.Parse(result.Output);
        var facts = json.RootElement;
        Assert.Equal(arguments[1], facts.GetProperty("target").GetString());
        Assert.Equal(arguments[3], facts.GetProperty("protectedBase").GetString());
        Assert.Equal(text.Split('\n').Take(7), facts.GetProperty("lines").EnumerateArray().Select(line => line.GetString()));
        Assert.Equal(valid, facts.GetProperty("validGid").GetBoolean());
        Assert.Equal(duplicate, facts.GetProperty("otherOwner").GetBoolean());
        Assert.Equal("accepted", facts.GetProperty("utility").GetString());
        Assert.Equal(0, report.CallCount);

        var native = DepositHeaderCheckCommand.Run(repository, report, [.. arguments, "--prepare-header"], includeUtility: true);
        Assert.Equal(0, native.ExitCode);
        using var frozen = JsonDocument.Parse(native.Output);
        Assert.True(frozen.RootElement.GetProperty("inputs").GetProperty("frozen").GetBoolean());
        Assert.Equal(JsonValueKind.Null, frozen.RootElement.GetProperty("inputs").GetProperty("report").ValueKind);
        Assert.False(frozen.RootElement.TryGetProperty("utility", out _));
        Assert.Equal(0, report.CallCount);

        var inputs = DepositHeaderCheckCommand.Run(repository, report, [.. arguments, "--prepare-header"], includePeers: true);
        Assert.Equal(0, inputs.ExitCode);
        using var candidate = JsonDocument.Parse(inputs.Output);
        Assert.False(candidate.RootElement.TryGetProperty("validGid", out _));
        Assert.False(candidate.RootElement.TryGetProperty("otherOwner", out _));
        var peers = candidate.RootElement.GetProperty("peers");
        Assert.Equal(duplicate ? 1 : 0, peers.GetArrayLength());
        if (duplicate)
        {
            Assert.Equal("D5/S0/Carrier/Other.lean", peers[0].GetProperty("path").GetString());
            Assert.Equal(text.Split('\n').Take(7), peers[0].GetProperty("lines").EnumerateArray().Select(line => line.GetString()));
        }
    }

    [Fact]
    public void PreparePeersIncludesNoncanonicalMatchesButNotOtherModuleIds()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = ExactSixLineLean("D5/S0/Carrier/Other.def", "def x := 0\n");
        fixture.Files["D5/S0/Carrier/Peer.lean"] = "/- GID:   D5/S0/Carrier/Other   \ninvalid\n";
        fixture.Files["D5/S0/Carrier/Peer2.lean"] = "/- GID: D5/S0/Carrier/Other2\ninvalid\n";
        var snapshot = UtilityAdmissionTestSupport.Raw(fixture.Files);
        var repository = new FakeRepositoryGateway(RawChangeSet.Create([RuleFixture.RingPath]), snapshot, snapshot);
        var inputs = DepositHeaderCheckCommand.Run(repository, new FakeLeanReportSource(null),
            ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40), "--prepare-header"],
            includePeers: true);
        Assert.Equal(0, inputs.ExitCode);
        using var candidate = JsonDocument.Parse(inputs.Output);
        var peer = Assert.Single(candidate.RootElement.GetProperty("peers").EnumerateArray());
        Assert.Equal("D5/S0/Carrier/Peer.lean", peer.GetProperty("path").GetString());
        Assert.Equal("invalid", peer.GetProperty("lines")[1].GetString());
    }

    [Fact]
    public void DepositHeaderCommandEvaluatesRegisteredSl012ForFrozenTargetWithoutLoadingLeanReport()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = TransactionFixture.ExactSixLineLean(
            RuleFixture.RingPath,
            "def goldenRing : Nat := 0\n");
        var statePath = FrozenStatePath.FromModulePath(
            RepoPath.CreateKnown(RuleFixture.RingPath)).Value;
        fixture.Files[statePath] = "{}\n";
        var current = RawRepositorySnapshot.Create(
            fixture.Files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
        var repository = new FakeRepositoryGateway(
            RawChangeSet.Create([RuleFixture.RingPath]),
            current,
            baseline: current);
        var environment = new ProductionCliEnvironment(
            "/repo",
            repository,
            new FakeLeanReportSource(null));
        var console = new BufferedConsole();

        var exitCode = CliApplication.Run(
            ["deposit-header-check", "--target", RuleFixture.RingPath, "--protected-base", new string('b', 40)],
            environment,
            console);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            $"DEPOSIT_HEADER_CHECKED SL-012 {RuleFixture.RingPath}\n",
            console.Output);
        Assert.Empty(console.Error);
    }

    [Fact]
    public void DepositHeaderCommandUsesRegisteredSl012ForSevenLineWrappedDigest()
    {
        var fixture = new RuleFixture();
        fixture.Files[RuleFixture.RingPath] = TransactionFixture.SevenLineWrappedDigest(
            "D5/S0/Carrier/Ring",
            "def goldenRing : Nat := 0\n");
        var current = RawRepositorySnapshot.Create(
            fixture.Files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
        var repository = new FakeRepositoryGateway(
            RawChangeSet.Create([RuleFixture.RingPath]),
            current,
            baseline: current);
        var environment = new ProductionCliEnvironment(
            "/repo",
            repository,
            new FakeLeanReportSource(null));
        var console = new BufferedConsole();

        var exitCode = CliApplication.Run(
            ["deposit-header-check", "--target", RuleFixture.RingPath, "--protected-base", new string('b', 40)],
            environment,
            console);

        Assert.Equal(1, exitCode);
        Assert.Equal(
            $"SL-012 {RuleFixture.RingPath}: {CanonicalHeaderFinding}\n",
            console.Output);
        Assert.Empty(console.Error);
    }


}

public sealed class DepositHeaderUtilityTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("task")]
    public void DepositReadsOnlyRelevantLeanPolicyBaselineAndUtilityTarget(string kind)
    {
        var fixture = new RuleFixture();
        var utility = kind switch
        {
            "atom" => UtilityAdmissionTestSupport.AddRefutationEvidence(fixture,
                $"kind=bounded-enumeration; basis=refutes=atom:{RuleFixture.FixtureAtomId}"),
            "task" => "kind=checker; basis=terminal=task:D5-T0098; instance=D5/S0/Carrier/Ring.goldenRing",
            _ => "none",
        };
        if (kind == "task") fixture.AddSyntheticUnregisteredFrontierTask("D5-T0098");
        AddUtility(fixture, utility);
        fixture.Files["Meta/Digestion/backfill/" + "unrelated/source.toml"] = "invalid TOML [\n";
        fixture.Files["Meta/Digestion/backfill/" + "unrelated/residual-open/" + new string('f', 64) + ".yaml"] = "invalid: [\n";
        fixture.Files["Meta/Digestion/atoms/sha256/" + new string('f', 64)] = "unrelated CAS\n";
        fixture.Files["docs/develop/theory/unrelated.md"] = "unrelated theory\n";
        var raw = UtilityAdmissionTestSupport.Raw(fixture.Files);
        var repository = new FakeRepositoryGateway(RawChangeSet.Create([RuleFixture.RingPath]), raw,
            UtilityAdmissionTestSupport.Raw(fixture.Baseline));
        var source = new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports));

        var result = DepositHeaderCheckCommand.Run(repository, source,
            ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40)]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, source.CallCount);
        Assert.Equal(0, repository.WholeTreeReadCount);
        Assert.Equal(0, repository.PrepareCount);
        Assert.Equal(new[] { ":(literal)" + RuleFixture.RingPath,
                ":(literal)" + FrozenStatePath.FromModulePath(RepoPath.CreateKnown(RuleFixture.RingPath)).Value },
            Assert.Single(repository.ScopedRevisionReads).Paths);
        Assert.DoesNotContain(repository.ScopedCurrentReads.SelectMany(paths => paths),
            path => path == "Meta/Digestion/backfill/".TrimEnd('/') || path == "Meta/BACKFILL.yaml"
                || path == "Meta" || path == "Golden/Frozen/state" || path == "Meta/Digestion/atoms/sha256/".TrimEnd('/'));
        Assert.DoesNotContain(repository.ScopedCurrentReads.SelectMany(paths => paths),
            path => path == "docs/develop/theory" || path == "docs/develop/theory/unrelated.md");
        Assert.Empty(repository.CurrentPathSearches);
        var native = DepositHeaderCheckCommand.Run(repository, source,
            ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40), "--prepare-header"], includeUtility: true);
        Assert.Equal(0, native.ExitCode);
        using var payload = JsonDocument.Parse(native.Output);
        var facts = payload.RootElement.GetProperty("inputs");
        Assert.False(facts.GetProperty("frozen").GetBoolean());
        var module = Assert.Single(facts.GetProperty("report").EnumerateArray());
        Assert.Equal(RuleFixture.RingPath, module.GetProperty("path").GetString());
        Assert.NotEmpty(module.GetProperty("declarations").EnumerateArray());
        Assert.Equal(kind == "task", facts.GetProperty("tasks").EnumerateArray().Any());
    }

    [Fact]
    public void MissingUtilityAtomIsDanglingWhenThereIsNoDigestionLedger()
    {
        var fixture = new RuleFixture();
        AddUtility(fixture, UtilityAdmissionTestSupport.AddRefutationEvidence(fixture,
            $"kind=bounded-enumeration; basis=refutes=atom:{RuleFixture.FixtureAtomId}"));
        foreach (var path in fixture.Files.Keys.Where(path => path == "Meta/BACKFILL.yaml"
                     || path.StartsWith("Meta/Digestion/backfill/", StringComparison.Ordinal)).ToArray())
            fixture.Files.Remove(path);

        var result = Run(fixture, new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports)));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("DEPOSIT_HEADER_UTILITY_TARGET_DANGLING", result.Output, StringComparison.Ordinal);
        Assert.Contains("target=atom:" + RuleFixture.FixtureAtomId, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DepositHeaderCheckRequiresUtilityForUnfrozenTarget()
    {
        var fixture = new RuleFixture();
        var source = new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports));
        var result = Run(fixture, source);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"DEPOSIT_HEADER_UTILITY_MISSING module={RuleFixture.RingPath}\n",
            result.Output);
        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(0, source.CallCount);
        var raw = UtilityAdmissionTestSupport.Raw(fixture.Files);
        var repository = new FakeRepositoryGateway(RawChangeSet.Create([RuleFixture.RingPath]), raw,
            UtilityAdmissionTestSupport.Raw(fixture.Baseline));
        var prepared = DepositHeaderCheckCommand.Run(repository, source,
            ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40), "--prepare-header"]);
        Assert.Equal(0, prepared.ExitCode);
        using var json = JsonDocument.Parse(prepared.Output);
        Assert.Equal("rejected", json.RootElement.GetProperty("utility").GetString());
        Assert.Equal(result.Output, json.RootElement.GetProperty("detail").GetString());
        var native = DepositHeaderCheckCommand.Run(repository, source,
            ["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40), "--prepare-header"], includeUtility: true);
        Assert.Equal(0, native.ExitCode);
        Assert.Equal(0, source.CallCount);
        using var payload = JsonDocument.Parse(native.Output);
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("inputs").GetProperty("report").ValueKind);
    }

    [Fact]
    public void DepositHeaderCheckRejectsDanglingDeclarationTarget()
    {
        var fixture = new RuleFixture();
        AddUtility(
            fixture,
            "kind=checker; basis=terminal=gid:D5/S0/Carrier/Ring.missing; instance=D5/S0/Carrier/Ring.goldenRing");
        var source = new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports));

        var result = Run(fixture, source);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"DEPOSIT_HEADER_UTILITY_TARGET_DANGLING module={RuleFixture.RingPath} "
            + "target=D5/S0/Carrier/Ring.missing\n",
            result.Output);
        Assert.Equal(1, source.CallCount);
    }

    [Fact]
    public void DepositHeaderCheckDoesNotRequireConsumerImportPath()
    {
        var fixture = new RuleFixture();
        AddUtility(
            fixture,
            "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing");
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath].Replace("def goldenRing",
            "import D5.S0.Carrier.ValuesBinding\n\ndef goldenRing", StringComparison.Ordinal);
        fixture.Reports[RuleFixture.RingPath] = fixture.Reports[RuleFixture.RingPath] with
        {
            Imports = ["D5.S0.Carrier.ValuesBinding"],
        };
        var source = new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports));

        var result = Run(fixture, source);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, source.CallCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("source")]
    [InlineData("materials")]
    public void ScopedDepositChecksEvidenceForAnUnimportedUtilityConsumer(string? defect)
    {
        var fixture = new RuleFixture();
        AddUtility(fixture, "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing");
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            UtilityAdmissionTestSupport.Raw(fixture.Files))).Snapshot;
        var scope = LeanReportScope.Create(snapshot, [RepoPath.CreateKnown(RuleFixture.RingPath)]);
        var selected = RepositorySnapshot.Create(snapshot.Files.Where(pair => scope.Paths.Contains(pair.Key))
            .ToImmutableDictionary());
        var report = LeanAxiomReport.Create(fixture.Reports.Where(pair => scope.Paths.Contains(RepoPath.CreateKnown(pair.Key)))
            .ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                Imports = LeanSourceCatalog.ParseFileImports(snapshot.Files[RepoPath.CreateKnown(pair.Key)], includeImplicitInit: true),
            }));
        using var root = new TemporaryDirectory();
        var path = Path.Combine(root.Path, "report.json");
        RawLeanReportArtifact.WriteFile(path, selected, report);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal));
        if (defect == "source") fixture.Files[RuleFixture.ValuesBindingPath] += "\ndef changedIdentity : Nat := 0\n";
        if (defect == "materials") File.Delete(RawLeanReportArtifact.MaterialsPath(path));

        var result = Run(fixture, new DagLedgerCommandPreparation.FileLeanReportSource(path));

        Assert.Equal(defect is null ? 0 : 1, result.ExitCode);
        if (defect is not null) Assert.Contains("DEPOSIT_HEADER_UTILITY_INPUT_UNKNOWN", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ScopedDepositIncludesUnimportedUtilityConsumerWithoutInventingEvidence()
    {
        var fixture = new RuleFixture();
        AddUtility(fixture, "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing");

        var result = Run(fixture, new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports)));

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void ScopedDepositRejectsMissingUnimportedUtilityConsumerEvidence()
    {
        var fixture = new RuleFixture();
        AddUtility(fixture, "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing");
        fixture.Reports.Remove("D5/S0/Carrier/ValuesBinding.lean");

        var result = Run(fixture, new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports)));

        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public void ScopedDepositRejectsUnimportedUtilityConsumerWithMissingDeclaration()
    {
        var fixture = new RuleFixture();
        AddUtility(fixture, "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.absent; premises=D5/S0/Carrier/Ring.goldenRing");

        var result = Run(fixture, new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports)));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("target=D5/S0/Carrier/ValuesBinding.absent", result.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedFirstFreezePreservesConsumerReachability(bool reachable)
    {
        var fixture = new RuleFixture();
        const string utility = "kind=numeric-reduction; "
            + "basis=consumer=D5/S0/Carrier/ValuesBinding.fixtureValue; premises=D5/S0/Carrier/Ring.goldenRing";
        AddUtility(fixture, utility);
        if (reachable)
        {
            fixture.Files[RuleFixture.ValuesBindingPath] = fixture.Files[RuleFixture.ValuesBindingPath]
                .Replace("def fixtureValue", "import D5.S0.Carrier.Ring\n\ndef fixtureValue", StringComparison.Ordinal);
            fixture.Reports[RuleFixture.ValuesBindingPath] = fixture.Reports[RuleFixture.ValuesBindingPath] with
            {
                Imports = ["D5.S0.Carrier.Ring"],
            };
        }
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            UtilityAdmissionTestSupport.Raw(fixture.Files))).Snapshot;
        var source = new FakeLeanReportSource(LeanAxiomReport.Create(fixture.Reports));

        var result = UtilityDeclarationValidator.Validate(UtilityValidationPhase.FirstFreeze,
            RepoPath.CreateKnown(RuleFixture.RingPath), utility, snapshot,
            () => LeanReportSourceScope.Load(source, snapshot, [RepoPath.CreateKnown(RuleFixture.RingPath)]));

        Assert.Equal(reachable, result.IsAccepted);
        Assert.Equal(reachable ? UtilityValidationFailure.None : UtilityValidationFailure.ConsumerUnreachable,
            result.Failure);
    }

    [Fact]
    public void DepositHeaderReportLoadFailureIsUtilityInputUnknown()
    {
        var fixture = new RuleFixture();
        AddUtility(
            fixture,
            "kind=certified-instance; basis=terminal=gid:D5/S0/Carrier/Ring.goldenRing");
        var source = new FakeLeanReportSource(null);

        var result = Run(fixture, source);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"DEPOSIT_HEADER_UTILITY_INPUT_UNKNOWN module={RuleFixture.RingPath} "
            + "reason=current-lean-report-load-failed\n",
            result.Output);
        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(1, source.CallCount);
    }

    [Fact]
    public void DepositHeaderCheckAllowsLegacyHeaderForFrozenTarget()
    {
        var fixture = new RuleFixture();
        var statePath = FrozenStatePath.FromModulePath(
            RepoPath.CreateKnown(RuleFixture.RingPath)).Value;
        fixture.Files[statePath] = "{}\n";
        fixture.Baseline[statePath] = "{}\n";
        var source = new FakeLeanReportSource(null);

        var result = Run(fixture, source);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, source.CallCount);
    }

    private static ExplicitCommandResult Run(
        RuleFixture fixture,
        ILeanReportSource source)
    {
        var current = RawRepositorySnapshot.Create(
            fixture.Files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
        var repository = new FakeRepositoryGateway(
            RawChangeSet.Create([RuleFixture.RingPath]),
            current,
            baseline: UtilityAdmissionTestSupport.Raw(fixture.Baseline));
        var environment = new ProductionCliEnvironment("/repo", repository, source);
        return environment.DepositHeaderCheck(["--target", RuleFixture.RingPath, "--protected-base", new string('b', 40)]);
    }

    private static void AddUtility(RuleFixture fixture, string utility) =>
        fixture.Files[RuleFixture.RingPath] = fixture.Files[RuleFixture.RingPath].Replace(
            "   anchors: []\n",
            $"   anchors: []\n   utility: {utility}\n",
            StringComparison.Ordinal);
}
