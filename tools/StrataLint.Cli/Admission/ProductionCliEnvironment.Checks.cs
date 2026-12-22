using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Scribe;

namespace StrataLint.Cli;

internal sealed partial class ProductionCliEnvironment
{
    public ExplicitCommandResult CheckCurrent(IReadOnlyList<string> arguments) => CheckStage(arguments, delta: false);

    public ExplicitCommandResult CheckDelta(IReadOnlyList<string> arguments) => CheckStage(arguments, delta: true);

    private ExplicitCommandResult CheckStage(IReadOnlyList<string> arguments, bool delta)
    {
        var timing = new AdmissionCheckTiming(timeProvider);
        ImmutableArray<Diagnostic> planeObservations = [];
        try
        {
            var options = ParseCheckArguments(arguments);
            if (delta != (options.ProtectedBase is not null) || options.ChangedPaths is null
                || options.ScopeBase is not null && delta)
                throw CheckUsage();

            var raw = timing.Measure("repository-read", () => AdmissionRepositoryInputs.ReadCurrent(repository));
            var prepared = delta ? timing.Measure("repository-prepare", () => repository.PrepareDelta(options.ProtectedBase!, raw)) : null;
            var baselineRaw = prepared is null ? null : timing.Measure("repository-read-base",
                () => prepared.DeltaBaseline?.Snapshot ?? AdmissionRepositoryInputs.ReadBaseline(repository, prepared.Revision));
            var observedPlane = ImmutableArray<Diagnostic>.Empty;
            var planeFailure = prepared is null ? null
                : timing.Measure("admission-plane", () => EvaluateAdmissionPlane(raw, baselineRaw!, prepared.Changes, out observedPlane));
            planeObservations = observedPlane;
            if (planeFailure is not null)
                return new(2, RenderPlaneObservations(planeObservations), planeFailure.Message + "\n");

            var current = timing.Measure("snapshot-load", () => Decode(raw));
            var scopeBase = options.ScopeBase is null ? prepared
                : timing.Measure("scope-base", () => repository.PrepareSourceOrScope(options.ScopeBase, raw));
            var changes = ScopedAdmissionReports.ChangedPaths(repositoryRoot, options.ChangedPaths, scopeBase);
            var projection = Environment.GetEnvironmentVariable(delta
                ? "TRURETURING_DELTA_SCRIBE_PROJECTION"
                : "TRURETURING_SCRIBE_PROJECTION");
            var retained = InstalledReportDependencySources.UnchangedModules(repositoryRoot, current, changes, scopeBase);
            var baseline = baselineRaw is null ? null : timing.Measure("snapshot-load-base", () => Decode(baselineRaw));
            var scopeBaseline = baseline;
            if (scopeBaseline is null && scopeBase is not null)
            {
                var frozenPaths = changes.Paths.Select(static path => path.Value)
                    .Where(FrozenStatePath.IsUnderRoot).ToHashSet(StringComparer.Ordinal);
                if (frozenPaths.Count > 0)
                    scopeBaseline = timing.Measure("frozen-scope-base", () =>
                        Decode(repository.ReadRevisionProjection(scopeBase.Revision, frozenPaths.Contains)));
            }
            var plan = timing.Measure("lean-scope", () => PullRequestLeanChecks.CreatePlan(
                repositoryRoot, current, changes, string.IsNullOrEmpty(projection) ? null
                    : () => InstalledScribeProjection.Read(projection, repositoryRoot, current, changes),
                retained?.Paths, retained?.Sources, scopeBaseline));
            var report = timing.Measure("lean-report-load", () =>
                ScopedAdmissionReports.Read(repositoryRoot, current, plan.Targets, options.ScopedReports,
                    Environment.GetEnvironmentVariable("TRURETURING_ADMISSION_REPORT_WORKSPACE"),
                    scopeBase?.GitChangesBeforeReleaseExpansion ?? changes));
            var policy = timing.Measure("policy-load", () => RepositoryPolicyLoader.Load(current) switch
            {
                PolicyLoadOutcome.Accepted accepted => accepted.Policy,
                PolicyLoadOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
            });
            var lean = timing.Measure("lean-closure", () => LeanClosureValidator.Validate(current, report!) switch
            {
                LeanValidationOutcome.Accepted accepted => accepted.Capability,
                LeanValidationOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
            });

            RuleExecutionOutcome result;
            if (prepared is not null && baseline is not null)
            {
                var topology = timing.Measure("test-topology", () => RepositoryRules.EvaluateSnapshots(
                    baseline, current, prepared.DeltaBaseline?.Projects), static outcome => !outcome.IsAccepted);
                if (!topology.IsAccepted)
                    return new(1, RenderPlaneObservations(planeObservations) + "TEST_PROJECT_TOPOLOGY " + topology.Message + "\n", "");
                var meta = BootstrapGate.Evaluate(prepared.Changes) switch
                {
                    BootstrapOutcome.Clear clear => MetaEvaluationProfile.ForClear(clear.Capability),
                    BootstrapOutcome.ProtectedSurfaceVerificationRequired change => MetaEvaluationProfile.ForProtectedSurface(change.ChangeSet),
                    BootstrapOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
                };
                result = timing.Measure("rule-passes", () => AdmissionPipeline.CheckDelta(
                    DeltaRuleContext.Create(current, baseline, policy, lean, prepared.Changes, meta,
                        ruleInputChanges: PullRequestLeanChecks.SemanticChanges(prepared.Changes),
                        readCurrentRegInterface: () => CurrentRegInterface.Read(repositoryRoot, current),
                        readProtectedRegInterface: () => CurrentRegInterface.ReadProtected(baseline)),
                    MeasureRule), Blocked);
            }
            else
            {
                var verified = timing.Measure("scribe-verify", () =>
                    scribeEmissionVerifier?.VerifyScoped(current, report, changes, plan.Paths, plan.ProjectionAffected));
                result = timing.Measure("rule-passes", () => AdmissionPipeline.CheckCurrent(
                    CurrentRuleContext.Create(current, policy, lean, verified), MeasureRule), Blocked);
                if (timing.Measure("canonicalization", () => RepositoryCanonicalizer.Validate(current, policy),
                        static outcome => outcome is CanonicalizationOutcome.InfrastructureFailure) is CanonicalizationOutcome.InfrastructureFailure failure)
                    return new(2, RenderStage(result, planeObservations).Output, "INFRASTRUCTURE_FAILURE " + failure.Message + "\n");
            }
            return RenderStage(result, planeObservations, reportBlockingFindings: true);
        }
        catch (ScribeVerificationException exception)
        {
            return new(exception.ExitCode, RenderPlaneObservations(planeObservations),
                (exception.ExitCode == 2 ? "INFRASTRUCTURE_FAILURE " : "") + exception.Message + "\n");
        }
        catch (Exception exception)
        {
            return new(2, RenderPlaneObservations(planeObservations), "INFRASTRUCTURE_FAILURE " + exception.Message + "\n");
        }

        ImmutableArray<RuleFinding> MeasureRule(RuleId ruleId, AdmissionEffect admissionEffect, Func<ImmutableArray<RuleFinding>> evaluate) =>
            timing.Measure("rule-" + ruleId.Value.ToLowerInvariant(), evaluate,
                findings => findings.Any(finding => (finding.Effect ?? admissionEffect) is AdmissionEffect.Block));
    }

