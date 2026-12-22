using StrataLint.Cli;
using StrataLint.Engine;

namespace StrataLint.Tests;

public sealed class TrustTopologyTests
{
    private const string EngineGidSourcePath =
        "tools/StrataLint.Engine/Coordinates/Gid.cs";
    private const string CliProgramSourcePath = "tools/StrataLint.Cli/Program.cs";
    private const string ThisTestSourcePath =
        "tools/tests/StrataLint.Tests/Admission/TrustTopologyTests.cs";
    private const string SolutionPath = WorktreeCommand.SolutionPath;
    private const string EngineProjectPath =
        "tools/StrataLint.Engine/StrataLint.Engine.csproj";
    private const string EngineLockPath =
        "tools/StrataLint.Engine/packages.lock.json";
    private const string RawDefinitionSourcePath = "Blueprint/D5/S1/Digit/Raw.scribe.cs";
    private const string BootstrapGatePath =
        "tools/StrataLint.Engine/Admission/BootstrapGate.cs";
    private const string BlueprintSourcePath = "Blueprint/D5/S0/Carrier/Ring.scribe.cs";
    private const string BlueprintProjectionPath = "Blueprint/D5/S0/Carrier/Ring.md";
    private const string ProtectedScribeEmissionsPath =
        "tools/Generated/scribe-emissions.v1.json";
    private const string ProtectedAnchorCatalogPath =
        "tools/Generated/anchor-catalog.v1.json";

    public static TheoryData<string> ProtectedPaths => new()
    {
        EngineGidSourcePath,
        CliProgramSourcePath,
        ThisTestSourcePath,
        "Meta/FILEMAP.toml",
        "Meta/domains.yaml",
        RuleFixture.HeartsPath,
        RepositoryPathPolicy.AssumptionRegistryPath,
        SolutionPath,
        EngineProjectPath,
        "global.json",
        "Directory.Build.props",
        "Directory.Packages.props",
        EngineLockPath,
        RawDefinitionSourcePath,
        "lean-toolchain",
        ".github/CODEOWNERS",
        RuleFixture.WorkflowPath,
        RuleFixture.StageScriptPath,
    };

    public static TheoryData<string> DataPaths => new()
    {
        "Meta/BACKFILL.yaml",
        "Meta/FILEMAP.toml",
        "tools/tests/StrataLint.Tests/Rules/TestFileMap.cs",
        "Library/queries.yaml",
    };

    [Theory]
    [InlineData(BootstrapGatePath, "Tools/StrataLint.Engine/Admission/BootstrapGate.cs")]
    [InlineData("Meta/FILEMAP.toml", "Meta/filemap.toml")]
    [InlineData("Meta/domains.yaml", "other/Meta/domains.yaml")]
    [InlineData("D5/Hearts.lean", "Hearts.lean")]
    [InlineData("D5/X_Assumptions/A.lean", "D5/X_AssumptionsExtra/A.lean")]
    [InlineData("mEtA/gOlDeN/state.json", "Meta/golden-old/state.json")]
    [InlineData("D5/\u6570/GOLDEN/x", "Golden/x")]
    [InlineData("Build.sln", "Build.SLN")]
    [InlineData("Build.slnx", "Build.slnx.bak")]
    [InlineData("src/\U0001F4E6.csproj", "src/a.Csproj")]
    [InlineData(BlueprintSourcePath, BlueprintProjectionPath)]
    [InlineData("Makefile", "src/Makefile")]
    [InlineData("global.json", "Global.json")]
    [InlineData("Directory.Build.custom", "Directory.Builder.props")]
    [InlineData("Directory.Packages.targets", "src/Directory.Packages.props")]
    [InlineData("src/mypackages.lock.json", "src/Packages.lock.json")]
    [InlineData("src/myNUGET.cOnFiG", "src/NuGet.Conf\u0130g")]
    [InlineData("lean-toolchain", "lean-toolchain.old")]
    [InlineData("lakefile.toml", "lakefile.lean")]
    [InlineData("lake-manifest.json", "src/lake-manifest.json")]
    [InlineData(".github/CODEOWNERS", ".github/codeowners")]
    [InlineData(".github/workflows/nested/check.yml", ".github/workflows-old/check.yml")]
    [InlineData(".github/scripts/check", ".github/Scripts/check")]
    public void DeclarativeProtectionPolicyPreservesTheExistingPredicate(string hit, string miss)
    {
        var positive = RawChangeSet.Create([hit]);
        var negative = RawChangeSet.Create([miss]);
        Assert.True(BootstrapProtectionPolicy.IsProtected(positive.Paths[0]));
        Assert.False(BootstrapProtectionPolicy.IsProtected(negative.Paths[0]));
        Assert.True(BootstrapGate.IsProtected(positive.Paths[0]));
        Assert.False(BootstrapGate.IsProtected(negative.Paths[0]));

        var required = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(
            BootstrapGate.Evaluate(positive));
        Assert.Equal(hit, Assert.Single(required.ChangeSet.Paths).Value);
        Assert.IsType<BootstrapOutcome.Clear>(BootstrapGate.Evaluate(negative));
    }

