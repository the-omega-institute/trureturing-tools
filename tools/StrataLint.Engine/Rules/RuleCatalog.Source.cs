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
        var diagnostics = Stamp(capacity.Descriptor, findings);
        foreach (var stage in stages)
        {
            diagnostics = diagnostics.AddRange(stage switch
            {
                1 => Stamp(capacity.Descriptor, Evaluate(() => RepositoryRules.Capacity(current, baseline!, changes!))),
                2 => RepositoryPathPolicy.Evaluate(current, policy, paths.Descriptor),
                _ => throw new InvalidDataException("unknown source stage"),
            });
        }
        return new RuleExecutionOutcome.Completed(CompletedRuleSet.Create(diagnostics, [],
            [capacity.Descriptor.Id, paths.Descriptor.Id],
            ExecutionOrder.Where(id => id != capacity.Descriptor.Id && id != paths.Descriptor.Id).ToImmutableArray()));

        ImmutableArray<RuleFinding> Evaluate(Func<ImmutableArray<RuleFinding>> action) =>
            measureRule is null ? action() : measureRule(capacity.Descriptor.Id, capacity.Descriptor.AdmissionEffect, action);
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
