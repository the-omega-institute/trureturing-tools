using System.Text.Json.Nodes;
using StrataLint.Cli;
using StrataLint.Engine;
using StrataLint.EngineeringScope;
using StrataLint.Runtime;

namespace StrataLint.Tests;

public sealed class RegManifestAgreementTests
{
    [Fact]
    public void ReleasedInspectorInputsRequireACompleteVersionedBinding()
    {
        var files = FilesWithOmega(out _);
        files[ReleasedInspectorManifests.Profile] = "[vars]";
        Assert.DoesNotContain(Current(files), finding => finding.Path == ReleasedInspectorManifests.Profile);

        var workspace = RegManifestAgreement.Inspector;
        files.Remove(workspace + "/lake-manifest.json");
        Assert.DoesNotContain(Current(files), finding => finding.Path == ReleasedInspectorManifests.Profile);
        Assert.Contains(Current(files), finding => finding.Path == workspace + "/lake-manifest.json");

        files.Remove(RegManifestAgreement.InspectorLakefile(workspace));
        Assert.Contains(Current(files), finding => finding.Path == ReleasedInspectorManifests.Profile);
        files[ToolsRelease.PinPath] = "{}";
        Assert.DoesNotContain(Current(files), finding => finding.Path == ReleasedInspectorManifests.Profile);
        Assert.Contains(Current(files), finding => finding.Path == workspace + "/lake-manifest.json");
    }

