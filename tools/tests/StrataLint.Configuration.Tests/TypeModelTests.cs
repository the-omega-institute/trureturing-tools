using System.Text;
using StrataLint.Configuration;
using StrataLint.TestSupport;
using Xunit;
using StrataLint.Engine;

namespace StrataLint.Configuration.Tests;

public sealed class TypeModelTests
{
    [Fact]
    public void DeepAddressesPreserveDeclarationsAndReverseTheModulePath()
    {
        var chain = string.Join("/", Enumerable.Range(0, 160).Select(i => i % 2 == 0 ? "Outer" : "Inner"));
        var module = $"D5/S0/Carrier/{chain}/Ring";
        Assert.True(Gid.TryParse(module + ".\u03b1_2", out var gid));
        Assert.Equal(module + ".lean", gid.Path.Value);
        Assert.Equal(module + ".\u03b1_2", Gid.FromTarget(gid.ToTarget()).Value);
        Assert.True(RepositoryPathPolicy.TryResolve(gid.Path, out var inverse));
        Assert.Equal(module, inverse!.Value);
        Assert.False(Gid.TryParse(module + ".\u0301", out _));
        Assert.False(Gid.TryParse(module + ".\U00010400", out _));
    }

    [Theory]
    [InlineData("Blueprint/Trureturing.Content.csproj")]
    [InlineData("Blueprint/Another.Content.csproj")]
    [InlineData("Blueprint/trureturing.content.csproj")]
    [InlineData("Blueprint/Program.cs")]
    [InlineData("Blueprint/packages.lock.json")]
    public void BlueprintContentCompositionBuildFilesAreClosedWorldRegistered(string value)
    {
        var path = RepoPath.CreateKnown(value);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Theory]
    [InlineData("Blueprint/D5/Foo.csproj")]
    [InlineData("Blueprint/random.txt")]
    [InlineData("Blueprint/sub/x.csproj")]
    [InlineData("Blueprint/Trureturing.Content.sln")]
    [InlineData("Blueprint/Trureturing.Content.slnx")]
    [InlineData("Blueprint/D5/Trureturing.Content.csproj")]
    [InlineData("Blueprint/FOO.CSPROJ")]
    [InlineData("Blueprint/Foo.csproj.bak")]
    [InlineData("Blueprint/.csproj")]
    [InlineData("Blueprint/Directory.Build.props")]
    [InlineData("Blueprint/Directory.Build.targets")]
    [InlineData("Blueprint/NuGet.Config")]
    [InlineData("Blueprint/.editorconfig")]
    [InlineData("Blueprint/Main.cs")]
    public void BlueprintContentCompositionBuildFileNeighborsRemainSl000Blocked(string value)
    {
        var path = RepoPath.CreateKnown(value);

        var issue = Assert.IsType<RepositoryPathIssue>(
            RepositoryPathPolicy.Validate(path, Policy()));

        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.Equal(value, issue.Path);
        Assert.Equal(
            "noncanonical Blueprint artifact: path is not a canonical semantic artifact",
            issue.Message);
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Fact]
    public void BlueprintCompositionRootAllowsOnlyOneDirectProject()
    {
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create([
                RawRepositoryEntry.FromText("Blueprint/One.csproj", "<Project />\n"),
                RawRepositoryEntry.FromText("Blueprint/Two.csproj", "<Project />\n"),
            ]))).Snapshot;

        var descriptor = new RuleDescriptor(
            RuleId.CreateKnown(15),
            "test",
            DisplaySeverity.Error,
            "test",
            AdmissionEffect.Observe,
            RuleLifecycle.Active,
            null);
        var finding = Assert.Single(RepositoryPathPolicy.Evaluate(snapshot, Policy(), descriptor));

        Assert.Equal("Blueprint/Two.csproj", finding.Path);
        Assert.Equal("Blueprint composition root allows at most one direct .csproj", finding.Message);
    }

    [Fact]
    public void BlueprintScopeStopsAtTheFirstHitAndReportsAllAdditionalProjects()
    {
        const string first = "Blueprint/A.csproj";
        const string second = "Blueprint/\U00010000.csproj";
        const string third = "Blueprint/\uE000.csproj";
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create(new[] { third, first, second, "Blueprint/sub/Other.csproj",
                "Blueprint/.csproj", "Blueprint/Program.cs", "Blueprint/packages.lock.json",
                "Blueprint/D5/S1/Graph/Ring.scribe.cs" }
                .Select(path => RawRepositoryEntry.FromText(path, "\n")).ToArray()))).Snapshot;
        var descriptor = new RuleDescriptor(RuleId.CreateKnown(15), "test", DisplaySeverity.Error,
            "test", AdmissionEffect.Observe, RuleLifecycle.Active, null);
        var visited = new List<string>();
        var findings = RepositoryPathPolicy.EvaluateCompositionFindings(snapshot, descriptor, path =>
        {
            visited.Add(path);
            return path == second;
        });
        Assert.Equal(new[] { first, second }, visited);
        Assert.Equal(new[] { second, third }, findings.Select(finding => finding.Path));
        visited.Clear();
        Assert.Empty(RepositoryPathPolicy.EvaluateCompositionFindings(snapshot, descriptor, path =>
        {
            visited.Add(path);
            return false;
        }));
        Assert.Equal(new[] { first, second, third }, visited);
    }

    private static RepositorySnapshot PathSnapshot(params string[] paths) =>
        Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create(paths.Select(path => RawRepositoryEntry.FromText(path, "\n")).ToArray()))).Snapshot;

    [Fact]
    public void PathFindingsPrecedeCompositionAndPreserveDiagnosticMetadata()
    {
        const string first = "Blueprint/A.csproj", second = "Blueprint/B.csproj", third = "Blueprint/C.csproj";
        const string supplementary = "Blueprint/\U00010000.txt", privateUse = "Blueprint/\uE000.txt";
        const string unknown = "D5/S0/Unknown/Ring.lean";
        var snapshot = PathSnapshot(privateUse, third, unknown, supplementary, second, first);
        var descriptor = new RuleDescriptor(RuleId.CreateKnown(15), "paths", DisplaySeverity.Warning,
            "test", AdmissionEffect.Observe, RuleLifecycle.Active, null);
        var policy = Policy();
        static Diagnostic Shape(string path) => new(RuleId.CreateKnown(0), "Repository entry shape",
            DisplaySeverity.Error, AdmissionEffect.Block, path,
            "noncanonical Blueprint artifact: path is not a canonical semantic artifact");
        Diagnostic Finding(string path, string message) => new(descriptor.Id, descriptor.Title,
            descriptor.DisplaySeverity, descriptor.AdmissionEffect, path, message);
        var domain = Finding(unknown, "path is outside the FILEMAP Evidence policy or controlled domain vocabulary");
        const string compositionMessage = "Blueprint composition root allows at most one direct .csproj";
        var extra = Finding(second, compositionMessage);
        var last = Finding(third, compositionMessage);
        Assert.Equal(new[] { Shape(supplementary), Shape(privateUse), domain, extra, last },
            RepositoryPathPolicy.Evaluate(snapshot, policy, descriptor));

        var visited = new List<string>();
        var scoped = RepositoryPathPolicy.Evaluate(snapshot, policy, descriptor, path =>
        {
            visited.Add(path);
            return path is second or privateUse or unknown;
        });
        Assert.Equal(new[] { first, second, third, supplementary, privateUse, unknown, first, second }, visited);
        Assert.Equal(new[] { Shape(privateUse), domain, extra, last }, scoped);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void ScopeFailureStopsAtTheThrowingPathInEitherPass(int stopAt)
    {
        const string a = "Blueprint/A.csproj", b = "Blueprint/B.csproj", c = "Blueprint/C.csproj";
        var snapshot = PathSnapshot(c, a, b);
        var descriptor = new RuleDescriptor(RuleId.CreateKnown(15), "paths", DisplaySeverity.Warning,
            "test", AdmissionEffect.Observe, RuleLifecycle.Active, null);
        var visited = new List<string>();
        var failure = new InvalidOperationException("scope");
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            RepositoryPathPolicy.Evaluate(snapshot, Policy(), descriptor, path =>
            {
                visited.Add(path);
                if (visited.Count == stopAt) throw failure;
                return false;
            }));
        Assert.Same(failure, thrown);
        Assert.Equal(new[] { a, b, c, a, b, c }.Take(stopAt), visited);

        visited.Clear();
        var recovered = RepositoryPathPolicy.Evaluate(snapshot, Policy(), descriptor, path =>
        {
            visited.Add(path);
            return path == c;
        });
        Assert.Equal(new[] { a, b, c, a, b, c }, visited);
        Assert.Equal(new[] { b, c }, recovered.Select(issue => issue.Path));
    }

    [Fact]
    public void ScalarAndOrderedChecksKeepEntryFailuresAheadOfCoordinateFailures()
    {
        var map = TestFileMap.Canonical
            .Replace("Generated/**", "Evidence/D5/**", StringComparison.Ordinal)
            .Replace("\"D5/**\"", "\"D5/S0/**\"", StringComparison.Ordinal);
        var policy = PolicyLoadAssert.Accepted(RepositoryPolicyLoader.Load(
            Encoding.UTF8.GetBytes(map), Encoding.UTF8.GetBytes(TestFileMap.Domains))).Policy;
        const string bad = "Evidence/D5/S0/Unknown/raw.json";
        const string external = "Evidence/D5/experiments/D5-X0001.result.json";
        const string orphan = "Reg/D5/X_Assumptions/Ring.lean";
        const string formal = "D5/S0/Carrier/Algebra/Ring.lean";
        const string definition = "Blueprint/D5/S0/Carrier/Algebra/Ring.scribe.cs";
        const string unknown = "D5/S0/Unknown/Ring.lean";
        Assert.Equal(2, policy.Manifest.Match(bad).Length);
        Assert.Equal(2, policy.Manifest.Match(external).Length);
        Assert.Empty(policy.Manifest.Match("D5/X_Assumptions/Ring.lean"));
        var descriptor = new RuleDescriptor(RuleId.CreateKnown(15), "paths\uD800", (DisplaySeverity)42,
            "test", (AdmissionEffect)(-1), RuleLifecycle.Active, null);
        static Diagnostic Shape(string path, string message) => new(RuleId.CreateKnown(0),
            "Repository entry shape", DisplaySeverity.Error, AdmissionEffect.Block, path, message);
        Diagnostic[] expected = [
            new(descriptor.Id, descriptor.Title, descriptor.DisplaySeverity, descriptor.AdmissionEffect,
                unknown, "path is outside the FILEMAP Evidence policy or controlled domain vocabulary"),
            Shape(bad, "path must match exactly one FILEMAP entry; matches=2"),
            Shape(external, RepositoryPathPolicy.ExperimentalMaterialsMessage),
            Shape(orphan, "noncanonical Reg declaration artifact"),
        ];
        var snapshot = PathSnapshot(orphan, external, definition, bad, formal, unknown);
        Assert.Equal(expected, RepositoryPathPolicy.Evaluate(snapshot, policy, descriptor));
        Assert.Equal(expected, RepositoryPathPolicy.EvaluatePathFindings(snapshot, policy, descriptor));
        foreach (var item in expected)
            Assert.Equal(new RepositoryPathIssue(item.RuleId, item.Path, item.Message),
                RepositoryPathPolicy.Validate(RepoPath.CreateKnown(item.Path), policy));
    }

    [Fact]
    public void BlueprintCompositionRootUsesOrdinalExtensionAndRejectsDirectoryShape()
    {
        Assert.True(RepositoryPathPolicy.IsBlueprintContentCompositionBuildFile(
            "Blueprint/trureturing.content.csproj"));
        Assert.False(RepositoryPathPolicy.IsBlueprintContentCompositionBuildFile(
            "Blueprint/D5/Future.Content.csproj"));
        Assert.False(RepositoryPathPolicy.IsBlueprintContentCompositionBuildFile(
            "Blueprint/FOO.CSPROJ"));
        var exception = Assert.Throws<ArgumentException>(
            () => RepoPath.CreateKnown("Blueprint/Trureturing.Content.csproj/"));
        Assert.Equal("Invalid repository path. (Parameter 'value')", exception.Message);
    }

    [Fact]
    public void ProblemPoolCandidateIsClosedWorldRegisteredButNotASemanticTarget()
    {
        var path = RepoPath.CreateKnown("Problems/wall-sun-sun-golden-unit-lift.md");

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    // The one-problem-one-file partition of spec 11.20.3 has no guard of its own:
    // a nested path, a non-Markdown payload and an uppercase stem are rejected only
    // because the canonical path predicate does not match them, so the SL-000
    // direction is pinned here rather than left to the committed files.
    [Theory]
    [InlineData("Problems/sub/x.md")]
    [InlineData("Problems/index.json")]
    [InlineData("Problems/Foo.md")]
    [InlineData("Problems/wall-sun-sun.md.bak")]
    [InlineData("Problems/.md")]
    [InlineData("ProblemsX/a.md")]
    public void ProblemPoolPathGrammarRejectsNoncanonicalNeighbors(string value)
    {
        var path = RepoPath.CreateKnown(value);

        var issue = Assert.IsType<RepositoryPathIssue>(
            RepositoryPathPolicy.Validate(path, Policy()));

        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.Equal(value, issue.Path);
        Assert.Equal(value.StartsWith("Problems/", StringComparison.Ordinal)
            ? "unknown top-level artifact"
            : "path must match exactly one FILEMAP entry; matches=0", issue.Message);
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Fact]
    public void RetiredDigestionProjectionPathIsRejected()
    {
        const string value = "Generated/echo-residuals/source-a.md";
        var issue = Assert.IsType<RepositoryPathIssue>(RepositoryPathPolicy.Validate(RepoPath.CreateKnown(value), Policy()));
        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.Equal(value, issue.Path);
        Assert.False(RepositoryPathPolicy.TryResolve(RepoPath.CreateKnown(value), out _));
    }

    private const string PaperRecipePath = "Papers/recipes/D5-P001.yaml";

    [Fact]
    public void RetiredFormalizationReceiptResidenceIsRejected()
    {
        const string value =
            "Meta/Digestion/formalizations/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.v1.json";
        var path = RepoPath.CreateKnown(value);

        var issue = Assert.IsType<RepositoryPathIssue>(
            RepositoryPathPolicy.Validate(path, Policy()));

        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.Equal(value, issue.Path);
        Assert.Equal("unknown Meta artifact", issue.Message);
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/extra")]
    public void DigestionCasPathGrammarRejectsNoncanonicalNeighbors(string relative)
    {
        var value = "Meta/Digestion/atoms/sha256/" + relative;
        var path = RepoPath.CreateKnown(value);

        Assert.NotNull(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    private const string RawDefinitionSourcePath = "Blueprint/D5/S1/Digit/Raw.scribe.cs";

    [Fact]
    public void GidRejectsUnsafeMachineCharacters()
    {
        Assert.False(Gid.TryParse("D5/S0/Carrier/Ring@bad", out _));
    }

    [Fact]
    public void RepoPathRejectsTraversalAndBackslashes()
    {
        Assert.False(RepoPath.TryCreate("../D5/S0/Carrier/Ring.lean", out _));
        Assert.False(RepoPath.TryCreate("D5\\S0\\Carrier\\Ring.lean", out _));
    }

    [Fact]
    public void RuleAndCaseIdsAreClosedByGrammar()
    {
        Assert.True(RuleId.TryCreate("SL-022", out _));
        Assert.True(RuleId.TryCreate("SL-023", out _));
        Assert.False(RuleId.TryCreate("SL-024", out _));
        Assert.True(RuleId.TryCreate("SL-025", out _));
        Assert.False(RuleId.TryCreate("SL-027", out _));
        Assert.True(RuleId.TryCreate("SL-028", out _));
        Assert.True(RuleId.TryCreate("SL-031", out _));
        Assert.True(RuleId.TryCreate("SL-032", out _));
        Assert.True(RuleId.TryCreate("SL-033", out _));
        Assert.True(RuleId.TryCreate("SL-034", out _));
        Assert.True(CaseId.TryCreate("D5-T0016", out _));
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(23, true)]
    [InlineData(24, false)]
    [InlineData(25, true)]
    [InlineData(26, true)]
    [InlineData(27, false)]
    [InlineData(28, true)]
    [InlineData(29, true)]
    [InlineData(30, true)]
    [InlineData(31, true)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(34, true)]
    public void RuleIdKnownDomainPreservesIntentionalGapsAndUpperBoundary(
        int number,
        bool expected)
    {
        if (expected)
        {
            Assert.Equal($"SL-{number:000}", RuleId.CreateKnown(number).Value);
            return;
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => RuleId.CreateKnown(number));
    }

    [Fact]
    public void ValidationProfilesAreAClosedUnion()
    {
        ValidationProfile profile = new ValidationProfile.StructuredJson();
        Assert.Equal("structured-json", profile.Match(
            structuredJson: static _ => "structured-json",
            structuredYaml: static _ => "structured-yaml",
            leanModule: static _ => "lean-module",
            opaqueText: static _ => "opaque-text"));
    }

    [Theory]
    [InlineData("D5/S0/Carrier/Ring", "D5/S0/Carrier/Ring.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Ring", "D5/S0/Carrier/Algebra/Ring.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Graded/Ring", "D5/S0/Carrier/Algebra/Graded/Ring.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Graded/Filtered/Ring", "D5/S0/Carrier/Algebra/Graded/Filtered/Ring.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Carrier/Ring", "D5/S0/Carrier/Algebra/Carrier/Ring.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Algebra", "D5/S0/Carrier/Algebra/Algebra.lean")]
    [InlineData("D5/S0/Carrier/Algebra/Graded/Ring.norm_mul", "D5/S0/Carrier/Algebra/Graded/Ring.lean")]
    [InlineData("D5/B/S0/Carrier/Algebra/Graded/Ring", "Blueprint/D5/S0/Carrier/Algebra/Graded/Ring.md")]
    [InlineData("D5/E/S0/Carrier/Algebra/Graded/Ring.result--json", "Evidence/D5/S0/Carrier/Algebra/Graded/Ring.result.json")]
    [InlineData("D5/S0/Carrier/Ring.norm_mul", "D5/S0/Carrier/Ring.lean")]
    [InlineData("D5/S1/Dynamics/TridiagonalSweeps/TokenDampedSweepContraction.Bα", "D5/S1/Dynamics/TridiagonalSweeps/TokenDampedSweepContraction.lean")]
    [InlineData("D5/S1/Dynamics/TridiagonalSweeps/TokenDampedSweepContraction.Mα", "D5/S1/Dynamics/TridiagonalSweeps/TokenDampedSweepContraction.lean")]
    [InlineData("D5/S0/Carrier/Ring.αmap_2", "D5/S0/Carrier/Ring.lean")]
    [InlineData("D5/B/S0/Carrier/Ring", "Blueprint/D5/S0/Carrier/Ring.md")]
    [InlineData("D5/E/S0/Carrier/Ring.result--json", "Evidence/D5/S0/Carrier/Ring.result.json")]
    [InlineData("D5/E/experiments/D5-X0001.spec--yaml", "Evidence/D5/experiments/D5-X0001.spec.yaml")]
    [InlineData("D5/C/2026-07-11/r168", "Chronicle/2026/07/11-r168.md")]
    [InlineData("D5/L/bellissard1992gap", "Library/notes/bellissard1992gap.md")]
    [InlineData("D5/L/Weil/sample2026paper", "Library/Weil/sample2026paper.md")]
    [InlineData("D5/P/D5-P001", PaperRecipePath)]
    [InlineData("D5/P/D5-P001--frozen", "Papers/frozen/D5-P001/manifest.sha256")]
    public void GidAndTargetAreCanonicalTwoWayMappings(string text, string path)
    {
        Assert.True(Gid.TryParse(text, out var gid));
        Assert.Equal(path, gid.Path.Value);

        var target = gid.ToTarget();
        var printed = Gid.FromTarget(target);

        Assert.Equal(gid, printed);
        Assert.Equal(target, printed.ToTarget());
        Assert.Equal(text, printed.Value);
    }

    [Fact]
    public void ThreeSegmentFormalGidRetainsItsExactBytes()
    {
        const string text = "D5/S0/Carrier/Probe";

        Assert.True(Gid.TryParse(text, out var gid));
        Assert.Equal(text, gid.Value);
        Assert.Equal("D5/S0/Carrier/Probe.lean", gid.Path.Value);
    }

    [Theory]
    [InlineData("D5/E/../Ring.result--json")]
    [InlineData("D5/E/./Ring.result--json")]
    [InlineData("D5/E/foo//Ring.result--json")]
    [InlineData("D5/E/S0/Carrier/Ring--json")]
    [InlineData("D5/B/S0/Carrier/Ring.declaration")]
    [InlineData("D5/L/NOTES/sample2026paper")]
    [InlineData("D5/L/Notes/sample2026paper")]
    [InlineData("D5/L/zeros/sample2026paper")]
    [InlineData("D5/L/Weil/sample2026paper/extra")]
    [InlineData("D8/S0/Carrier/Ring")]
    [InlineData("D5/S0/Carrier/Carrier/Ring")]
    [InlineData("D5/S0/Carrier/Algebra/Algebra/Ring")]
    [InlineData("D5/S0/Carrier/Algebra/Graded/Graded/Ring")]
    [InlineData("D5/S0/Carrier/algebra/Graded/Ring")]
    [InlineData("Dα/S0/Carrier/Ring.Bα")]
    [InlineData("D5/Sα/Carrier/Ring.Bα")]
    [InlineData("D5/S0/Cαrrier/Ring.Bα")]
    [InlineData("D5/S0/Carrier/Algebrα/Ring.Bα")]
    [InlineData("D5/S0/Carrier/Ringα.Bα")]
    [InlineData("D5/B/S0/Carrier/Ring.Bα")]
    [InlineData("D5/B/S0/Carrier/Ringα")]
    [InlineData("D5/E/S0/Carrier/Ring.Bα--json")]
    [InlineData("D5/E/S0/Carrier/Ring.result--α")]
    [InlineData("D5/E/values--json")]
    [InlineData("D5/E/values.result--json")]
    [InlineData("D5/E/kernels/Ring.Bα--json")]
    [InlineData("D5/E/experiments/D5-X0001.Bα--json")]
    [InlineData("D5/C/2026-07-11/rα")]
    [InlineData("D5/L/bibα")]
    [InlineData("D5/L/Weil/bibα")]
    [InlineData("D5/P/D5-P001--α")]
    [InlineData("D5/S0/Carrier/Ring.Bα--json")]
    [InlineData("D5/S0/Carrier/Ring.Bα.extra")]
    [InlineData("D5/S0/Carrier/Ring.Bα/extra")]
    [InlineData("D5/S0/Carrier/Ring..Bα")]
    [InlineData("D5/S0/Carrier/Ring.")]
    [InlineData("D5/S0/Carrier/Ring.2α")]
    [InlineData("D5/S0/Carrier/Ring.Bα-2")]
    [InlineData("D5/S0/Carrier/Ring.Bα'")]
    [InlineData("D5/S0/Carrier/Ring.Bα@")]
    [InlineData("D5/S0/Carrier/Ring.Bα#")]
    [InlineData("D5/S0/Carrier/Ring.Bα:")]
    [InlineData("D5/S0/Carrier/Ring.Bα ")]
    [InlineData("D5/S0/Carrier/Ring.Bα\n")]
    [InlineData("D5/S0/Carrier/Ring.Bα\u200b")]
    [InlineData("D5/S0/Carrier/Ring.Bα\u202e")]
    [InlineData("D5/S0/Carrier/Ring.Bα\u0301")]
    [InlineData("D5/S0/Carrier/Ring.Bα١")]
    [InlineData("D5/S0/Carrier/Ring.B😀")]
    [InlineData("D5/S0/Carrier/../Ring.Bα")]
    [InlineData("D5/S0/Carrier//Ring.Bα")]
    [InlineData("D5/S0/Carrier/Carrier/Ring.Bα")]
    public void GidRejectsUnsafeOrNoncanonicalNeighbors(string text)
    {
        Assert.False(Gid.TryParse(text, out _));
    }

    [Theory]
    [InlineData("D5/S0/Carrier/Algebra/Ring.lean", "D5/S0/Carrier/Algebra/Ring")]
    [InlineData("Evidence/D5/S0/Carrier/Algebra/Ring.result.json", "D5/E/S0/Carrier/Algebra/Ring.result--json")]
    public void RepositoryPathPolicyAdmitsFourCoordinateFormalScopeRoundTrips(string value, string expectedGid)
    {
        var path = RepoPath.CreateKnown(value);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.True(RepositoryPathPolicy.TryResolve(path, Policy(), out var gid));
        Assert.NotNull(gid);
        Assert.Equal(expectedGid, gid.Value);
        Assert.Equal(path, gid.Path);
    }

    [Fact]
    public void RepositoryPathPolicyAdmitsFourCoordinateBlueprintDefinitionSource()
    {
        var path = RepoPath.CreateKnown("Blueprint/D5/S0/Carrier/Algebra/Ring.scribe.cs");

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, Policy(), out _));
    }

    [Fact]
    public void RepositoryPathPolicyAcceptsFiveCoordinateFormalPathAsAddressShape()
    {
        var path = RepoPath.CreateKnown("D5/S0/Carrier/Algebra/Graded/Ring.lean");

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.True(RepositoryPathPolicy.TryResolve(path, Policy(), out _));
    }

    [Fact]
    public void RepositoryPathPolicyAcceptsFiveCoordinateEvidenceProjection()
    {
        var path = RepoPath.CreateKnown("Evidence/D5/S0/Carrier/Algebra/Graded/Ring.result.json");

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.True(RepositoryPathPolicy.TryResolve(path, Policy(), out _));
    }

    [Fact]
    public void RepositoryPathPolicyRejectsRepeatedAdjacentBucketAtAnyDepth()
    {
        var path = RepoPath.CreateKnown("D5/S0/Carrier/Algebra/Algebra/Ring.lean");

        var issue = Assert.IsType<RepositoryPathIssue>(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.Equal(
            "noncanonical formal artifact: formal address must be Sn/Domain[/SubDomain...]/Module or X_Zone/Module",
            issue.Message);
        Assert.False(RepositoryPathPolicy.TryResolve(path, Policy(), out _));
    }

    [Fact]
    public void RepositoryPathPolicyRejectsUncontrolledLibrarySplitBucket()
    {
        var path = RepoPath.CreateKnown("Library/Unknown/sample2026paper.md");

        Assert.NotNull(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, Policy(), out _));
    }

    [Fact]
    public void BlueprintDefinitionSourceIsContentButNotASecondSemanticTarget()
    {
        var path = RepoPath.CreateKnown(RawDefinitionSourcePath);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Fact]
    public void BlueprintDefinitionSourceStillObeysCanonicalAddressGrammar()
    {
        var path = RepoPath.CreateKnown("Blueprint/D5/S1/Digit/raw.scribe.cs");

        Assert.NotNull(RepositoryPathPolicy.Validate(path, Policy()));
    }

    [Theory]
    [InlineData("tools/TestSupport/StrataLint.ConfigurationTestSupport/TestFileMap.cs")]
    [InlineData("Golden/Projection/x.json")]
    [InlineData("Golden/Frozen/state/D5/S0/Carrier/Ring.lean.json")]
    public void CanonicalGoldenDataResidencesAreClosedWorldRegistered(string value)
    {
        var path = RepoPath.CreateKnown(value);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Theory]
    [InlineData("Golden/other.toml")]
    [InlineData("Golden/values-kernels.toml")]
    [InlineData("Golden/Other/x.json")]
    [InlineData("Golden/Projection/nested/x.json")]
    [InlineData("Golden/Projection/x.toml")]
    [InlineData("Golden/Projection/.json")]
    [InlineData("Golden/Projection/bad.name.json")]
    [InlineData("Golden/Projection/bad+name.json")]
    [InlineData("Golden/Projection/caf\u00e9.json")]
    [InlineData("Golden/Frozen/other/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.json")]
    [InlineData("Golden/Frozen/state/D5/S0/Carrier/Ring.json")]
    public void CanonicalGoldenDataResidencesRejectNoncanonicalNeighbors(string value)
    {
        var path = RepoPath.CreateKnown(value);

        var issue = Assert.IsType<RepositoryPathIssue>(
            RepositoryPathPolicy.Validate(path, Policy()));

        Assert.Equal("SL-000", issue.RuleId.Value);
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Fact]
    public void HarnessGateScriptIsClosedWorldRegisteredAndBootstrapProtected()
    {
        const string value = "tools/scripts/local-harness-gate.sh";
        var path = RepoPath.CreateKnown(value);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        var outcome = BootstrapGate.Evaluate(RawChangeSet.Create(new[] { value }));
        var verification = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(outcome);
        Assert.Contains(verification.ChangeSet.Paths, item => item == path);
    }

    [Fact]
    public void MakefileIsClosedWorldRegisteredAndBootstrapProtected()
    {
        const string value = "Makefile";
        var path = RepoPath.CreateKnown(value);

        Assert.Null(RepositoryPathPolicy.Validate(path, Policy()));
        var outcome = BootstrapGate.Evaluate(RawChangeSet.Create([value]));
        var verification = Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(outcome);
        Assert.Contains(verification.ChangeSet.Paths, item => item == path);
    }

    [Fact]
    public void FileMapPolicyIsRegisteredAndBootstrapProtected()
    {
        const string value = "Meta/FILEMAP.toml";
        var path = RepoPath.CreateKnown(value);
        var policy = Policy();

        Assert.Single(policy.Manifest.Match(path.Value));
        Assert.Null(RepositoryPathPolicy.Validate(path, policy));
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
        Assert.IsType<BootstrapOutcome.ProtectedSurfaceVerificationRequired>(
            BootstrapGate.Evaluate(RawChangeSet.Create([value])));
    }

    [Theory]
    [InlineData("Blueprint/D05/S0/Unknown/Ring.md", null)]
    [InlineData("Evidence/D8/S0/Unknown/Ring.result.json", null)]
    [InlineData("D5/S0/Unknown/Ring.lean", "path is outside the FILEMAP Evidence policy or controlled domain vocabulary")]
    [InlineData("Evidence/D5/S0/Unknown/raw.json", "noncanonical Evidence artifact: Evidence filename needs module.selector.kind")]
    [InlineData("Evidence/D5/S0/Unknown/raw.f.json", "noncanonical Evidence artifact: formal module must be CamelCase")]
    [InlineData("Blueprint/D5/S0/Unknown/raw.md", "noncanonical Blueprint artifact: formal address must be Sn/Domain[/SubDomain...]/Module or X_Zone/Module")]
    [InlineData(".github/workflows/ci-2-x.yml", null)]
    [InlineData(".github/workflows/ci-X.yml", "unknown GitHub control artifact")]
    public void SemanticPathsPreserveOriginalFailurePrecedence(string value, string? expected)
    {
        var policy = Policy();
        Assert.Single(policy.Manifest.Match(value));
        var issue = RepositoryPathPolicy.Validate(RepoPath.CreateKnown(value), policy);
        Assert.Equal(expected, issue?.Message);
        if (issue is not null) Assert.Equal(value, issue.Path);
    }

    [Theory]
    [InlineData("Library/notes/test.md", true, false)]
    [InlineData("Library/Carrier/test.md", true, false)]
    [InlineData("Library/Unknown/test.md", false, false)]
    [InlineData("D5/S0/Carrier/Ring.lean", true, true)]
    [InlineData("D5/S1/Carrier/Ring.lean", false, false)]
    [InlineData("D5/S0/Unknown/Ring.lean", false, false)]
    [InlineData("D5/X_Assumptions/Ring.lean", true, false)]
    [InlineData("Blueprint/D5/S1/Phase/Ring.md", true, true)]
    [InlineData("Blueprint/D5/S0/Phase/Ring.md", false, false)]
    [InlineData("Evidence/D5/S1/Phase/Ring.result.json", true, true)]
    [InlineData("Evidence/D5/S1/Carrier/Ring.result.json", false, false)]
    [InlineData("Evidence/D5/S0/Carrier/Ring.result.unknown", false, false)]
    [InlineData("Evidence/D5/S0/Carrier/Ring.unknown.json", false, false)]
    [InlineData("Evidence/D5/kernels/Ring.result.json", true, false)]
    [InlineData("Evidence/D5/kernels/Ring.result.csv", false, false)]
    [InlineData("Evidence/D5/X_Frontier/Ring.result.md", true, false)]
    [InlineData("Evidence/D5/X_Frontier/Ring.result.txt", false, false)]
    public void TargetPermissionsAndDomainAttributionAgree(string value, bool accepted, bool attributed)
    {
        var path = RepoPath.CreateKnown(value);
        var policy = Policy();
        var issue = RepositoryPathPolicy.Validate(path, policy);
        if (accepted) Assert.Null(issue);
        else
        {
            Assert.Equal("SL-015", issue?.RuleId.Value);
            Assert.Equal("path is outside the FILEMAP Evidence policy or controlled domain vocabulary", issue?.Message);
        }
        var sources = RepositoryPathPolicy.RegistrationSources(path, policy);
        Assert.Equal(accepted, sources.Contains("path-policy"));
        Assert.Equal(attributed, sources.Contains("domains"));
    }

    [Theory]
    [InlineData("Reg/Support/A.lean", true)]
    [InlineData("Reg/Catalogs/Family/A2.lean", true)]
    [InlineData("Reg/Support/A_B.lean", false)]
    [InlineData("Reg/Catalogs/Family/raw.lean", false)]
    [InlineData("Reg/D5/S0/Carrier/Ring.lean", true)]
    [InlineData("Reg/D5/S0/Carrier/Ring.name.lean", false)]
    [InlineData("Reg/D5/S1/Carrier/Ring.lean", false)]
    [InlineData("Reg/D5/S0/Unknown/Ring.lean", false)]
    [InlineData("Reg/D5/X_Assumptions/Ring.lean", true)]
    [InlineData("Reg/D5/X_Assumptions/raw.lean", false)]
    public void RegKeepsTheOuterDiagnosticAndHasNoIndependentIdentity(string value, bool admitted)
    {
        var path = RepoPath.CreateKnown(value);
        var policy = Policy();
        Assert.Single(policy.Manifest.Match(value));
        var issue = RepositoryPathPolicy.Validate(path, policy);
        if (admitted) Assert.Null(issue);
        else
        {
            Assert.Equal("SL-000", issue?.RuleId.Value);
            Assert.Equal("noncanonical Reg declaration artifact", issue?.Message);
            Assert.Equal(value, issue?.Path);
        }
        Assert.False(RepositoryPathPolicy.TryResolve(path, out _));
    }

    [Fact]
    public void RegSpecialOwnerStillRequiresFileMapCoverage()
    {
        var map = TestFileMap.Canonical.Replace("D5/**\"", "D5/S0/**\"", StringComparison.Ordinal);
        var policy = PolicyLoadAssert.Accepted(RepositoryPolicyLoader.Load(
            Encoding.UTF8.GetBytes(map), Encoding.UTF8.GetBytes(TestFileMap.Domains))).Policy;
        var path = RepoPath.CreateKnown("Reg/D5/X_Assumptions/Ring.lean");
        Assert.Single(policy.Manifest.Match(path.Value));
        Assert.Empty(policy.Manifest.Match("D5/X_Assumptions/Ring.lean"));
        Assert.Equal("noncanonical Reg declaration artifact", RepositoryPathPolicy.Validate(path, policy)?.Message);
    }

    private static ValidatedPolicy Policy() =>
        PolicyLoadAssert.Accepted(
            RepositoryPolicyLoader.Load(
                Encoding.UTF8.GetBytes(TestFileMap.Canonical),
                Encoding.UTF8.GetBytes(TestFileMap.Domains))).Policy;
}
