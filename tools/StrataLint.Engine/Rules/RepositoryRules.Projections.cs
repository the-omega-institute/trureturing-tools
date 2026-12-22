using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private const string BlueprintPrefix = "Blueprint/";
    private const string MissingBlueprintSource = "Blueprint markdown has no matching .scribe.cs source";
    private const string MissingBlueprintProjection = "Blueprint Scribe source has no matching .md projection";

    // This compares path stems only. It protects the source/projection skeleton,
    // never Markdown bytes, provenance, freshness, or history.
    private static ImmutableArray<RuleFinding> BlueprintProjectionSkeleton(
        CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedBlueprintStems.Findings(context.Current, null);
        var markdown = context.Current.Files.Keys
            .Where(static path => IsBlueprintPath(path.Value, ".md"))
            .Select(static path => path.Value[..^".md".Length])
            .ToHashSet(StringComparer.Ordinal);
        var scribeSources = context.Current.Files.Keys
            .Where(static path => IsBlueprintPath(path.Value, ".scribe.cs"))
            .Select(static path => path.Value[..^".scribe.cs".Length])
            .ToHashSet(StringComparer.Ordinal);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        findings.AddRange(markdown
            .Except(scribeSources, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(static stem => new RuleFinding(stem + ".md", MissingBlueprintSource)));
        findings.AddRange(scribeSources
            .Except(markdown, StringComparer.Ordinal)
            .Where(stem => !BootstrapGate.IsProtected(RepoPath.CreateKnown(stem + ".scribe.cs")))
            .Order(StringComparer.Ordinal)
            .Select(static stem => new RuleFinding(stem + ".scribe.cs", MissingBlueprintProjection)));
        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> ProtectedBlueprintSkeleton(DeltaRuleContext context) =>
        IssuedCoordinates.Enabled ? IssuedBlueprintStems.Findings(context.Current, context) :
        context.Current.Files.Keys
            .Where(path => IsBlueprintPath(path.Value, ".scribe.cs") && BootstrapGate.IsProtected(path))
            .Where(path => BlueprintStemAffected(context, path.Value[..^".scribe.cs".Length]))
            .Where(path => !context.Current.TryGetFile(path.Value[..^".scribe.cs".Length] + ".md", out _))
            .Where(path => !IsProtectedCandidateOnlyScribeGrowth(context, path.Value))
            .Select(static path => new RuleFinding(path.Value, MissingBlueprintProjection))
            .ToImmutableArray();

    private static bool BlueprintStemAffected(DeltaRuleContext context, string stem) =>
        context.IsBaseFactAffected(stem + ".md")
        || context.IsBaseFactAffected(stem + ".scribe.cs");

    private static bool IsProtectedCandidateOnlyScribeGrowth(
        DeltaRuleContext context,
        string path) =>
        !context.Baseline.TryGetFile(path, out _)
        && context.Changes.Paths.Any(changed => changed.Value == path)
        && RepoPath.TryCreate(path, out var repoPath)
        && BootstrapGate.IsProtected(repoPath);

    private static bool IsBlueprintPath(string path, string suffix) =>
        path.StartsWith(BlueprintPrefix, StringComparison.Ordinal)
        && path.EndsWith(suffix, StringComparison.Ordinal);

    private static class IssuedBlueprintStems
    {
        private enum Pass { Affected, Current, Delta }
        private enum Step
        {
            Protected, MarkdownAffected, SourceAffected, Paired, InBaseline,
            Changed, ProtectedGrowth, MissingSource, MissingProjection,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index, int stemLength);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass mode, [In] nint[] names, [In] int[] sizes, int count, Exchange exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_blueprint_stems_v1")));

        internal static bool Affected(RawChangeSet changes) =>
            Run(Pass.Affected, changes.Paths, null, null);

        internal static ImmutableArray<RuleFinding> Findings(RepositorySnapshot current, DeltaRuleContext? delta)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            Run(delta is null ? Pass.Current : Pass.Delta, current.Files.Keys.ToArray(), delta, findings);
            return findings.ToImmutable();
        }

        private static bool Run(Pass mode, IReadOnlyList<RepoPath> paths, DeltaRuleContext? delta,
            ImmutableArray<RuleFinding>.Builder? findings)
        {
            var names = paths.Select(path => path.Value).ToArray();
            var sizes = names.Select(name => name.Length).ToArray();
            ExceptionDispatchInfo? failure = null;
            var status = IssuedPaths.WithPointers(names, pointers =>
                Rule.Value(mode, pointers, sizes, names.Length, Respond));
            failure?.Throw();
            return status switch
            {
                0 => false,
                1 when mode == Pass.Affected => true,
                _ => throw new InvalidDataException("invalid native Blueprint skeleton result"),
            };

            // Rust orders the queries. Keep snapshot lookup, base-fact impact
            // and the shared protection registry on their existing entry points.
            int Respond(Step step, int index, int stemLength)
            {
                if (failure is not null) return -1;
                try
                {
                    var name = names[index];
                    string Markdown() => name[..stemLength] + ".md";
                    if (step is Step.MissingSource or Step.MissingProjection)
                    {
                        findings!.Add(new RuleFinding(name,
                            step == Step.MissingSource ? MissingBlueprintSource : MissingBlueprintProjection));
                        return 0;
                    }
                    var hit = step switch
                    {
                        Step.Protected => BootstrapGate.IsProtected(
                            mode == Pass.Current ? RepoPath.CreateKnown(name) : paths[index]),
                        Step.MarkdownAffected => delta!.IsBaseFactAffected(Markdown()),
                        Step.SourceAffected => delta!.IsBaseFactAffected(name),
                        Step.Paired => delta!.Current.TryGetFile(Markdown(), out _),
                        Step.InBaseline => delta!.Baseline.TryGetFile(name, out _),
                        Step.Changed => delta!.Changes.Paths.Any(path => path.Value == name),
                        Step.ProtectedGrowth => RepoPath.TryCreate(name, out var path) && BootstrapGate.IsProtected(path),
                        _ => throw new InvalidDataException("invalid native Blueprint skeleton query"),
                    };
                    return hit ? 1 : 0;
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
