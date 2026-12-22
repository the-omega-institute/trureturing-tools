using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

public sealed partial class RuleCatalog
{
    // This is a prerequisite subset, never a certificate for the remaining predicates.
    // Its source cores are also called by normal current/delta execution.
    internal RuleExecutionOutcome ExecuteSourcePrerequisite(
        RepositorySnapshot current, ValidatedPolicy policy,
        RepositorySnapshot? baseline, RawChangeSet? changes, RuleEvaluationMeasure? measureRule = null)
    {
        var capacity = RegistrationFor(RuleId.CreateKnown(3));
        var paths = RegistrationFor(RuleId.CreateKnown(15));
        var findings = Evaluate(() => RepositoryRules.CurrentCapacity(current));
        var impact = (Changed: false, Affected: false);
        if (changes is not null)
        {
            if (baseline is null)
                throw new InvalidOperationException("source delta requires a protected snapshot");
            impact = SourceImpact(changes, ProtectedSourceRuleBuildInputs.Read(current));
        }
        var stages = RepositoryRules.SourceStages(changes is not null, capacity.RecheckOnImplementationChange,
            impact.Changed, impact.Affected);
        var plan = IssuedCoordinates.Enabled
            ? IssuedSourcePlan(stages)
            : new SourcePlan([0, .. stages], [capacity.Descriptor.Id, paths.Descriptor.Id],
                ExecutionOrder.Where(id => id != capacity.Descriptor.Id && id != paths.Descriptor.Id).ToImmutableArray());
        ImmutableArray<Diagnostic> diagnostics = [];
        foreach (var stage in plan.Stages)
        {
            diagnostics = diagnostics.AddRange(stage switch
            {
                0 => Stamp(capacity.Descriptor, findings),
                1 => Stamp(capacity.Descriptor, Evaluate(() => RepositoryRules.Capacity(current, baseline!, changes!))),
                2 => RepositoryPathPolicy.Evaluate(current, policy, paths.Descriptor),
                _ => throw new InvalidDataException("unknown source stage"),
            });
        }
        return new RuleExecutionOutcome.Completed(CompletedRuleSet.Create(diagnostics, [], plan.Executed, plan.Skipped));

        ImmutableArray<RuleFinding> Evaluate(Func<ImmutableArray<RuleFinding>> action) =>
            measureRule is null ? action() : measureRule(capacity.Descriptor.Id, capacity.Descriptor.AdmissionEffect, action);
    }

    private sealed record SourcePlan(int[] Stages, ImmutableArray<RuleId> Executed, ImmutableArray<RuleId> Skipped);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SourceCatalog([In] int[] stages, int length, [In] byte[] priority, int count,
        [Out] int[] output, int capacity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StampFinding(int severity, int effect, int findingEffect, [Out] int[] output);

    private static readonly Lazy<(SourceCatalog Plan, StampFinding Stamp)> IssuedCatalog = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return (Marshal.GetDelegateForFunctionPointer<SourceCatalog>(
            NativeLibrary.GetExport(library, "trureturing_source_catalog_v1")),
            Marshal.GetDelegateForFunctionPointer<StampFinding>(
            NativeLibrary.GetExport(library, "trureturing_stamp_v1")));
    });

    private static SourcePlan IssuedSourcePlan(int[] stages)
    {
        var priority = ExecutionOrder.Select(id =>
            byte.Parse(id.Value.AsSpan(3), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        // The plan prefixes the installed stages with current stamping, then two executed IDs and the skips.
        var executed = stages.Length + 1;
        var skipped = executed + 2;
        var output = new int[skipped + priority.Length];
        var used = IssuedCatalog.Value.Plan(stages, stages.Length, priority, priority.Length, output, output.Length);
        if (used < skipped || used > output.Length)
            throw new InvalidDataException("invalid native source plan");
        return new(output[..executed],
            output[executed..skipped].Select(RuleId.CreateKnown).ToImmutableArray(),
            output[skipped..used].Select(RuleId.CreateKnown).ToImmutableArray());
    }

    private static Diagnostic IssuedDiagnostic(RuleDescriptor descriptor, RuleFinding finding)
    {
        var output = new int[2];
        if (IssuedCatalog.Value.Stamp((int)descriptor.DisplaySeverity, (int)descriptor.AdmissionEffect,
                finding.Effect is { } effect ? (int)effect : -1, output) != 0)
            throw new InvalidDataException("invalid native finding metadata");
        return new(descriptor.Id, descriptor.Title, (DisplaySeverity)output[0], (AdmissionEffect)output[1],
            finding.Path, finding.Message);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint AccumulateImpact(string path, int length, uint previous, uint registered);

    private static readonly Lazy<AccumulateImpact> InstalledImpact = new(() =>
        Marshal.GetDelegateForFunctionPointer<AccumulateImpact>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_source_impact_v1")));

    private static (bool Changed, bool Affected) SourceImpact(RawChangeSet changes, IReadOnlySet<string> inputs)
    {
        if (!IssuedCoordinates.Enabled)
            return (BaseFactImpact.RuleImplementationChanged(changes, inputs), RepositoryRules.CapacityAffected(changes));

        var accumulate = InstalledImpact.Value;
        uint mask = 0;
        foreach (var path in changes.Paths)
        {
            mask = accumulate(path.Value, path.Value.Length, mask, inputs.Contains(path.Value) ? 1u : 0u);
            if (mask > 3) throw new InvalidDataException("invalid native source impact");
        }
        return ((mask & 1) != 0, (mask & 2) != 0);
    }
}
