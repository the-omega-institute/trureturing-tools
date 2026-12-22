using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    // Present byte changes and first pins share the protected-base delta source.
    // Rename/copy destinations have their own candidate path and are included.
    internal static IEnumerable<RepoPath> ChangedOrFirstPinD5Modules(DeltaRuleContext context) =>
        context.Changes.Paths.Select(path =>
                FrozenStatePath.TryToModulePath(path.Value, out var module)
                    ? !context.Baseline.Files.ContainsKey(path) && context.Current.Files.ContainsKey(path)
                        ? module : default
                    : IsPresentByteChangedD5Module(context, path) ? path : default)
            .OfType<RepoPath>()
            .Where(path => path.Value is { } value && value.StartsWith("D5/", StringComparison.Ordinal)
                && value.EndsWith(".lean", StringComparison.Ordinal) && context.Current.Files.ContainsKey(path))
            .Distinct().OrderBy(path => path.Value, StringComparer.Ordinal);

    internal static bool IsPresentByteChangedD5Module(DeltaRuleContext context, RepoPath path) =>
        path.Value.StartsWith("D5/", StringComparison.Ordinal)
        && path.Value.EndsWith(".lean", StringComparison.Ordinal)
        && context.Current.Files.TryGetValue(path, out var current)
        && (!context.Baseline.Files.TryGetValue(path, out var baseline)
            || !current.RawBytes.AsSpan().SequenceEqual(baseline.RawBytes.AsSpan()));

    private static bool ManagedLean(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? IssuedImports.AppliesTo(artifact.Path)
            : LeanClosureValidator.IsManagedLean(artifact.Path.Value);

    private static bool ReportLean(RepositoryFile artifact, RuleApplicabilityContext context) =>
        LeanClosureValidator.IsReportLean(artifact.Path.Value);

    private static bool CapacityScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        !artifact.Path.Value.StartsWith("docs/develop/", StringComparison.Ordinal)
        && artifact.Path.Value != "lake-manifest.json"
        && artifact.Path.Value != "Meta/BACKFILL.yaml";

    private static bool Formal(RepositoryFile artifact, RuleApplicabilityContext context) =>
        artifact.Path.Value.StartsWith("D5/", StringComparison.Ordinal)
        && artifact.Path.Value.EndsWith(".lean", StringComparison.Ordinal);

    private static bool StatusScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IsStatusScope(artifact.Path.Value);

    private static bool RepositoryScoped(RepositoryFile artifact, RuleApplicabilityContext context) => false;

    private static bool HeartsScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? IssuedHeartsDelta.Scoped(artifact.Path)
            : artifact.Path.Value == HeartsPath || FrozenStatePath.IsUnderRoot(artifact.Path.Value);

    private static bool GeneralSource(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? IssuedGenerality.AppliesTo(artifact)
            : Formal(artifact, context)
                && TryHeader(artifact.Text, out var header)
                && header.Generality == "G";

    private static bool DomainScoped(RepositoryFile artifact, RuleApplicabilityContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedDomains.AppliesTo(artifact.Path);
        var parts = artifact.Path.Value.Split('/');
        return parts.Length >= 4 && parts[0] == "D5" && IsStratum(parts[1])
            || parts.Length >= 5
                && parts[0] is "Blueprint" or "Evidence"
                && parts[1] == "D5"
                && IsStratum(parts[2]);
    }

    private static bool ToolchainScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        artifact.Path.Value is "global.json" or "lean-toolchain" or "lakefile.toml" or "lake-manifest.json"
        || artifact.Path.Value.StartsWith("Directory.Build.", StringComparison.Ordinal)
        || artifact.Path.Value.StartsWith("Directory.Packages.", StringComparison.Ordinal)
        || artifact.Path.Value.EndsWith(".csproj", StringComparison.Ordinal)
        || artifact.Path.Value.EndsWith("packages.lock.json", StringComparison.Ordinal);

    private static bool AllArtifacts(RepositoryFile artifact, RuleApplicabilityContext context) =>
        !HistoricalTheoryPaths.IsAuxiliaryData(artifact.Path);

    private static bool LiteratureScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        artifact.Path.Value == "Library/queries.yaml";

    private static bool AnchorReferenceScoped(
        RepositoryFile artifact,
        RuleApplicabilityContext context) =>
        Formal(artifact, context)
        || LiteratureScoped(artifact, context);

    private static bool StructuredOrChronicle(
        RepositoryFile artifact,
        RuleApplicabilityContext context) =>
        !HistoricalTheoryPaths.IsAuxiliaryData(artifact.Path)
        && (IssuedCoordinates.Enabled
            ? IssuedLedger.Route(artifact.Path.Value, false) != LedgerRoute.Other
            : artifact.Path.Value.EndsWith(".json", StringComparison.Ordinal)
                || artifact.Path.Value.EndsWith(".yaml", StringComparison.Ordinal)
                || artifact.Path.Value.EndsWith(".yml", StringComparison.Ordinal)
                || artifact.Path.Value.StartsWith("Chronicle/", StringComparison.Ordinal));

    private static bool InstantiationScoped(
        RepositoryFile artifact,
        RuleApplicabilityContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedInstantiation.AppliesTo(artifact.Path);
        var parts = artifact.Path.Value.Split('/');
        var theory = parts.Length > 1 && parts[0] is "Blueprint" or "Evidence"
            ? parts[1]
            : parts[0];
        return theory is "Metallic" or "Moduli"
            || theory.Length > 1 && theory[0] == 'D' && theory != "D5" && theory[1..].All(char.IsDigit);
    }

    private static bool BootstrapScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        BootstrapGate.IsProtected(artifact.Path);

    private static bool ScribeDefinitionScoped(
        RepositoryFile artifact,
        RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? IssuedDescribe.AppliesTo(artifact.Path)
            : artifact.Path.Value.StartsWith("Blueprint/", StringComparison.Ordinal)
                && artifact.Path.Value.EndsWith(".scribe.cs", StringComparison.Ordinal);
}

internal static class IssuedDescribe
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Emit(nint message, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Evaluate([In] nint[] fields, [In] int[] lengths, int count,
        int required, int failed, Emit? emit);

    private static readonly Lazy<Evaluate> Rule = new(() =>
        Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_describe_latex_v1")));

    internal static bool AppliesTo(RepoPath path) =>
        Invoke([path.Value], false, false, null) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native Describe scope"),
        };

    internal static ImmutableArray<RuleFinding> Findings(VerifiedScribeEmissions emissions)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var item in emissions.DescribeLatexRecords)
        {
            // Keep the shared validator and its exception for invalid kinds.
            var required = ScribeDescribeContract.RequiresLatex(item.Kind);
            ExceptionDispatchInfo? failure = null;
            var before = findings.Count;
            var result = Invoke([item.NodeId, item.FormulaProvenance ?? string.Empty],
                required, item.ProjectionFailureReason is not null, Add);
            failure?.Throw();
            if (result is not (0 or 1) || result != findings.Count - before)
                throw new InvalidDataException("invalid native Describe result");

            int Add(nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    if (message == 0 || length < 0 || findings.Count != before)
                        throw new InvalidDataException("invalid native Describe finding");
                    findings.Add(new RuleFinding(item.DefinitionPath,
                        Marshal.PtrToStringUni(message, length), AdmissionEffect.Block));
                    return 0;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
        return findings.ToImmutable();
    }

    private static int Invoke(string[] fields, bool required, bool failed, Emit? emit)
    {
        var lengths = fields.Select(field => field.Length).ToArray();
        return IssuedPaths.WithPointers(fields, pointers =>
            Rule.Value(pointers, lengths, fields.Length, required ? 1 : 0, failed ? 1 : 0, emit));
    }
}

internal static class IssuedDomains
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Emit(int index, nint message, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Evaluate([In] nint[] names, [In] int[] lengths, int total, int files, Emit? emit);

    private static readonly Lazy<Evaluate> Rule = new(() =>
        Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_controlled_domains_v1")));

    internal static bool AppliesTo(RepoPath path) => Invoke([path.Value], 1, null) == 1;

    internal static ImmutableArray<RuleFinding> Findings(CurrentRuleContext context)
    {
        // The validated policy has unique names. Keep the original iteration
        // order and the enum's exact spelling after the snapshot path table.
        var names = context.Current.Files.Keys.Select(path => path.Value).ToList();
        var files = names.Count;
        foreach (var entry in context.Policy.Domains)
        {
            names.Add(entry.Key.Value);
            names.Add(entry.Value.ToString());
        }
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        ExceptionDispatchInfo? failure = null;
        var result = Invoke(names, files, Add);
        failure?.Throw();
        if (result != findings.Count) throw new InvalidDataException("invalid native domain result");
        return findings.ToImmutable();

        int Add(int index, nint message, int length)
        {
            if (failure is not null) return -1;
            try
            {
                if ((uint)index >= (uint)files || length < 0 || message == 0)
                    throw new InvalidDataException("invalid native domain finding");
                findings.Add(new RuleFinding(names[index], Marshal.PtrToStringUni(message, length)));
                return 0;
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                return -1;
            }
        }
    }

    private static int Invoke(IReadOnlyList<string> names, int files, Emit? emit)
    {
        var lengths = names.Select(name => name.Length).ToArray();
        var result = IssuedPaths.WithPointers(names, pointers =>
            Rule.Value(pointers, lengths, names.Count, files, emit));
        if (emit is null && result is not (0 or 1))
            throw new InvalidDataException("invalid native domain scope");
        return result;
    }
}