    private static string RenderPlaneObservations(ImmutableArray<Diagnostic> observations)
    {
        if (observations.IsDefaultOrEmpty) return "";
        return IssuedCoordinates.Enabled
            ? IssuedStage.Json(null, observations)
            : JsonSerializer.Serialize(new { diagnostics = observations }) + "\n";
    }

    private static ExplicitCommandResult RenderStage(RuleExecutionOutcome result,
        ImmutableArray<Diagnostic> planeObservations = default, bool reportBlockingFindings = false)
    {
        if (result is RuleExecutionOutcome.InfrastructureFailure failure)
            return new(2, RenderPlaneObservations(planeObservations), failure.Message + "\n");
        var rules = ((RuleExecutionOutcome.Completed)result).Capability;
        var (exit, error) = IssuedCoordinates.Enabled
            ? IssuedStage.Render(rules.Diagnostics, reportBlockingFindings)
            : RenderFindings(rules.Diagnostics, reportBlockingFindings);
        if (IssuedCoordinates.Enabled)
            return new(exit, IssuedStage.Json(rules, planeObservations), error);
        return new(exit, JsonSerializer.Serialize(new
        {
            executed = rules.ExecutedRules.Select(id => id.Value),
            skipped = rules.SkippedRules.Select(id => id.Value),
            deferred = rules.DeferredRules,
            diagnostics = planeObservations.IsDefaultOrEmpty ? rules.Diagnostics : rules.Diagnostics.AddRange(planeObservations),
        }) + "\n", error);
    }

    private static (int Exit, string Error) RenderFindings(
        ImmutableArray<Diagnostic> diagnostics, bool reportBlockingFindings)
    {
        var blocking = diagnostics.Where(d => d.AdmissionEffect is AdmissionEffect.Block
            || d.AdmissionEffect is AdmissionEffect.HumanGate && d.RuleId != RuleId.CreateKnown(22));
        var annotated = diagnostics.Any(d => d.RuleId == RuleId.CreateKnown(22) && d.AdmissionEffect is AdmissionEffect.HumanGate);
        // GitHub Actions can also recognize legacy commands in the middle of a line.
        var error = reportBlockingFindings ? string.Concat(blocking.Select(d => d.Render()
            .ReplaceLineEndings(" ").Replace("##[", @"##\u005B", StringComparison.Ordinal) + "\n")) : "";
        return (blocking.Any() ? 1 : annotated ? 3 : 0, error);
    }