    [Fact]
    public void EmptyChangeSetProducesClearCapability()
    {
        var clear = Assert.IsType<BootstrapOutcome.Clear>(BootstrapGate.Evaluate(RawChangeSet.Create([])));
        Assert.NotNull(clear.Capability);
    }

    [Fact]
    public void Sl022RejectsAnInvalidProfileBeforeReadingAnyLaterPath()
    {
        var valid = RepoPath.CreateKnown("Makefile");
        var ordinary = RepoPath.CreateKnown("README.md");
        foreach (var invalid in new MetaChangeSet[]
                 {
                     new(default), new([]), new([valid, ordinary, null!]),
                 })
        {
            Assert.Equal("changeSet", Assert.Throws<ArgumentException>(() =>
                MetaEvaluationProfile.ForProtectedSurface(invalid)).ParamName);
            Assert.Equal("changeSet", Assert.Throws<ArgumentException>(() =>
                BootstrapGate.CreateSl022Diagnostics(invalid)).ParamName);
        }

        var broken = new MetaChangeSet([valid, null!]);
        Assert.Throws<NullReferenceException>(() => BootstrapGate.CreateSl022Diagnostics(broken));
        var recovered = Assert.Single(BootstrapGate.CreateSl022Diagnostics(new MetaChangeSet([valid])));
        Assert.Equal("SL-022", recovered.RuleId.Value);
        Assert.Equal(AdmissionEffect.HumanGate, recovered.AdmissionEffect);
    }

    [Fact]
    public void GateKeepsProtectedInputOrderWhileDiagnosticsSortByOrdinalPath()
    {
        const string first = "tools/\uE000.csproj";
        const string last = "tools/\U00010000.sln";
        var changes = RawChangeSet.CreateWithKinds([
            (first, RawChangeKind.Deleted),
            (BlueprintProjectionPath, RawChangeKind.Modified),
            ("Makefile", RawChangeKind.Copied),
            (last, RawChangeKind.Added),
        ]);

        var required = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(
            BootstrapGate.Evaluate(changes));
        Assert.Equal(new[] { first, "Makefile", last }, required.ChangeSet.Paths.Select(path => path.Value));
        Assert.Equal(new[] { "Makefile", last, first },
            BootstrapGate.CreateSl022Diagnostics(required.ChangeSet).Select(item => item.Path));
    }

    [Fact]
    public void AddedStateFragmentDoesNotProduceSl022Diagnostics()
    {
        var path = FrozenStatePath.FromModulePath(RepoPath.CreateKnown("D5/S0/Carrier/Probe.lean")).Value;

        var clear = Assert.IsType<BootstrapOutcome.Clear>(
            BootstrapGate.Evaluate(RawChangeSet.Create([path])));

        Assert.NotNull(clear.Capability);
    }

