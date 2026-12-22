using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private static ImmutableArray<RuleFinding> ScribeNarrativeProvenance(DeltaRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedNarrative.Findings(context);

        // Keep this local: IsBaseFactAffected includes every file when the judge changes.
        var paths = context.Changes.Paths
            .Where(path => IsBlueprintPath(path.Value, ".scribe.cs") && context.Current.Files.ContainsKey(path))
            .ToImmutableArray();
        var moves = ScribeNarrativeMoves(context);
        return paths.Where(path => !moves.Contains(path))
            .SelectMany(path => ScribeNarrativeScanner.Scan(context.Current.Files[path].Text)
                .Select(finding => new RuleFinding(path.Value, finding.Message)))
            .ToImmutableArray();
    }

    private static ImmutableHashSet<RepoPath> ScribeNarrativeMoves(DeltaRuleContext context)
    {
        var comparer = new ScribeNarrativeByteComparer();
        var deleted = context.Changes.Entries
            .Where(entry => entry.Kind is RawChangeKind.Deleted
                && IsBlueprintPath(entry.Path.Value, ".scribe.cs")
                && context.Baseline.Files.ContainsKey(entry.Path))
            .GroupBy(entry => context.Baseline.Files[entry.Path].RawBytes, comparer)
            .ToDictionary(group => group.Key, group => group.Count(), comparer);
        // Ambiguous equal-byte groups are judged in full, including one deletion and two adds.
        return context.Changes.Entries
            .Where(entry => entry.Kind is RawChangeKind.Added
                && IsBlueprintPath(entry.Path.Value, ".scribe.cs")
                && context.Current.Files.ContainsKey(entry.Path))
            .GroupBy(entry => context.Current.Files[entry.Path].RawBytes, comparer)
            .Where(group => group.Count() == 1 && deleted.GetValueOrDefault(group.Key) == 1)
            .Select(group => group.Single().Path)
            .ToImmutableHashSet();
    }

    private sealed class ScribeNarrativeByteComparer : IEqualityComparer<ImmutableArray<byte>>
    {
        public bool Equals(ImmutableArray<byte> left, ImmutableArray<byte> right) =>
            left.AsSpan().SequenceEqual(right.AsSpan());

        public int GetHashCode(ImmutableArray<byte> bytes)
        {
            var hash = new HashCode();
            hash.AddBytes(bytes.AsSpan());
            return hash.ToHashCode();
        }
    }

    private static class IssuedNarrative
    {
        private enum Pass { Affected, Delta }
        private enum Step { Path, Current, DeletedBytes, AddedBytes, Scan }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index, out nint data, out int kind);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass mode, int count, Exchange exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_scribe_narrative_v1")));

        internal static bool Affected(DeltaRuleContext context) => Run(Pass.Affected, context, null);

        internal static ImmutableArray<RuleFinding> Findings(DeltaRuleContext context)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            Run(Pass.Delta, context, findings);
            return findings.ToImmutable();
        }

        private static bool Run(Pass mode, DeltaRuleContext context, ImmutableArray<RuleFinding>.Builder? findings)
        {
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            try
            {
                var result = Rule.Value(mode, context.Changes.Paths.Length, Respond);
                failure?.Throw();
                return result switch
                {
                    0 => false,
                    1 when mode == Pass.Affected => true,
                    _ => throw new InvalidDataException("invalid native Scribe narrative result"),
                };
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }

            int Respond(Step step, int index, out nint data, out int kind)
            {
                data = 0;
                kind = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    var path = context.Changes.Paths[index];
                    switch (step)
                    {
                        case Step.Path:
                            pin = GCHandle.Alloc(path.Value, GCHandleType.Pinned);
                            data = pin.AddrOfPinnedObject();
                            return path.Value.Length;
                        case Step.Current:
                            kind = (int)context.Changes.Entries[index].Kind;
                            return context.Current.Files.ContainsKey(path) ? 1 : 0;
                        case Step.DeletedBytes:
                        case Step.AddedBytes:
                            var files = step == Step.DeletedBytes ? context.Baseline.Files : context.Current.Files;
                            if (!files.ContainsKey(path)) return -1;
                            var bytes = ImmutableCollectionsMarshal.AsArray(files[path].RawBytes);
                            if (bytes is null || bytes.Length == 0) return 0;
                            pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                            data = pin.AddrOfPinnedObject();
                            return bytes.Length;
                        case Step.Scan:
                            foreach (var finding in ScribeNarrativeScanner.Scan(context.Current.Files[path].Text))
                                findings!.Add(new RuleFinding(path.Value, finding.Message));
                            return 0;
                        default:
                            throw new InvalidDataException("invalid native Scribe narrative query");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }
        }
    }
}