    [Fact]
    public void MissingBothPackageFilesBlocksCurrentSl015()
    {
        var files = Files();
        files.Remove(RegManifestAgreement.LakefilePath);
        files.Remove(RegManifestAgreement.ManifestPath);
        Assert.Contains(Current(files), finding =>
            finding.Message.Contains("REG-MANIFEST-MISSING", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingBothPackageFilesBlocksWorktreePins()
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        files.Remove(RegManifestAgreement.LakefilePath);
        files.Remove(RegManifestAgreement.ManifestPath);
        Write(repository.Path, files);
        Assert.Null(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Contains("REG-MANIFEST-MISSING", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("lake-manifest.json")]
    [InlineData("Reg/lake-manifest.json")]
    public void InvalidUtf8ManifestReturnsControlledUnreadablePinFailure(string manifestPath)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        Write(repository.Path, files);
        AppendInvalidUtf8(repository.Path, manifestPath);

        Assert.Null(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Contains("pin files are unreadable", reason, StringComparison.Ordinal);
        Assert.Contains("Unable to translate bytes", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingBothPackageFilesStopsCacheEntryBeforeMaterialization(bool writer)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        files.Remove(RegManifestAgreement.LakefilePath);
        files.Remove(RegManifestAgreement.ManifestPath);
        Write(repository.Path, files);
        var runner = new RecordingWorktreeProcessRunner();
        var cloner = new RecordingDirectoryCloner();
        var result = writer
            ? LeanCacheEnsureCommand.RunWithWriter(repository.Path, ["--", "unreachable-producer"], runner, cloner)
            : LeanCacheEnsureCommand.Run(repository.Path, [], runner, cloner);
        Assert.False(result.Success);
        Assert.Contains("REG-MANIFEST-MISSING", result.Output + result.Error, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
        Assert.Empty(cloner.Invocations);
        Assert.False(Directory.Exists(Path.Combine(repository.Path, ".lake")));
    }

    [Theory]
    [InlineData(false, "lake-manifest.json")]
    [InlineData(false, "Reg/lake-manifest.json")]
    [InlineData(true, "lake-manifest.json")]
    [InlineData(true, "Reg/lake-manifest.json")]
    public void InvalidUtf8ManifestStopsCacheEntryBeforeMaterialization(bool writer, string manifestPath)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        Write(repository.Path, files);
        AppendInvalidUtf8(repository.Path, manifestPath);
        var runner = new RecordingWorktreeProcessRunner();
        var cloner = new RecordingDirectoryCloner();
        var result = writer
            ? LeanCacheEnsureCommand.RunWithWriter(repository.Path, ["--", "unreachable-producer"], runner, cloner)
            : LeanCacheEnsureCommand.Run(repository.Path, [], runner, cloner);

        Assert.False(result.Success);
        Assert.Contains("pin files are unreadable", result.Output + result.Error, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
        Assert.Empty(cloner.Invocations);
        Assert.False(Directory.Exists(Path.Combine(repository.Path, ".lake")));
    }

    [Theory]
    [InlineData("notes/unrelated.txt")]
    [InlineData("Reg/lake-manifest.json")]
    [InlineData("tools/StrataLint.Engine/Rules/RepositoryRules.RegManifest.cs")]
    [BaseFactScopeProbe(15, typeof(RepositoryRules), nameof(RepositoryRules.DeclarationManifestAgreement))]
    public void Sl015DeclarationManifestAgreementChecksCurrentPinsAcrossDeltaScopes(string changedPath)
    {
        var valid = Files();
        var manifest = JsonNode.Parse(valid[RegManifestAgreement.ManifestPath])!;
        manifest["packages"]![2]!["rev"] = new string('b', 40);
        var invalid = manifest.ToJsonString();
        var fixture = new RuleFixture();
        foreach (var (path, text) in valid)
        {
            fixture.Files[path] = text;
            fixture.Baseline[path] = text;
        }
        fixture.Files[RegManifestAgreement.ManifestPath] = invalid;
        if (changedPath != RegManifestAgreement.ManifestPath)
            fixture.Baseline[RegManifestAgreement.ManifestPath] = invalid;
        var changes = RawChangeSet.Create([changedPath]);
        var findings = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(15), fixture.Build(changes)).Diagnostics;
        Assert.Contains(findings, finding => finding.Message.Contains("REG-MANIFEST-GIT-AGREEMENT", StringComparison.Ordinal));

        // A repaired current manifest is accepted even when the baseline disagrees.
        fixture.Baseline[RegManifestAgreement.ManifestPath] = invalid;
        fixture.Files[RegManifestAgreement.ManifestPath] = valid[RegManifestAgreement.ManifestPath];
        var repaired = RuleCatalog.Default.EvaluateSingle(RuleId.CreateKnown(15), fixture.Build(changes)).Diagnostics;
        Assert.DoesNotContain(repaired, finding => finding.Message.Contains("REG-MANIFEST-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("rev", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("missing", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("extra", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("duplicate", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("url", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("inputRev", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("subDir", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("configFile", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("manifestFile", "REG-MANIFEST-GIT-AGREEMENT")]
    [InlineData("packagesDir", "REG-MANIFEST-PACKAGES-DIR")]
    [InlineData("fourth-path", "REG-MANIFEST-PATH-AGREEMENT")]
    [InlineData("path-dir", "REG-MANIFEST-PATH-AGREEMENT")]
    [InlineData("inherited", "REG-MANIFEST-INHERITED")]
    [InlineData("absent", "REG-MANIFEST-MISSING")]
    [InlineData("malformed", "REG-MANIFEST-INVALID")]
    public void DivergentManifestBlocksPinsAndCurrentPredicate(string mutation, string diagnostic)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        var manifest = JsonNode.Parse(files["Reg/lake-manifest.json"])!;
        var packages = manifest["packages"]!.AsArray();
        var git = packages[2]!;
        switch (mutation)
        {
            case "missing": packages.RemoveAt(2); break;
            case "extra":
                var extra = git.DeepClone(); extra["name"] = "extra"; packages.Add(extra); break;
            case "duplicate": packages.Add(git.DeepClone()); break;
            case "packagesDir": manifest["packagesDir"] = ".lake/packages"; break;
            case "fourth-path":
                var path = packages[0]!.DeepClone(); path["name"] = "fourth"; packages.Add(path); break;
            case "path-dir": packages[0]!["dir"] = "../elsewhere"; break;
            case "inherited": git["inherited"] = false; break;
            case "absent": case "malformed": break;
            default: git[mutation] = mutation == "rev" ? new string('b', 40) : "different"; break;
        }
        files["Reg/lake-manifest.json"] = manifest.ToJsonString();
        if (mutation == "absent") files.Remove("Reg/lake-manifest.json");
        if (mutation == "malformed") files["Reg/lake-manifest.json"] = "{";
        Write(repository.Path, files);

        Assert.Null(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Contains(diagnostic, reason, StringComparison.Ordinal);
        Assert.Contains(Current(files), finding => finding.Message.Contains(diagnostic, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualGitMultisetsPassRegardlessOfOrder(bool reverse)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        if (reverse)
        {
            var manifest = JsonNode.Parse(files["Reg/lake-manifest.json"])!;
            manifest["packages"] = new JsonArray(manifest["packages"]!.AsArray()
                .Reverse().Select(item => item!.DeepClone()).ToArray());
            files["Reg/lake-manifest.json"] = manifest.ToJsonString();
        }
        Write(repository.Path, files);
        Assert.NotNull(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Null(reason);
        Assert.Empty(Current(files));
    }

    [Theory]
    [InlineData("inputRev")]
    [InlineData("manifestFile")]
    [InlineData("subDir")]
    public void MatchingNullableLakeGitFieldsPass(string field)
    {
        using var repository = new TemporaryDirectory();
        var files = Files();
        foreach (var name in new[] { "lake-manifest.json", "Reg/lake-manifest.json", RegManifestAgreement.HostManifestPath })
        {
            var manifest = JsonNode.Parse(files[name])!;
            var git = manifest["packages"]!.AsArray().Single(item => item!["type"]!.GetValue<string>() == "git")!;
            git[field] = null;
            files[name] = manifest.ToJsonString();
        }
        Write(repository.Path, files);
        Assert.NotNull(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Null(reason);
        Assert.Empty(Current(files));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("pin")]
    [InlineData("owner")]
    [InlineData("path")]
    public void DownstreamManifestRejectsMissingPinsAndIncorrectPackageOwnership(string mutation)
    {
        var files = Files();
        var manifest = JsonNode.Parse(files[RegManifestAgreement.HostManifestPath])!;
        var packages = manifest["packages"]!.AsArray();
        if (mutation == "pin")
            packages.Single(row => row!["type"]!.GetValue<string>() == "git")!["rev"] = new string('b', 40);
        if (mutation == "owner") packages[0]!["inherited"] = true;
        if (mutation == "path") packages[0]!["dir"] = "../other";
        files[RegManifestAgreement.HostManifestPath] = manifest.ToJsonString();
        if (mutation == "missing") files.Remove(RegManifestAgreement.HostManifestPath);
        Assert.Contains(Current(files), finding => finding.Path == RegManifestAgreement.HostManifestPath);
        using var repository = new TemporaryDirectory();
        Write(repository.Path, files);
        Assert.Null(LeanPinSet.TryReadWorktree(repository.Path, out var reason));
        Assert.Contains("REG-MANIFEST-", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inherited", true)]
    [InlineData("absent", true)]
    [InlineData("direct", false)]
    [InlineData("wrong-dir", false)]
    [InlineData("own-name", true)]
    [InlineData("duplicate", false)]
    public void RootPathPackagesAreInheritedRegEntries(string mutation, bool accepted)
    {
        var files = Files();
        var root = JsonNode.Parse(files["lake-manifest.json"])!;
        // A root path package that Reg requires itself keeps Reg's own entry.
        var rootName = mutation == "own-name" ? "leanInspectorInterface" : "rootTool";
        root["packages"]!.AsArray().Add(JsonNode.Parse($$"""
            {"type":"path","scope":"","name":"{{rootName}}","dir":"tools/root-tool",
             "configFile":"lakefile.toml","manifestFile":"lake-manifest.json","inherited":false}
            """));
        files["lake-manifest.json"] = root.ToJsonString();
        var reg = JsonNode.Parse(files[RegManifestAgreement.ManifestPath])!;
        if (mutation is not ("absent" or "own-name"))
            reg["packages"]!.AsArray().Add(JsonNode.Parse($$"""
                {"type":"path","scope":"","name":"rootTool",
                 "dir":"{{(mutation == "wrong-dir" ? "tools/root-tool" : "../tools/root-tool")}}",
                 "configFile":"lakefile.toml","manifestFile":"lake-manifest.json",
                 "inherited":{{(mutation == "direct" ? "false" : "true")}}}
                """));
        if (mutation == "duplicate")
            reg["packages"]!.AsArray().Add(JsonNode.Parse("""
                {"type":"path","scope":"","name":"rootTool","dir":"../tools/root-tool",
                 "configFile":"lakefile.toml","manifestFile":"lake-manifest.json","inherited":true}
                """));
        files[RegManifestAgreement.ManifestPath] = reg.ToJsonString();
        var reason = RegManifestAgreement.Validate(files["lake-manifest.json"],
            files[RegManifestAgreement.ManifestPath], hasLakefile: true);
        if (accepted) Assert.Null(reason);
        else Assert.Equal("REG-MANIFEST-PATH-AGREEMENT: path requires differ from package ownership", reason);
    }

    [Fact]
    public void RootAndRegCanAdvanceOmegaWithoutChangingShippedInspectorManifests()
    {
        using var repository = new TemporaryDirectory();
        var files = FilesWithOmega(out var omega);
        Assert.Empty(Current(files));
        Write(repository.Path, files);
        Assert.NotNull(LeanPinSet.TryReadWorktree(repository.Path, out _));

        omega["rev"] = new string('c', 40);
        omega["inputRev"] = "v1.2.0";
        SetOmegaPins(files, omega);
        Assert.Empty(Current(files));
        Write(repository.Path, files);
        Assert.NotNull(LeanPinSet.TryReadWorktree(repository.Path, out _));
    }

    [Fact]
    public void RegMustStillMatchTheRootOmegaPin()
    {
        var files = FilesWithOmega(out _);
        var reg = JsonNode.Parse(files[RegManifestAgreement.ManifestPath])!;
        reg["packages"]!.AsArray().Last()!["rev"] = new string('c', 40);
        files[RegManifestAgreement.ManifestPath] = reg.ToJsonString();
        Assert.Contains(Current(files), finding => finding.Path == RegManifestAgreement.ManifestPath
            && finding.Message.Contains("REG-MANIFEST-GIT-AGREEMENT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RegManifestAgreement.RegInspector)]
    [InlineData(RegManifestAgreement.Inspector)]
    [InlineData(RegManifestAgreement.InspectorInterface)]
    public void ShippedManifestCannotLockOmega(string workspace)
    {
        var files = FilesWithOmega(out var omega);
        var path = workspace + "/lake-manifest.json";
        var manifest = JsonNode.Parse(files[path])!;
        manifest["packages"]!.AsArray().Add(omega.DeepClone());
        files[path] = manifest.ToJsonString();
        Assert.Contains(Current(files), finding => finding.Path == path
            && finding.Message.Contains("REG-MANIFEST-GIT-AGREEMENT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("accepted", null)]
    [InlineData("prebuilt", null)]
    [InlineData("missing-override", "Missing")]
    [InlineData("stale-override", "expected a single Git entry")]
    [InlineData("other-override", "expected a single Git entry")]
    [InlineData("path-override", "expected a single Git entry")]
    [InlineData("missing-source", null)]
    [InlineData("wrong-head", null)]
    [InlineData("prebuilt-missing", "Missing pinned Git dependency")]
    [InlineData("dirty-old", "could not be verified clean")]
    [InlineData("unmanaged", "not a Git checkout")]
    [InlineData("failed-resolver", "fixture transport failed")]
    [InlineData("missing-after", "Missing pinned Git dependency")]
    [InlineData("unreadable-head", "Could not read the Git revision")]
    [InlineData("status-failed", "could not be verified clean")]
    [InlineData("still-wrong", "is not checked out at")]
    [InlineData("dirty-after", "could not be verified clean")]
    [InlineData("dirty", "could not be verified clean")]
    public void WriterBindsInspectorOverridesAndMaterializedSource(string mutation, string? expectedError)
    {
        using var repository = new TemporaryDirectory();
        var files = FilesWithOmega(out var omega);
        foreach (var workspace in RegManifestAgreement.InspectorWorkspaces)
        {
            var overridePath = workspace + "/" + RegManifestAgreement.OverridePath;
            var packages = new JsonArray(omega.DeepClone());
            packages[0]!["inherited"] = true;
            if (workspace == RegManifestAgreement.InspectorInterface)
            {
                if (mutation == "missing-override") continue;
                if (mutation == "stale-override")
                    packages[0]!["inputRev"] = "v1.0.0";
                if (mutation == "path-override")
                {
                    packages[0]!["type"] = "path";
                    packages[0]!["dir"] = "../../.lake/packages/omegamath";
                }
                if (mutation == "other-override")
                {
                    var root = JsonNode.Parse(files["lake-manifest.json"])!;
                    packages.Add(root["packages"]![0]!.DeepClone());
                }
            }
            files[overridePath] = new JsonObject { ["schemaVersion"] = "1.3.0", ["packages"] = packages }.ToJsonString();
        }
        Write(repository.Path, files);
        var checkout = Path.Combine(repository.Path, ".lake", "packages", "omegamath");
        if (mutation == "unmanaged") Directory.CreateDirectory(checkout);
        else if (mutation is not ("missing-source" or "prebuilt-missing" or "failed-resolver" or "missing-after" or "dirty-after"))
            Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        var runner = new OmegaProcessRunner(repository.Path, checkout, omega["rev"]!.GetValue<string>(), mutation);

        string[] command = ["--", "lake", "-d", RegManifestAgreement.InspectorInterface, "build", "LeanInformationAuditInterface"];
        if (mutation.StartsWith("prebuilt", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.Combine(repository.Path, ".lake", "packages", "mathlib", ".git"));
            command = ["--prebuilt", .. command];
        }
        var result = LeanCacheEnsureCommand.RunWithWriter(repository.Path, command, runner, new RecordingDirectoryCloner());

        if (expectedError is null)
        {
            Assert.True(result.Success, result.Error);
            string[] expected = mutation switch
            {
                "prebuilt" => ["head", "status", "mathlib-head", "build"],
                "missing-source" => ["resolve", "head", "status", "build"],
                "wrong-head" => ["head", "status", "resolve", "head", "status", "build"],
                _ => ["head", "status", "build"],
            };
            Assert.Equal(expected, runner.Calls);
        }
        else
        {
            Assert.False(result.Success);
            Assert.Contains(expectedError, result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("build", runner.Calls);
            if (mutation is not ("failed-resolver" or "missing-after" or "still-wrong" or "dirty-after"))
                Assert.DoesNotContain("resolve", runner.Calls);
        }
    }

    private sealed class OmegaProcessRunner(string root, string checkout, string revision, string mutation)
        : IWorktreeProcessRunner
    {
        internal List<string> Calls { get; } = [];

        public ProcessOutput Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout)
        {
            if (fileName == "lake")
            {
                Assert.Equal(root, workingDirectory);
                if (arguments.SequenceEqual(["env", "lean", "--version"]))
                {
                    Assert.DoesNotContain("resolve", Calls);
                    Calls.Add("resolve");
                    if (mutation == "failed-resolver")
                        return new ProcessOutput(1, [], "fixture transport failed"u8.ToArray());
                    if (mutation != "missing-after") Directory.CreateDirectory(Path.Combine(checkout, ".git"));
                    return new ProcessOutput(0, [], []);
                }
                Assert.Equal(["-d", RegManifestAgreement.InspectorInterface, "build", "LeanInformationAuditInterface"],
                    arguments);
                Calls.Add("build");
                return new ProcessOutput(0, [], []);
            }
            Assert.Equal("git", fileName);
            if (mutation == "prebuilt" && workingDirectory == Path.Combine(root, ".lake", "packages", "mathlib"))
            {
                Assert.Equal(["rev-parse", "--verify", "HEAD"], arguments);
                Calls.Add("mathlib-head");
                return new ProcessOutput(0, System.Text.Encoding.UTF8.GetBytes(new string('a', 40) + "\n"), []);
            }
            Assert.Equal(checkout, workingDirectory);
            if (arguments.SequenceEqual(["rev-parse", "--verify", "HEAD"]))
            {
                Calls.Add("head");
                if (mutation == "unreadable-head") return new ProcessOutput(1, [], []);
                var wrong = mutation == "still-wrong" || ((mutation is "wrong-head" or "dirty-old") && !Calls.Contains("resolve"));
                var head = wrong ? new string('c', 40) : revision;
                return new ProcessOutput(0, System.Text.Encoding.UTF8.GetBytes(head + "\n"), []);
            }
            Assert.Equal(["--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=normal"], arguments);
            Calls.Add("status");
            if (mutation == "status-failed") return new ProcessOutput(1, [], []);
            return new ProcessOutput(0, mutation is "dirty" or "dirty-old" or "dirty-after" ? " M lakefile.toml\n"u8.ToArray() : [], []);
        }
    }

    private static Dictionary<string, string> FilesWithOmega(out JsonNode omega)
    {
        var files = Files();
        var downstream = JsonNode.Parse(files[RegManifestAgreement.HostManifestPath])!;
        foreach (var workspace in new[] { RegManifestAgreement.Inspector, RegManifestAgreement.InspectorInterface })
        {
            var manifest = downstream.DeepClone();
            var packages = manifest["packages"]!.AsArray();
            packages.RemoveAt(4); // leanInspector
            packages.RemoveAt(0); // reg
            packages[0]!["inherited"] = false; // trureturing
            if (workspace == RegManifestAgreement.InspectorInterface)
                packages.RemoveAt(1); // leanInspectorInterface
            else
                packages[1]!["inherited"] = false;
            files[workspace + "/lake-manifest.json"] = manifest.ToJsonString();
            files[RegManifestAgreement.InspectorLakefile(workspace)] = "";
        }
        omega = JsonNode.Parse("""
            {"type":"git","scope":"the-omega-institute","name":"omegamath","url":"https://example.test/omegamath",
             "rev":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","inputRev":"v1.1.0",
             "subDir":null,"configFile":"lakefile.toml","manifestFile":"lake-manifest.json","inherited":false}
            """)!;
        SetOmegaPins(files, omega);
        return files;
    }

    private static void SetOmegaPins(Dictionary<string, string> files, JsonNode omega)
    {
        foreach (var path in new[] { "lake-manifest.json", RegManifestAgreement.ManifestPath })
        {
            var manifest = JsonNode.Parse(files[path])!;
            var packages = manifest["packages"]!.AsArray();
            var previous = packages.FirstOrDefault(item => item!["name"]!.GetValue<string>() == "omegamath");
            if (previous is not null) packages.Remove(previous);
            var entry = omega.DeepClone();
            entry["inherited"] = path != "lake-manifest.json";
            packages.Add(entry);
            if (path == "lake-manifest.json") manifest["packagesDir"] = ".lake/packages";
            files[path] = manifest.ToJsonString();
        }
    }

    private static Dictionary<string, string> Files()
    {
        var git = JsonNode.Parse("""
            {"type":"git","name":"mathlib","url":"https://example.test/mathlib",
             "rev":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","inputRev":"v4.33.0",
             "subDir":null,"configFile":"lakefile.lean","manifestFile":"lake-manifest.json","inherited":true}
            """)!;
        var rootManifest = new JsonObject { ["packages"] = new JsonArray(git) }.ToJsonString();
        var files = new Dictionary<string, string>(StrataLint.TestSupport.RegPackageFixture.Files(rootManifest))
        {
            ["lean-toolchain"] = "leanprover/lean4:v4.33.0\n",
            ["lake-manifest.json"] = rootManifest,
        };
        return files;
    }

    private static void Write(string root, Dictionary<string, string> files)
    {
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
    }

    private static void AppendInvalidUtf8(string root, string path)
    {
        var full = Path.Combine(root, path);
        var bytes = File.ReadAllBytes(full);
        Array.Resize(ref bytes, bytes.Length + 1);
        bytes[^1] = 0xff;
        File.WriteAllBytes(full, bytes);
    }

    private static IEnumerable<Diagnostic> Current(Dictionary<string, string> files)
    {
        var policy = PolicyLoadAssert.Accepted(RepositoryPolicyLoader.Load(
            System.Text.Encoding.UTF8.GetBytes(TestFileMap.Canonical),
            System.Text.Encoding.UTF8.GetBytes(TestFileMap.Domains))).Policy;
        var snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(
            RawRepositorySnapshot.Create(files.Select(item => RawRepositoryEntry.FromText(item.Key, item.Value))))).Snapshot;
        return RuleCatalog.Default.EvaluateCurrentSingle(RuleId.CreateKnown(15),
            CurrentRuleContext.CreateWithoutLean(snapshot, policy, null, CurrentRuleSelection.Create(
                RuleCatalog.Default.CurrentPredicateIds.Select(id => id.Value).ToArray(), ["SL-015"]))).Diagnostics
            .Where(item => item.Message.Contains("REG-MANIFEST-", StringComparison.Ordinal));
    }
}