    [Fact]
    public void ProtectedScribeEmissionsInputProducesExactSl022Diagnostic()
    {
        AssertExactSl022Diagnostic(ProtectedScribeEmissionsPath);
    }

    [Fact]
    public void ProtectedAnchorCatalogInputProducesExactSl022Diagnostic()
    {
        AssertExactSl022Diagnostic(ProtectedAnchorCatalogPath);
    }

    [Theory]
    [MemberData(nameof(ProtectedPaths))]
    [BaseFactScopeProbe(22)]
    public void Sl022MarksEveryProtectedSurfaceAsVerificationRequired(string path)
    {
        var changes = RawChangeSet.Create(new[] { path });

        var outcome = BootstrapGate.Evaluate(changes);

        var verification = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(outcome);
        Assert.Contains(verification.ChangeSet.Paths, item => item.Value == path);
        var profile = MetaEvaluationProfile.ForProtectedSurface(verification.ChangeSet);
        Assert.Null(profile.ClearCapability);
        Assert.Same(verification.ChangeSet, profile.ProtectedChangeSet);
    }

    [Fact]
    public void Sl022StillClassifiesEngineSourceAsMetaProgram()
    {
        var changes = RawChangeSet.Create(new[] { EngineGidSourcePath });

        var outcome = BootstrapGate.Evaluate(changes);

        Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(outcome);
    }

    [Theory]
    [InlineData(RuleFixture.BlueprintPath)]
    public void ContentContributionProducesAnUnforgeableMetaClearCapability(string path)
    {
        var changes = RawChangeSet.Create(new[] { path });

        var outcome = BootstrapGate.Evaluate(changes);

        var clear = Assert.IsType<BootstrapOutcome.Clear>(outcome);
        Assert.NotNull(clear.Capability);
        Assert.Empty(typeof(MetaClear).GetConstructors());
    }

    [Fact]
    public void RuleCatalogIsExplicitCompleteAndCannotDowngradeEffectsFromConfiguration()
    {
        var descriptors = RuleCatalog.Default.Descriptors;

        Assert.Equal(27, descriptors.Length);
        Assert.Equal(27, descriptors.Select(item => item.Id).Distinct().Count());
        Assert.Equal(
            Enumerable.Range(1, 23).Except([5, 16, 18]).Select(RuleId.CreateKnown)
                .Append(RuleId.CreateKnown(25))
                .Append(RuleId.CreateKnown(26))
                .Append(RuleId.CreateKnown(28))
                .Append(RuleId.CreateKnown(30))
                .Append(RuleId.CreateKnown(31))
                .Append(RuleId.CreateKnown(32))
                .Append(RuleId.CreateKnown(34)),
            descriptors.Select(item => item.Id));
        Assert.Equal(
            AdmissionEffect.HumanGate,
            descriptors.Single(item => item.Id.Value == "SL-022").AdmissionEffect);
        Assert.All(
            descriptors.Where(item => item.Id.Value is not (
                "SL-007" or "SL-009" or "SL-014" or "SL-022" or "SL-023" or "SL-028" or "SL-034")),
            item => Assert.Equal(AdmissionEffect.Block, item.AdmissionEffect));
        Assert.All(
            descriptors.Where(item => item.Id.Value is "SL-023" or "SL-028" or "SL-034"),
            item => Assert.Equal(AdmissionEffect.Observe, item.AdmissionEffect));
        Assert.All(
            descriptors.Where(item => item.Id.Value is "SL-007" or "SL-009" or "SL-013" or "SL-014"),
            item => Assert.Equal(RuleLifecycle.Deferred, item.Lifecycle));
    }

    private static void AssertExactSl022Diagnostic(string protectedPath)
    {
        var verification = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(
            BootstrapGate.Evaluate(RawChangeSet.Create([protectedPath])));

        var diagnostic = Assert.Single(BootstrapGate.CreateSl022Diagnostics(verification.ChangeSet));
        Assert.Equal("SL-022", diagnostic.RuleId.Value);
        Assert.Equal(protectedPath, diagnostic.Path);
    }
}
