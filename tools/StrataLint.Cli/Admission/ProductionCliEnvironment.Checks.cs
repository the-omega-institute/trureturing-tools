using System.Collections.Immutable;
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

    private static string RenderPlaneObservations(ImmutableArray<Diagnostic> observations) =>
        observations.IsDefaultOrEmpty ? "" : JsonSerializer.Serialize(new { diagnostics = observations }) + "\n";

    private static ExplicitCommandResult RenderStage(RuleExecutionOutcome result,
        ImmutableArray<Diagnostic> planeObservations = default, bool reportBlockingFindings = false)
    {
        if (result is RuleExecutionOutcome.InfrastructureFailure failure)
            return new(2, RenderPlaneObservations(planeObservations), failure.Message + "\n");
        var rules = ((RuleExecutionOutcome.Completed)result).Capability;
        var blocking = rules.Diagnostics.Where(d => d.AdmissionEffect is AdmissionEffect.Block
            || d.AdmissionEffect is AdmissionEffect.HumanGate && d.RuleId != RuleId.CreateKnown(22));
        var annotated = rules.Diagnostics.Any(d => d.RuleId == RuleId.CreateKnown(22) && d.AdmissionEffect is AdmissionEffect.HumanGate);
        // GitHub Actions can also recognize legacy commands in the middle of a line.
        var error = reportBlockingFindings ? string.Concat(blocking.Select(d => d.Render()
            .ReplaceLineEndings(" ").Replace("##[", @"##\u005B", StringComparison.Ordinal) + "\n")) : "";
        return new(blocking.Any() ? 1 : annotated ? 3 : 0, JsonSerializer.Serialize(new
        {
            executed = rules.ExecutedRules.Select(id => id.Value),
            skipped = rules.SkippedRules.Select(id => id.Value),
            deferred = rules.DeferredRules,
            diagnostics = planeObservations.IsDefaultOrEmpty ? rules.Diagnostics : rules.Diagnostics.AddRange(planeObservations),
        }) + "\n", error);
    }

    private static bool Blocked(RuleExecutionOutcome outcome) =>
        outcome is not RuleExecutionOutcome.Completed completed
        || completed.Capability.Diagnostics.Any(diagnostic => diagnostic.AdmissionEffect is AdmissionEffect.Block);
}