    private static bool Blocked(RuleExecutionOutcome outcome) =>
        outcome is not RuleExecutionOutcome.Completed completed
        || (IssuedCoordinates.Enabled
            ? IssuedStage.Decide(completed.Capability.Diagnostics).Blocked
            : completed.Capability.Diagnostics.Any(diagnostic => diagnostic.AdmissionEffect is AdmissionEffect.Block));

    private static class IssuedStage
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Decision([In] byte[] facts, int count, [Out] int[] selected, int capacity);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int Line(string input, int length, [Out] char[]? output, int capacity);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int WriteJson([In] int[] facts, int count, string text, int length,
            [Out] byte[]? output, int capacity);

        private static readonly Lazy<(Decision Select, Line Format, WriteJson Encode)> Library = new(() =>
        {
            var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
            return (Marshal.GetDelegateForFunctionPointer<Decision>(
                NativeLibrary.GetExport(library, "trureturing_stage_decision_v1")),
                Marshal.GetDelegateForFunctionPointer<Line>(
                    NativeLibrary.GetExport(library, "trureturing_stage_line_v1")),
                Marshal.GetDelegateForFunctionPointer<WriteJson>(
                    NativeLibrary.GetExport(library, "trureturing_stage_json_v1")));
        });

        internal static string Json(CompletedRuleSet? rules, ImmutableArray<Diagnostic> plane)
        {
            // Pass raw UTF-16 by length, including embedded NULs and unpaired surrogates.
            if (plane.IsDefault) plane = [];
            List<int> facts = [rules is null ? 0 : 1, rules?.ExecutedRules.Length ?? 0,
                rules?.SkippedRules.Length ?? 0, rules?.DeferredRules.Length ?? 0,
                rules?.Diagnostics.Length ?? 0, plane.Length];
            var text = new System.Text.StringBuilder();
            if (rules is not null)
            {
                foreach (var id in rules.ExecutedRules) Field(id.Value);
                foreach (var id in rules.SkippedRules) Field(id.Value);
                foreach (var row in rules.DeferredRules)
                {
                    Field(row.RuleId?.Value);
                    Field(row.CaseId?.Value);
                    Field(row.Title);
                }
                foreach (var row in rules.Diagnostics) Finding(row);
            }
            foreach (var row in plane) Finding(row);

            var input = facts.ToArray();
            var values = text.ToString();
            var encode = Library.Value.Encode;
            var size = encode(input, input.Length, values, values.Length, null, 0);
            if (size <= 0) throw new InvalidDataException("invalid native stage JSON length");
            var bytes = new byte[size];
            if (encode(input, input.Length, values, values.Length, bytes, size) != size)
                throw new InvalidDataException("invalid native stage JSON");
            return System.Text.Encoding.UTF8.GetString(bytes);

            void Field(string? value)
            {
                facts.Add(value?.Length ?? -1);
                text.Append(value);
            }

            void Finding(Diagnostic row)
            {
                Field(row.RuleId?.Value);
                Field(row.Title);
                facts.Add((int)row.DisplaySeverity);
                facts.Add((int)row.AdmissionEffect);
                Field(row.Path);
                Field(row.Message);
            }
        }

        internal static (int Exit, bool Blocked, int[] Indices) Decide(ImmutableArray<Diagnostic> diagnostics)
        {
            var facts = diagnostics.Select(static d => d.AdmissionEffect switch
            {
                AdmissionEffect.Block => (byte)1,
                AdmissionEffect.HumanGate => d.RuleId == RuleId.CreateKnown(22) ? (byte)3 : (byte)2,
                _ => (byte)0,
            }).ToArray();
            var indices = new int[facts.Length];
            var code = Library.Value.Select(facts, facts.Length, indices, indices.Length);
            if (code is not (0 or 1 or 3 or 5)) throw new InvalidDataException("invalid native stage decision");
            return (code & 3, (code & 4) != 0, indices);
        }

        internal static (int Exit, string Error) Render(ImmutableArray<Diagnostic> diagnostics, bool report)
        {
            var (exit, _, indices) = Decide(diagnostics);
            if (!report) return (exit, "");
            var error = new System.Text.StringBuilder();
            var previous = -1;
            foreach (var index in indices)
            {
                if (index == -1) break;
                if (index <= previous || index >= diagnostics.Length)
                    throw new InvalidDataException("invalid native stage diagnostic index");
                previous = index;
                var line = diagnostics[index].Render();
                var format = Library.Value.Format;
                var size = format(line, line.Length, null, 0);
                if (size <= 0) throw new InvalidDataException("invalid native stage line length");
                var buffer = new char[size];
                if (format(line, line.Length, buffer, size) != size)
                    throw new InvalidDataException("invalid native stage line");
                error.Append(buffer);
            }
            return (exit, error.ToString());
        }
    }
}
