using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StrataLint.Cli;
using StrataLint.Engine;
using Trureturing.Truth;
using static StrataLint.TestSupport.FrozenLedgerTestData;

namespace StrataLint.Tests;

[CollectionDefinition("Frozen measurement environment", DisableParallelization = true)]
public sealed class FrozenMeasurementEnvironmentCollection;

[Collection("Frozen measurement environment")]
public sealed class LedgerAlignWriterTests
{
    [Theory]
    [InlineData(false, "missing projected frozen module")]
    [InlineData(true, "unexpected or duplicate frozen module")]
    public void ProjectionMustCoverEverySelectedModuleOnce(bool duplicate, string diagnostic)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new AlignFixture(Module("A"), Module("B"));
        using var temporary = new TemporaryDirectory();
        var verifier = Path.Combine(temporary.Path, "projection verifier");
        var item = new { path = PathFor("A"), state = "Closed", statement_id = Sha256("valid"), declarations = Array.Empty<string>() };
        var response = JsonSerializer.Serialize(duplicate ? new[] { item, item } : new[] { item });
        File.WriteAllText(verifier, "#!/bin/sh\ncat >/dev/null\nif [ \"$1\" = project-frozen ]; then printf '%s' '"
            + response + "'\nelif [ \"$1\" = read-scoped-report ]; then printf 'accepted 2\\naccepted 2\\n'; cat \"$2\"\nelse printf 'accepted 2\\n'\nfi\n");
        File.SetUnixFileMode(verifier, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        const string variable = "TRURETURING_DEPOSIT_MEASUREMENTS";
        var saved = Environment.GetEnvironmentVariable(variable);
        var before = fixture.Image();
        try
        {
            Environment.SetEnvironmentVariable(variable, verifier);
            var result = fixture.Align("--add", PathFor("A"), "--add", PathFor("B"));
            Assert.False(result.Success);
            Assert.Contains(diagnostic, result.Error, StringComparison.Ordinal);
            Assert.Equal(before, fixture.Image());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }

    [Fact]
    public void IssuedClosureRequiresACompleteReceiptBeforeWrite()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new AlignFixture(Module("A"));
        using var temporary = new TemporaryDirectory();
        var verifier = Path.Combine(temporary.Path, "closure verifier");
        File.WriteAllText(verifier, "#!/bin/sh\ncat >/dev/null\nif [ \"$1\" = read-scoped-report ]; then printf 'accepted 1\\naccepted 1\\n'; cat \"$2\"; fi\n");
        File.SetUnixFileMode(verifier, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        const string variable = "TRURETURING_DEPOSIT_MEASUREMENTS";
        var saved = Environment.GetEnvironmentVariable(variable);
        var before = fixture.Image();
        try
        {
            Environment.SetEnvironmentVariable(variable, verifier);
            var result = fixture.Align("--add", PathFor("A"));
            Assert.False(result.Success);
            Assert.Contains("incomplete Golden scoped closure verification", result.Error, StringComparison.Ordinal);
            Assert.Equal(before, fixture.Image());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }

    [Theory]
    [InlineData("report", "")]
    [InlineData("report", "accepted 1\\n")]
    [InlineData("material", "")]
    [InlineData("material", "accepted 1\\n")]
    public void IssuedVerifierMustAcknowledgeEveryModuleAndDeclaration(string stage, string reply)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new AlignFixture(Module("A"), Module("B"));
        using var temporary = new TemporaryDirectory();
        var verifier = Path.Combine(temporary.Path, "material verifier");
        var report = stage == "report" ? reply : "accepted 2\\n";
        var materials = report.Length == 0 ? "" : stage == "material" ? reply : "accepted 2\\n";
        File.WriteAllText(verifier, $"#!/bin/sh\ncat >/dev/null\nprintf '{report}{materials}'\ncat \"$2\"\n");
        File.SetUnixFileMode(verifier, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        const string variable = "TRURETURING_DEPOSIT_MEASUREMENTS";
        var saved = Environment.GetEnvironmentVariable(variable);
        var before = fixture.Image();
        try
        {
            Environment.SetEnvironmentVariable(variable, verifier);
            var result = fixture.Align("--add", PathFor("A"), "--add", PathFor("B"));
            Assert.False(result.Success);
            var check = stage == "report" ? "scoped report" : "material";
            Assert.Contains($"incomplete Golden {check} verification", result.Error, StringComparison.Ordinal);
            Assert.Equal(before, fixture.Image());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }

    [Fact]
    public void StatementMaterialCanSplitSupplementaryScalarsAcrossBuffers()
    {
        var text = new string('a', 65535) + "\U0001D538\u03B1\\\"\r\n\u0001\u00A0\u2028\uE000";
        using var fixture = new AlignFixture(Module("A") with { StatementMaterial = text });
        var result = fixture.Align("--add", PathFor("A"));
        Assert.True(result.Success, result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("accepted\\n")]
    public void IssuedVerifierMustAcknowledgeEveryModule(string reply)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new AlignFixture(Module("A"), Module("B"));
        using var temporary = new TemporaryDirectory();
        var verifier = Path.Combine(temporary.Path, "report verifier");
        File.WriteAllText(verifier, $"#!/bin/sh\ncat >/dev/null\nprintf '{reply}'\n");
        File.SetUnixFileMode(verifier, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        const string variable = "TRURETURING_DEPOSIT_IDENTITIES";
        var saved = Environment.GetEnvironmentVariable(variable);
        var before = fixture.Image();
        try
        {
            Environment.SetEnvironmentVariable(variable, verifier);
            var result = fixture.Align("--add", PathFor("A"), "--add", PathFor("B"));
            Assert.False(result.Success);
            Assert.Contains("incomplete Golden report verification", result.Error, StringComparison.Ordinal);
            Assert.Equal(before, fixture.Image());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedPlanReportsOnlyValidatedMathlibOnlyExceptions(bool mathlibOnly)
    {
        var baseline = Module("A");
        using var first = new AlignFixture(baseline);
        Assert.True(first.AlignWithMeasurement(["--add", PathFor("A")]).Success);
        using var fixture = new AlignFixture(baseline with { StatementMaterial = "True = True" });
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.StateFile("A"))!);
        File.Copy(first.StateFile("A"), fixture.StateFile("A"));
        var before = fixture.Image();
        var plan = fixture.AlignWithMeasurement(["--prepare-repin", "--selector", PathFor("A")], response =>
        {
            var module = response[0]!;
            module["strictEligible"] = false;
            if (mathlibOnly) module["mathlibOnly"] = new JsonArray(module["module"]!.GetValue<string>());
            module["declarations"]![0]!.AsObject().Remove("strict_omega");
        });
        Assert.True(plan.Success, plan.Error);
        Assert.Equal(before, fixture.Image());
        using var json = JsonDocument.Parse(plan.Output);
        var entry = json.RootElement[0];
        Assert.Equal(mathlibOnly, entry.GetProperty("mathlib_only").GetBoolean());
        Assert.Contains("strict_omega", entry.GetProperty("previous").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("strict_omega", entry.GetProperty("candidate").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PreparedRepinChecksTheDeclaredInterfaceOnAnUnbundledHost()
    {
        using var fixture = new AlignFixture(Module("A"));
        fixture.Install(BuildCatalog(Module("A")));
        var before = fixture.Image();
        const string variable = "TRURETURING_FROZEN_INTERFACE_INVENTORY";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "relative-inventory");
            var plan = fixture.Align("--prepare-repin", "--selector", PathFor("A"));
            Assert.False(plan.Success);
            Assert.Contains("frozen interface inventory requires an absolute executable path",
                plan.Error, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
        Assert.Equal(before, fixture.Image());
    }

    [Fact]
    public void PreparedRepinIsReadOnlyAndMatchesTheCompleteWriteSet()
    {
        var original = Module("A");
        var other = Module("B");
        using var fixture = new AlignFixture(original with { StatementMaterial = "True = True" }, other);
        fixture.Install(BuildCatalog(original, other));
        var before = fixture.Image();
        string[] selectors = ["--selector", PathFor("B"), "--selector", PathFor("A")];
        var plan = fixture.Align(["--prepare-repin", .. selectors]);
        Assert.True(plan.Success, plan.Error);
        Assert.Equal(before, fixture.Image());
        using var json = JsonDocument.Parse(plan.Output);
        var entries = json.RootElement.EnumerateArray().ToArray();
        Assert.All(entries, entry => Assert.False(entry.GetProperty("mathlib_only").GetBoolean()));
        string[] names = ["A", "B"];
        Assert.Equal(names.Select(PathFor), entries.Select(item => item.GetProperty("module").GetString()));
        foreach (var (entry, name) in entries.Zip(names))
            Assert.Equal(File.ReadAllText(fixture.StateFile(name)), entry.GetProperty("previous").GetString());
        var applied = fixture.Align(selectors);
        Assert.True(applied.Success, applied.Error);
        foreach (var (entry, name) in entries.Zip(names))
            Assert.Equal(File.ReadAllText(fixture.StateFile(name)), entry.GetProperty("candidate").GetString());
    }

    [Fact]
    public void PreparedRepinRequiresRegisteredSelectorsOnly()
    {
        using var fixture = new AlignFixture(Module("A"), Module("B"));
        fixture.Install(BuildCatalog(Module("A")));
        var before = fixture.Image();
        foreach (var option in new[] { "--add", "--retire-registration", "--selector" })
            Assert.False(fixture.Align("--prepare-repin", "--selector", PathFor("A"), option, PathFor("B")).Success);
        Assert.False(fixture.Align("--prepare-repin", "--refresh-annotations", "--selector", PathFor("A")).Success);
        Assert.Equal(before, fixture.Image());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingExplicitModuleSelectionIsRejectedWithoutReadsOrWrites(bool hasFrozenMembers)
    {
        var original = Module("A");
        using var fixture = new AlignFixture(original with { StatementMaterial = "A changed" });
        if (hasFrozenMembers) fixture.Install(BuildCatalog(original));
        var before = fixture.Image();

        var result = fixture.Align();

        Assert.False(result.Success);
        Assert.Contains("USAGE", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Repository.ReadCount);
        Assert.Equal(before, fixture.Image());
    }

    [Fact]
    public void RepinWritesOnlyTargetWithFrozenDownstreamAndIdenticalRetryWritesNothing()
    {
        var original = Module("A");
        var current = original with { StatementMaterial = "True = True" };
        var downstream = Module("B", source: "import D5.S0.Carrier.A\ntheorem b : True := by trivial\n", imports: ["A"]);
        using var fixture = new AlignFixture(current, downstream);
        fixture.Install(BuildCatalog(original, downstream));
        var before = fixture.Image();
        var result = fixture.Align("--selector", PathFor("A"));
        Assert.True(result.Success, result.Error);
        var after = fixture.Image();
        Assert.Equal([FrozenStatePath.FromModulePath(RepoPathFor("A")).Value],
            after.Keys.Where(path => before[path] != after[path]));
        var timestamp = File.GetLastWriteTimeUtc(fixture.StateFile("A"));
        var retry = fixture.Align("--selector", PathFor("A"));
        Assert.True(retry.Success, retry.Error);
        Assert.Contains("changed=0", retry.Output, StringComparison.Ordinal);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(fixture.StateFile("A")));
        Assert.Equal(after, fixture.Image());
    }

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(true, true, null)]
    [InlineData(true, true, "axioms")]
    [InlineData(true, true, "libraries")]
    [InlineData(true, false, null)]
    public void OrdinaryChangedPinRemeasuresSharedAnnotatedDeclarations(
        bool changesPin, bool hasSharedIdentity, string? emptyMeasuredField)
    {
        var baseline = Module("A");
        var current = changesPin ? baseline with
        {
            StatementMaterial = "True = True",
            Axioms = ["Quot.sound"],
            Declarations = hasSharedIdentity ? baseline.Declarations : ["replacement"],
            Source = hasSharedIdentity ? baseline.Source : "theorem replacement : True := by trivial\n",
        } : baseline;
        using var fixture = new AlignFixture(current);
        fixture.Install(BuildCatalog(baseline));
        var path = fixture.StateFile("A");
        var record = JsonNode.Parse(File.ReadAllText(path))!;
        var declaration = record["declarations"]![0]!;
        if (emptyMeasuredField is null)
        {
            declaration["libraries"] = new JsonArray("Init");
            declaration["axioms"] = new JsonArray("propext");
        }
        else
        {
            declaration[emptyMeasuredField] = new JsonArray();
        }
        var annotated = record.ToJsonString() + "\n";
        File.WriteAllText(path, annotated);

        var result = fixture.Align("--selector", PathFor("A"));

        Assert.True(result.Success, result.Error);
        if (changesPin && hasSharedIdentity)
        {
            Assert.Equal(new[] { RepoPathFor("A") }, fixture.LastMeasurementPaths);
            Assert.Contains("changed=1", result.Output, StringComparison.Ordinal);
            var measured = Assert.Single(fixture.Load("A").Declarations);
            Assert.Equal(new[] { "Quot.sound" }, measured.Axioms!.Value);
            Assert.Empty(measured.Libraries!.Value);
        }
        else if (changesPin)
        {
            Assert.Empty(fixture.LastMeasurementPaths);
            var expected = Assert.Single(StateFiles(BuildCatalog(current)));
            Assert.Equal(expected.RawBytes.AsSpan().ToArray(), File.ReadAllBytes(path));
        }
        else
        {
            Assert.Empty(fixture.LastMeasurementPaths);
            Assert.Equal(annotated, File.ReadAllText(path));
            Assert.Contains("changed=0", result.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DifferentModulesHaveDisjointWriteSets()
    {
        var oldA = Module("A");
        var oldB = Module("B");
        using var first = new AlignFixture(oldA with { StatementMaterial = "A changed" }, oldB);
        using var second = new AlignFixture(oldA, oldB with { StatementMaterial = "B changed" });
        var baseline = BuildCatalog(oldA, oldB);
        first.Install(baseline); second.Install(baseline);
        var beforeFirst = first.Image(); var beforeSecond = second.Image();
        Assert.True(first.Align("--selector", PathFor("A")).Success);
        Assert.True(second.Align("--selector", PathFor("B")).Success);
        var writesA = first.Image().Where(pair => beforeFirst[pair.Key] != pair.Value).Select(static pair => pair.Key).ToArray();
        var writesB = second.Image().Where(pair => beforeSecond[pair.Key] != pair.Value).Select(static pair => pair.Key).ToArray();
        Assert.Single(writesA); Assert.Single(writesB); Assert.Empty(writesA.Intersect(writesB));
    }

    [Fact]
    public void ScopedAddAllowsClosedUnregisteredImportsAndIgnoresUnrelatedOpenModule()
    {
        var a = Module("A", source: "import D5.S0.Carrier.B\ntheorem a : True := by trivial\n", imports: ["B"]);
        using var fixture = new AlignFixture(a, Module("B"), Module("C", axioms: ["sorryAx"]));
        var result = fixture.Align("--add", PathFor("A"));
        Assert.True(result.Success, result.Error);
        Assert.Single(fixture.Image());
        Assert.True(File.Exists(fixture.StateFile("A")));
    }

    [Fact]
    public void ScopedTruthRetainsInventoryWhileReadingOnlyRequestedImportBodies()
    {
        var a = Module("A", source: "import D5.S0.Carrier.B\ntheorem a : True := by trivial\n", imports: ["B"]);
        using var fixture = new AlignFixture(a, Module("B"), Module("C"));
        var report = new DagLedgerCommandPreparation.FileLeanReportSource(
            fixture.ReportPath(scoped: true, "--add", PathFor("A")));

        var truth = DagLedgerCommandPreparation.BuildTruthScoped(
            fixture.Repository, report, [RepoPathFor("A")]);

        Assert.True(truth.Snapshot.Files[RepoPathFor("A")].ContentWasRead);
        Assert.True(truth.Snapshot.Files[RepoPathFor("B")].ContentWasRead);
        Assert.False(truth.Snapshot.Files[RepoPathFor("C")].ContentWasRead);
        Assert.True(truth.Snapshot.Files[RepoPath.CreateKnown("lean-toolchain")].ContentWasRead);
        Assert.True(truth.Snapshot.Files[RepoPath.CreateKnown("lake-manifest.json")].ContentWasRead);
        Assert.Equal(new[] { PathFor("A"), PathFor("B") },
            fixture.Repository.ScopedCurrentReads.SelectMany(static paths => paths)
                .Select(static path => path.Replace(":(literal)", "", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Equal(new[] { RepoPathFor("A"), RepoPathFor("B") },
            truth.Report.Files.Keys.OrderBy(static path => path.Value, StringComparer.Ordinal));
    }

    [Fact]
    public void FullBundleIsRejectedWithoutReadingUnselectedSources()
    {
        using var fixture = new AlignFixture(Module("A"), Module("C"));
        var path = fixture.ReportPath(scoped: false, "--add", PathFor("A"));

        AssertRejectedBeforeAnyWrite(fixture, path, RawLeanReportArtifact.ScopedSchema);
        Assert.Equal(1, fixture.Repository.WholeTreeReadCount);
    }

    [Fact]
    public void ScopedBundleAddsOnlySelectedOwner()
    {
        var a = Module("A", source: "import D5.S0.Carrier.B\ntheorem a : True := by trivial\n", imports: ["B"]);
        var b = Module("B");
        var c = Module("C") with { StatementMaterial = "True = True" };
        using var fixture = new AlignFixture(a, b, c);
        var path = fixture.ReportPath(scoped: true, "--add", PathFor("A"));

        var result = fixture.Invoke(["--add", PathFor("A"), "--candidate-lean-report", path]);

        Assert.True(result.Success, result.Error);
        Assert.Contains("added=1", result.Output, StringComparison.Ordinal);
        var expected = StateFiles(BuildCatalog(a, b, c)).Single(file => file.Path ==
            FrozenStatePath.FromModulePath(RepoPathFor("A")));
        var original = FrozenStateRecordLoader.Load(expected);
        var bytes = File.ReadAllBytes(fixture.StateFile("A")).ToImmutableArray();
        var measured = FrozenStateRecordLoader.Load(new(expected.Path, bytes, Encoding.UTF8.GetString(bytes.AsSpan())));
        Assert.Equal(original.StatementId, measured.StatementId);
        Assert.True(original.HasInventory(measured.Declarations));
        Assert.All(measured.Declarations, declaration =>
        {
            Assert.Empty(declaration.Libraries!.Value);
            Assert.Empty(declaration.Axioms!.Value);
        });
        Assert.Equal(expected.Path.Value, Assert.Single(fixture.Image()).Key);
    }

    [Fact]
    public void CompiledResponseWritesPairedAndOfficialOnlyRecordsWithExactMeasuredArrays()
    {
        var full = new[] { "Classical.choice", "Quot.sound", "propext" }.ToImmutableArray();
        using var fixture = new AlignFixture(Module("A", axioms: full), Module("B", axioms: ["propext"]), Module("C"));
        var result = fixture.AlignWithMeasurement(["--add", PathFor("A"), "--add", PathFor("B"), "--add", PathFor("C")],
            response =>
            {
                response[1]!["declarations"]![0]!["strict_omega"]!["axioms"] = new JsonArray("propext");
                response[2]!["strictEligible"] = false;
                response[2]!["declarations"]![0]!.AsObject().Remove("strict_omega");
            });
        Assert.True(result.Success, result.Error);
        var a = Assert.Single(fixture.Load("A").Declarations);
        var b = Assert.Single(fixture.Load("B").Declarations);
        var c = Assert.Single(fixture.Load("C").Declarations);
        Assert.Equal(full.ToArray(), a.Axioms!.Value.ToArray());
        Assert.Equal(["Init", "OmegaMath"], a.Libraries!.Value.ToArray());
        Assert.Equal(["OmegaInit", "OmegaMath"], a.StrictOmega!.Libraries.ToArray());
        Assert.Empty(a.StrictOmega.Axioms);
        Assert.NotEqual(a.StrictOmega.OfficialStatementTypeAddress, a.StrictOmega.StatementTypeAddress);
        Assert.Equal(["propext"], b.StrictOmega!.Axioms.ToArray());
        Assert.Null(c.StrictOmega);
        Assert.Empty(c.Axioms!.Value);

        var before = fixture.Image();
        var ordinary = fixture.Align("--selector", PathFor("A"));
        Assert.True(ordinary.Success, ordinary.Error);
        var retry = fixture.AlignWithMeasurement(["--refresh-annotations", "--selector", PathFor("A")]);
        Assert.True(retry.Success, retry.Error);
        Assert.Contains("changed=0", retry.Output, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Image());
    }

    [Theory]
    [InlineData("official-derived-with-strict")]
    [InlineData("official-derived-ineligible")]
    [InlineData("official-derived-false")]
    [InlineData("official-derived-string")]
    [InlineData("eligibility")]
    [InlineData("eligible-mathlib-only")]
    [InlineData("missing")]
    [InlineData("ineligible")]
    [InlineData("identity")]
    [InlineData("stale")]
    [InlineData("crossed")]
    [InlineData("official-axioms")]
    public void InvalidCompiledResponseDoesNotWriteAnySelectedRecord(string defect)
    {
        using var fixture = new AlignFixture(Module("A"), Module("B"));
        var result = fixture.AlignWithMeasurement(["--add", PathFor("A"), "--add", PathFor("B")], response =>
        {
            var module = response[1]!.AsObject();
            var row = module["declarations"]![0]!.AsObject();
            var strict = row["strict_omega"]!.AsObject();
            switch (defect)
            {
                case "official-derived-with-strict": row["officialDerivedOnly"] = true; break;
                case "official-derived-ineligible":
                    module["strictEligible"] = false;
                    row.Remove("strict_omega");
                    row["officialDerivedOnly"] = true;
                    break;
                case "official-derived-false":
                    row.Remove("strict_omega");
                    row["officialDerivedOnly"] = false;
                    break;
                case "official-derived-string":
                    row.Remove("strict_omega");
                    row["officialDerivedOnly"] = "true";
                    break;
                case "eligible-mathlib-only": module["mathlibOnly"] = new JsonArray(module["module"]!.GetValue<string>()); break;
                case "eligibility": module.Remove("strictEligible"); break;
                case "missing": row.Remove("strict_omega"); break;
                case "ineligible": module["strictEligible"] = false; break;
                case "identity": strict["declaration_name_key"] = "ns(n0,1:a)"; break;
                case "stale": strict["official_statement_type_address"] = Sha256("previous official statement"); break;
                case "crossed": row["statementTypeAddress"] = strict["statement_type_address"]!.GetValue<string>(); break;
                case "official-axioms": row["axioms"] = new JsonArray("propext"); break;
            }
        });
        Assert.False(result.Success);
        Assert.Contains("LEDGER_ALIGN_FAILED", result.Error, StringComparison.Ordinal);
        Assert.Empty(fixture.Image());
    }

    [Fact]
    public void CertifiedOfficialGeneratedRowRetainsOfficialEvidence()
    {
        using var fixture = new AlignFixture(Module("A"), Module("B", axioms: ["propext"]));
        var result = fixture.AlignWithMeasurement(["--add", PathFor("A"), "--add", PathFor("B")], response =>
        {
            var row = response[1]!["declarations"]![0]!.AsObject();
            row.Remove("strict_omega");
            row["officialDerivedOnly"] = true;
        });
        Assert.True(result.Success, result.Error);
        Assert.NotNull(Assert.Single(fixture.Load("A").Declarations).StrictOmega);
        var derived = Assert.Single(fixture.Load("B").Declarations);
        Assert.Null(derived.StrictOmega);
        Assert.Equal(["propext"], derived.Axioms!.Value.ToArray());
        Assert.Equal(["Init", "OmegaMath"], derived.Libraries!.Value.ToArray());
    }

    [Fact]
    public void RefreshRejectsLosingAnExistingStrictMeasurement()
    {
        using var fixture = new AlignFixture(Module("A"));
        var initial = fixture.AlignWithMeasurement(["--add", PathFor("A")]);
        Assert.True(initial.Success, initial.Error);
        var before = fixture.Image();
        var refresh = fixture.AlignWithMeasurement(["--refresh-annotations", "--selector", PathFor("A")], response =>
        {
            response[0]!["strictEligible"] = false;
            response[0]!["declarations"]![0]!.AsObject().Remove("strict_omega");
        });
        Assert.False(refresh.Success);
        Assert.Contains("discard strict_omega measurement", refresh.Error, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Image());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshCanClearPairedRowsForCompiledMathlibOnlyPath(bool inherited)
    {
        var owner = inherited ? Module("A", source: "import D5.S0.Carrier.B\ntheorem a : True := by trivial\n", imports: ["B"]) : Module("A");
        using var fixture = new AlignFixture(owner, Module("B"));
        Assert.True(fixture.AlignWithMeasurement(["--add", PathFor("A")]).Success);
        var old = fixture.Load("A");
        var refresh = fixture.AlignWithMeasurement(["--refresh-annotations", "--selector", PathFor("A")], response =>
        {
            var module = response[0]!;
            var name = module["module"]!.GetValue<string>();
            module["strictEligible"] = false;
            module["mathlibOnly"] = inherited ? new JsonArray(name, "D5.S0.Carrier.B") : new JsonArray(name);
            module["declarations"]![0]!.AsObject().Remove("strict_omega");
        });
        Assert.True(refresh.Success, refresh.Error);
        var current = fixture.Load("A");
        Assert.Equal(old.StatementId, current.StatementId);
        Assert.Null(Assert.Single(current.Declarations).StrictOmega);
        Assert.DoesNotContain("mathlibOnly", File.ReadAllText(fixture.StateFile("A")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[17]")]
    [InlineData("""["D5.Other"]""")]
    [InlineData("""["D5.S0.Carrier.A", "D5.Unrelated"]""")]
    [InlineData("""["D5.S0.Carrier.A", "D5.S0.Carrier.A"]""")]
    [InlineData("""["D5.S0.Carrier.A", "D5..Child"]""")]
    [InlineData("false")]
    public void RefreshRejectsInvalidCompiledMathlibOnlyPath(string reason)
    {
        using var fixture = new AlignFixture(Module("A"));
        Assert.True(fixture.AlignWithMeasurement(["--add", PathFor("A")]).Success);
        var before = fixture.Image();
        var refresh = fixture.AlignWithMeasurement(["--refresh-annotations", "--selector", PathFor("A")], response =>
        {
            response[0]!["strictEligible"] = false;
            response[0]!["mathlibOnly"] = JsonNode.Parse(reason);
            response[0]!["declarations"]![0]!.AsObject().Remove("strict_omega");
        });
        Assert.False(refresh.Success);
        Assert.Contains("invalid compiled mathlibOnly path", refresh.Error, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Image());
    }

    [Fact]
    public void OrdinaryRepinRemeasuresAnExistingStrictPair()
    {
        var baseline = Module("A");
        using var first = new AlignFixture(baseline);
        var initial = first.AlignWithMeasurement(["--add", PathFor("A")]);
        Assert.True(initial.Success, initial.Error);
        using var next = new AlignFixture(baseline with { StatementMaterial = "True = True" });
        Directory.CreateDirectory(Path.GetDirectoryName(next.StateFile("A"))!);
        File.Copy(first.StateFile("A"), next.StateFile("A"));
        var repin = next.AlignWithMeasurement(["--selector", PathFor("A")]);
        Assert.True(repin.Success, repin.Error);
        var prior = first.Load("A");
        var current = next.Load("A");
        Assert.NotEqual(prior.StatementId, current.StatementId);
        Assert.NotEqual(Assert.Single(prior.Declarations).StrictOmega!.OfficialStatementTypeAddress,
            Assert.Single(current.Declarations).StrictOmega!.OfficialStatementTypeAddress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedSelectorUsesPinnedMeasurerWithOrWithoutAdd(bool includeAdd)
    {
        if (OperatingSystem.IsWindows()) return;
        var baseline = Module("A");
        using var first = new AlignFixture(baseline);
        var initial = first.AlignWithMeasurement(["--add", PathFor("A")]);
        Assert.True(initial.Success, initial.Error);

        using var fixture = new AlignFixture(baseline with { StatementMaterial = "True = True" }, Module("B"));
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.StateFile("A"))!);
        File.Copy(first.StateFile("A"), fixture.StateFile("A"));
        fixture.WriteMeasurementResponse("pinned-response.json", ["--selector", PathFor("A")]);
        fixture.WriteMeasurementResponse("fallback-response.json", ["--add", PathFor("B")]);
        var pinned = Path.Combine(fixture.Root, "pinned measurer");
        File.WriteAllText(pinned, "#!/bin/bash\n[ \"$1\" = measure-dependencies ] && cp pinned-response.json \"$3\"\n");
        File.SetUnixFileMode(pinned, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var fallback = Path.Combine(fixture.Root, "tools/scripts/agent/frozen-dependencies.sh");
        Directory.CreateDirectory(Path.GetDirectoryName(fallback)!);
        File.WriteAllText(fallback, "cp fallback-response.json \"$2\"\n");

        const string measurerVariable = "STRATALINT_FROZEN_REFRESH_MEASURER";
        const string agentRootVariable = "TRURETURING_AGENT_SCRIPTS_ROOT";
        var previousMeasurer = Environment.GetEnvironmentVariable(measurerVariable);
        var previousAgentRoot = Environment.GetEnvironmentVariable(agentRootVariable);
        try
        {
            Environment.SetEnvironmentVariable(measurerVariable, pinned);
            Environment.SetEnvironmentVariable(agentRootVariable, fixture.Root);
            string[] options = includeAdd ? ["--selector", PathFor("A"), "--add", PathFor("B")] : ["--selector", PathFor("A")];
            var result = DagLedgerAlignWriter.Align(fixture.Root, fixture.Repository,
                [.. options, "--candidate-lean-report", fixture.ReportPath(scoped: true, options)]);
            Assert.True(result.Success, result.Error);
            Assert.Contains(includeAdd ? "changed=1 added=1" : "changed=1 added=0", result.Output, StringComparison.Ordinal);
            Assert.NotEqual(first.Load("A").StatementId, fixture.Load("A").StatementId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(measurerVariable, previousMeasurer);
            Environment.SetEnvironmentVariable(agentRootVariable, previousAgentRoot);
        }
    }

    [Fact]
    public void RefreshRejectsMissingMembershipAndChangedPinBeforeWriting()
    {
        var baseline = Module("A");
        var changed = baseline with { StatementMaterial = "True = True" };
        using var fixture = new AlignFixture(changed, Module("B"));
        fixture.Install(BuildCatalog(baseline));
        var before = fixture.Image();
        var missing = fixture.Align("--refresh-annotations", "--selector", PathFor("B"));
        Assert.Contains("not a registered frozen-state member", missing.Error, StringComparison.Ordinal);
        var mismatch = fixture.Align("--refresh-annotations", "--selector", PathFor("A"));
        Assert.Contains("pin or declaration inventory does not match", mismatch.Error, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Image());
    }

    [Theory]
    [InlineData("source", "source hash does not match D5/S0/Carrier/A.lean")]
    [InlineData("material", "Lean statement material hash mismatch")]
    [InlineData("source-imports", "imports do not match source")]
    [InlineData("statement", "statement identity does not match material")]
    [InlineData("blank-axiom", "Lean environment report is malformed")]
    [InlineData("blank-name", "Lean environment report is malformed")]
    [InlineData("axioms", "expected Closed")]
    public void ScopedBundleRetainsSelectedValidationBeforeAnyWrite(string defect, string expectedError)
    {
        using var fixture = new AlignFixture(Module("A"), Module("C") with { StatementMaterial = "True = True" });
        var path = fixture.ReportPath(scoped: true, "--add", PathFor("A"));
        fixture.Corrupt(path, "A", defect);

        AssertRejectedBeforeAnyWrite(fixture, path, expectedError);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("open")]
    [InlineData("unregistered")]
    [InlineData("duplicate")]
    public void InvalidSelectionWritesNothing(string mode)
    {
        using var fixture = new AlignFixture(mode == "open" ? Module("A", axioms: ["sorryAx"]) : Module("A"));
        var result = mode switch
        {
            "missing" => fixture.Align("--add", PathFor("Missing")),
            "open" => fixture.Align("--add", PathFor("A")),
            "unregistered" => fixture.Align("--selector", PathFor("A")),
            _ => fixture.Align("--add", PathFor("A"), "--add", PathFor("A")),
        };
        Assert.False(result.Success); Assert.Empty(fixture.Image());
    }

    [Fact]
    public void OldStateSchemaFailsClosedBeforeAnyWrite()
    {
        using var fixture = new AlignFixture(Module("A"));
        fixture.Install(BuildCatalog(Module("A")));
        File.WriteAllText(fixture.StateFile("A"), "{\"statement_id\":\"" + Sha256("old pin") + "\"}\n");
        var before = fixture.Image();
        Assert.False(fixture.Align("--selector", PathFor("A")).Success);
        Assert.Equal(before, fixture.Image());
    }

    [Fact]
    public void RetirementKeepsOtherMembersAndRequiresSourceAbsence()
    {
        using var fixture = new AlignFixture(Module("B"));
        fixture.Install(BuildCatalog(Module("A"), Module("B")));
        var before = File.ReadAllBytes(fixture.StateFile("B"));
        Assert.False(fixture.Align("--retire-registration", PathFor("B")).Success);
        var result = fixture.Align("--retire-registration", PathFor("A"));
        Assert.True(result.Success, result.Error);
        Assert.False(File.Exists(fixture.StateFile("A")));
        Assert.Equal(before, File.ReadAllBytes(fixture.StateFile("B")));
    }

    [Fact]
    public void CombinedAddAndRetirementChecksImportsInUnselectedModules()
    {
        var c = Module("C", source: "import D5.S0.Carrier.A\ntheorem c : True := by trivial\n", imports: ["A"]);
        using var fixture = new AlignFixture(Module("B"), c);
        fixture.Install(BuildCatalog(Module("A")));
        var before = fixture.Image();

        var result = fixture.Align("--add", PathFor("B"), "--retire-registration", PathFor("A"));

        Assert.False(result.Success);
        Assert.Contains("still imports retired registration", result.Error, StringComparison.Ordinal);
        Assert.Equal(before, fixture.Image());
    }

    [Theory]
    [InlineData("--from-accepted")]
    [InlineData("--retire-registration")]
    public void RetiredOrIncompleteArgumentsAreRejectedBeforeReads(string argument)
    {
        using var fixture = new AlignFixture();
        Assert.False(fixture.Invoke([argument]).Success);
        Assert.Equal(0, fixture.Repository.ReadCount);
    }

    private static void AssertRejectedBeforeAnyWrite(AlignFixture fixture, string path, string expectedError)
    {
        var result = fixture.Invoke(["--add", PathFor("A"), "--candidate-lean-report", path]);
        Assert.False(result.Success);
        Assert.Contains(expectedError, result.Error, StringComparison.Ordinal);
        Assert.Empty(fixture.Image());
    }

    private sealed class AlignFixture : IDisposable
    {
        private readonly TemporaryDirectory temporary = new();
        private readonly RepositorySnapshot snapshot;
        private readonly LeanAxiomReport report;
        private readonly string fullReport;
        internal string Root => temporary.Path;
        internal FakeRepositoryGateway Repository { get; }
        internal RepoPath[] LastMeasurementPaths { get; private set; } = [];
        internal AlignFixture(params ModuleSpec[] modules)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lean-toolchain"] = "leanprover/lean4:v4.24.0\n", ["lake-manifest.json"] = "{}\n",
            };
            foreach (var module in modules) files[PathFor(module.Name)] = module.Source;
            var raw = RawRepositorySnapshot.Create(files.Select(static pair => RawRepositoryEntry.FromText(pair.Key, pair.Value)));
            snapshot = Assert.IsType<SnapshotDecodeOutcome.Decoded>(SnapshotDecoder.Decode(raw)).Snapshot;
            report = LeanAxiomReport.Create(Report(modules).Files.ToDictionary(
                static item => item.Key.Value, item => item.Value with
                { Imports = LeanSourceCatalog.ParseFileImports(snapshot.Files[item.Key], includeImplicitInit: true) }));
            fullReport = Path.Combine(temporary.Path, "full.json");
            RawLeanReportArtifact.WriteFile(fullReport, snapshot, report);
            Repository = new FakeRepositoryGateway(RawChangeSet.Create([]), raw, null);
        }
        internal CommandResult Invoke(string[] arguments) => DagLedgerAlignWriter.Align(temporary.Path, Repository, arguments,
            (_, reports, records) =>
            {
                LastMeasurementPaths = reports.Keys.ToArray();
                foreach (var (path, report) in reports)
                {
                    var axioms = report.Declarations.ToDictionary(static declaration => declaration.NameKey,
                        static declaration => declaration.Axioms);
                    var record = records[path];
                    records[path] = record with
                    {
                        Declarations = record.Declarations.Select(declaration => declaration with
                        {
                            Libraries = [],
                            Axioms = axioms[declaration.DeclarationNameKey],
                        }).ToImmutableArray(),
                    };
                }
                return ImmutableHashSet<RepoPath>.Empty;
            });
        internal CommandResult Align(params string[] options) =>
            Invoke(options.Any(static option => option is "--selector" or "--add")
                ? [.. options, "--candidate-lean-report", ReportPath(scoped: true, options)] : options);
        internal CommandResult AlignWithMeasurement(string[] options, Action<JsonArray>? modify = null)
        {
            WriteMeasurementResponse("measurement-response.json", options, modify);
            var package = Path.Combine(temporary.Path, "agent package");
            var script = Path.Combine(package, "tools/scripts/agent/frozen-dependencies.sh");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, "cp measurement-response.json \"$2\"\n");
            return DagLedgerAlignWriter.Align(temporary.Path, Repository,
                [.. options, "--candidate-lean-report", ReportPath(scoped: true, options)],
                (root, reports, records) => FrozenDependencyMeasurement.Attach(root, reports, records, null, package));
        }
        internal void WriteMeasurementResponse(string fileName, string[] options, Action<JsonArray>? modify = null)
        {
            var selected = options.Select((option, index) => (option, index))
                .Where(static item => item.option is "--selector" or "--add")
                .Select(item => RepoPath.CreateKnown(options[item.index + 1]));
            var response = JsonSerializer.SerializeToNode(selected.Select(path => new
            {
                module = LeanImportClosure.ModuleName(path),
                strictEligible = true,
                declarations = report.Files[path].Declarations.Select(declaration => new
                {
                    nameKey = declaration.NameKey,
                    kind = declaration.Kind,
                    includeInStatement = declaration.IncludeInStatement,
                    statementTypeAddress = declaration.StatementTypeAddress,
                    libraries = new[] { "OmegaMath", "Init" },
                    axioms = declaration.Axioms,
                    strict_omega = new StrictOmegaMeasurement(declaration.NameKey, declaration.Kind,
                        Sha256("strict:" + declaration.StatementTypeAddress), declaration.StatementTypeAddress,
                        ["OmegaInit", "OmegaMath"], []),
                }),
            }))!.AsArray();
            modify?.Invoke(response);
            File.WriteAllText(Path.Combine(temporary.Path, fileName), response.ToJsonString());
        }
        internal FrozenStateRecord Load(string name)
        {
            var bytes = File.ReadAllBytes(StateFile(name)).ToImmutableArray();
            return FrozenStateRecordLoader.Load(new(FrozenStatePath.FromModulePath(RepoPathFor(name)),
                bytes, Encoding.UTF8.GetString(bytes.AsSpan())));
        }
        internal string ReportPath(bool scoped, params string[] options)
        {
            var targets = options.Select((option, index) => (option, index))
                .Where(static item => item.option is "--selector" or "--add")
                .Select(item => RepoPath.CreateKnown(options[item.index + 1])).ToArray();
            var reportPath = fullReport;
            if (scoped && targets.Length > 0 && targets.All(snapshot.Files.ContainsKey))
            {
                var scope = LeanReportScope.Create(snapshot, targets);
                var selected = RepositorySnapshot.Create(snapshot.Files.Where(item => scope.Paths.Contains(item.Key)).ToImmutableDictionary());
                var selectedReport = LeanAxiomReport.Create(report.Files.Where(item => scope.Paths.Contains(item.Key)).ToDictionary(
                    static item => item.Key.Value, static item => item.Value));
                reportPath = Path.Combine(temporary.Path, "scoped.json");
                RawLeanReportArtifact.WriteFile(reportPath, selected, selectedReport);
                File.WriteAllText(reportPath, File.ReadAllText(reportPath).Replace(RawLeanReportArtifact.Schema, RawLeanReportArtifact.ScopedSchema, StringComparison.Ordinal));
            }
            return reportPath;
        }
        internal void Corrupt(string path, string name, string defect)
        {
            if (defect == "material")
            {
                var address = report.Files[RepoPathFor(name)].Declarations[0].StatementTypeAddress;
                using var archive = ZipFile.Open(RawLeanReportArtifact.MaterialsPath(path), ZipArchiveMode.Update);
                using var stream = archive.GetEntry("sha256/" + address[7..])!.Open();
                stream.SetLength(0);
                stream.Write(Encoding.UTF8.GetBytes("corrupt material"));
                return;
            }
            var document = JsonNode.Parse(File.ReadAllText(path))!;
            var module = document["modules"]!.AsArray().Single(item => item!["source_path"]!.GetValue<string>() == PathFor(name))!;
            switch (defect)
            {
                case "source": module["source_sha256"] = "sha256:" + new string('0', 64); break;
                case "imports": module["imports"] = new JsonArray("Init", "Init"); break;
                case "source-imports": module["imports"] = new JsonArray("Mathlib"); break;
                case "statement": module["declarations"]![0]!["statement_id"] = "sha256:" + new string('0', 64); break;
                case "axioms": module["declarations"]![0]!["axioms"] = new JsonArray("sorryAx"); break;
                case "blank-axiom": module["declarations"]![0]!["axioms"] = new JsonArray("\u2003"); break;
                case "blank-name": module["declarations"]![0]!["name"] = "\t"; break;
                default: throw new ArgumentException("unknown fixture defect", nameof(defect));
            }
            File.WriteAllBytes(path, StructuredCanonicalWriter.WriteJson(document.ToJsonString()).ToArray());
        }
        internal void Install(FrozenMaterialCatalog catalog)
        {
            foreach (var file in StateFiles(catalog))
            {
                var path = Path.Combine(temporary.Path, file.Path.Value);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, file.RawBytes.AsSpan().ToArray());
            }
        }
        internal string StateFile(string name) => Path.Combine(temporary.Path, FrozenStatePath.FromModulePath(RepoPathFor(name)).Value);
        internal Dictionary<string, string> Image()
        {
            var root = Path.Combine(temporary.Path, FrozenStatePath.Root);
            return Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(temporary.Path, path).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        public void Dispose() => temporary.Dispose();
    }
}
