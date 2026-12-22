using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private static ImmutableArray<RuleFinding> ScribeLegacyConstructorBudget(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedConstructorBudget.Read(context.Current);
        var paths = context.Current.Files.Keys
            .Where(static path => IsBlueprintPath(path.Value, ".scribe.cs"))
            .ToImmutableArray();
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();

        foreach (var path in paths.Where(path => context.Current.Files.ContainsKey(path)))
        {
            var current = ScribeLegacyConstructorScanner.Count(context.Current.Files[path].Text);
            foreach (var kind in Enum.GetValues<ScribeLegacyConstructor>())
            {
                if (current[kind] > 0)
                {
                    findings.Add(new RuleFinding(
                        path.Value,
                        $"legacy Scribe constructor {kind} is present {current[kind]} time(s); the Scribe migration retired it; use the report-derived interface"));
                }
            }
        }
        return findings.ToImmutable();
    }

    private static class IssuedConstructorBudget
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Scan(int index, nint counts, int width);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Emit(int index, nint message, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate([In] nint[] names, [In] int[] lengths, int total, int files, Scan scan, Emit emit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_constructor_budget_v1")));

        internal static ImmutableArray<RuleFinding> Read(RepositorySnapshot snapshot)
        {
            var paths = snapshot.Files.Keys.ToArray();
            var kinds = Enum.GetValues<ScribeLegacyConstructor>();
            var names = paths.Select(path => path.Value).Concat(kinds.Select(kind => kind.ToString())).ToArray();
            var lengths = names.Select(name => name.Length).ToArray();
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            ExceptionDispatchInfo? failure = null;
            var result = IssuedPaths.WithPointers(names, pointers =>
                Rule.Value(pointers, lengths, names.Length, paths.Length, Parse, Add));
            failure?.Throw();
            if (result != findings.Count) throw new InvalidDataException("invalid native constructor budget result");
            return findings.ToImmutable();

            // Keep the membership probe separate from the indexer. Only a
            // selected, present path may force lazy UTF-8 decoding and Roslyn.
            int Parse(int index, nint counts, int width)
            {
                if (failure is not null) return -1;
                try
                {
                    if ((uint)index >= (uint)paths.Length || counts == 0 || width != kinds.Length)
                        throw new InvalidDataException("invalid native constructor budget query");
                    var path = paths[index];
                    if (!snapshot.Files.ContainsKey(path)) return 0;
                    var current = ScribeLegacyConstructorScanner.Count(snapshot.Files[path].Text);
                    Marshal.Copy(Array.ConvertAll(kinds, kind => current[kind]), 0, counts, width);
                    return 1;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }

            int Add(int index, nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    if ((uint)index >= (uint)paths.Length || message == 0 || length < 0)
                        throw new InvalidDataException("invalid native constructor budget finding");
                    findings.Add(new RuleFinding(paths[index].Value, Marshal.PtrToStringUni(message, length)));
                    return 0;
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
