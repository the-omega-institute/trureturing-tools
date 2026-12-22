using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

// SL-034 observes newly added closed modules whose freezing is still pending.
// Baseline modules are outside this delta, and pending freezing never blocks admission.
internal static class ModuleStateGateRule
{
    internal static bool IsApplicable(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? Issued.AppliesTo(artifact.Path.Value) : IsD5Lean(artifact.Path.Value);

    internal static bool IsAffectedBy(DeltaRuleContext context) =>
        IssuedCoordinates.Enabled ? Issued.Run(context) :
        context.Changes.Entries.Any(change => IsCandidateAddition(context, change));

    internal static ImmutableArray<RuleFinding> Evaluate(DeltaRuleContext context)
    {
        var states = LeanTruthStates.Resolve(context.Current, context.Lean);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        if (IssuedCoordinates.Enabled)
        {
            Issued.Run(context, states, findings);
            return findings.ToImmutable();
        }

        foreach (var change in context.Changes.Entries
                     .Where(change => IsCandidateAddition(context, change))
                     .OrderBy(static change => change.Path.Value, StringComparer.Ordinal))
        {
            if (change.Path.Value.StartsWith("D5/X_Frontier/", StringComparison.Ordinal)
                || !states.TryGetValue(change.Path, out var state)
                || state is not TruthState.Closed)
            {
                continue;
            }

            if (!FrozenStatePath.TryFromModulePath(change.Path, out var statePath))
            {
                findings.Add(Invalid(change.Path));
                continue;
            }

            if (!context.Current.Files.ContainsKey(statePath))
            {
                findings.Add(Missing(change.Path, statePath));
            }
        }

        return findings.ToImmutable();
    }

    private static RuleFinding Invalid(RepoPath path) => new(
        path.Value,
        $"MODULE_STATE_INPUT_INVALID module={path.Value}: "
        + "path does not encode a canonical repository Lean module",
        AdmissionEffect.Observe);

    private static RuleFinding Missing(RepoPath path, RepoPath statePath) => new(
        path.Value,
        $"MODULE_STATE_MISSING module={path.Value}: "
        + $"Closed module has no {statePath.Value}");

    private static bool IsCandidateAddition(DeltaRuleContext context, RawChange change) =>
        change.Kind is RawChangeKind.Added
        && IsD5Lean(change.Path.Value)
        && context.Current.Files.ContainsKey(change.Path)
        && !context.Baseline.Files.ContainsKey(change.Path);

    private static bool IsD5Lean(string path) =>
        path.StartsWith("D5/", StringComparison.Ordinal)
        && path.EndsWith(".lean", StringComparison.Ordinal);

    private static class Issued
    {
        private enum Pass { Scope, Affected, Evaluate }
        private enum Step { Added, Current, Baseline, State, Canonical, Present, Invalid, Missing }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass pass, [In] nint[] names, [In] int[] sizes, int count, Exchange? exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_module_state_v1")));

        internal static bool AppliesTo(string path) =>
            IssuedPaths.WithPointers([path], names =>
                Rule.Value(Pass.Scope, names, [path.Length], 1, null)) switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("invalid native module state scope"),
            };

        internal static bool Run(DeltaRuleContext context,
            ImmutableDictionary<RepoPath, TruthState>? states = null,
            ImmutableArray<RuleFinding>.Builder? findings = null)
        {
            var pass = states is null ? Pass.Affected : Pass.Evaluate;
            var changes = context.Changes.Entries;
            var names = changes.Select(static change => change.Path.Value).ToArray();
            var sizes = names.Select(static name => name.Length).ToArray();
            ExceptionDispatchInfo? failure = null;
            RepoPath? statePath = null;
            var result = IssuedPaths.WithPointers(names, pointers =>
                Rule.Value(pass, pointers, sizes, names.Length, Respond));
            failure?.Throw();
            return result switch
            {
                0 => false,
                1 when pass == Pass.Affected => true,
                _ => throw new InvalidDataException("invalid native module state result"),
            };

            // Rust completes one module before requesting the next canonical path.
            int Respond(Step step, int index)
            {
                if (failure is not null) return -1;
                try
                {
                    var change = changes[index];
                    var path = change.Path;
                    switch (step)
                    {
                        case Step.Added: return change.Kind == RawChangeKind.Added ? 1 : 0;
                        case Step.Current: return context.Current.Files.ContainsKey(path) ? 1 : 0;
                        case Step.Baseline: return context.Baseline.Files.ContainsKey(path) ? 1 : 0;
                        case Step.State:
                            return states!.TryGetValue(path, out var state)
                                ? state is TruthState.Closed ? 0 : 1
                                : 4;
                        case Step.Canonical: return FrozenStatePath.TryFromModulePath(path, out statePath) ? 1 : 0;
                        case Step.Present: return context.Current.Files.ContainsKey(statePath!) ? 1 : 0;
                        case Step.Invalid:
                            findings!.Add(Invalid(path));
                            return 0;
                        case Step.Missing:
                            findings!.Add(Missing(path, statePath!));
                            return 0;
                        default: throw new InvalidDataException("invalid native module state query");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }
}
