using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    internal const string AxiomDebtPath = "D5/X_Assumptions/AxiomDebt.lean";

    private static ImmutableArray<RuleFinding> Axioms(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedProofFindings.Read(20, context);
        var report = context.Lean.Report;
        if (report.IsScoped && report.Files.Count > 0 && context.Current.TryGetFile(AxiomDebtPath, out var debt)
            && !report.Files.ContainsKey(debt.Path))
            throw new InvalidDataException("scoped Lean evidence is missing the registered axiom owner " + AxiomDebtPath);
        return Axioms(report);
    }

    internal static ImmutableArray<RuleFinding> Axioms(LeanAxiomReport lean)
    {
        var registered = ImmutableHashSet<string>.Empty;
        if (RepoPath.TryCreate(AxiomDebtPath, out var debtRepoPath)
            && lean.Files.TryGetValue(debtRepoPath, out var debt))
        {
            registered = debt.Declarations
                .Where(static declaration => declaration.Kind == "axiom")
                .Select(static declaration => declaration.Name)
                .ToImmutableHashSet(StringComparer.Ordinal);
        }

        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, report) in lean.Files)
        {
            if (!string.IsNullOrEmpty(report.Error))
            {
                findings.Add(new RuleFinding(path.Value, $"Lean environment inspection failed: {report.Error}"));
                continue;
            }

            var direct = report.Declarations
                .Where(static declaration => declaration.Kind == "axiom")
                .Select(static declaration => declaration.Name)
                .ToImmutableHashSet(StringComparer.Ordinal);
            if (path.Value != AxiomDebtPath && direct.Count > 0)
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    "axiom declarations are confined to AxiomDebt.lean: "
                    + string.Join(", ", direct.Order(StringComparer.Ordinal))));
            }

            var extra = report.Declarations
                .SelectMany(static declaration => declaration.Axioms)
                .Where(axiom => axiom != "sorryAx"
                    && !direct.Contains(axiom)
                    && !registered.Contains(axiom)
                    && !LeanAxiomFacts.IsStandard(axiom))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (extra.Length > 0)
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    "unregistered transitive axiom closure: " + string.Join(", ", extra)));
            }
        }

        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> Instantiation(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedInstantiation.Findings(context.Current);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var path in context.Current.Files.Keys)
        {
            var parts = path.Value.Split('/');
            var theory = parts.Length > 1 && (parts[0] is "Blueprint" or "Evidence")
                ? parts[1]
                : parts[0];
            if (theory is "Metallic" or "Moduli"
                || theory.Length > 1 && theory[0] == 'D' && theory != "D5" && theory[1..].All(char.IsDigit))
            {
                findings.Add(new RuleFinding(path.Value, $"{theory} 未实例化(压力未至,D5-T0009)"));
            }
        }

        return findings.ToImmutable();
    }

    private static class IssuedInstantiation
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Digit(ushort unit);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Emit(int index, nint message, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate([In] nint[] paths, [In] int[] sizes, int count, Digit digit, Emit? emit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_instantiation_v1")));

        internal static bool AppliesTo(RepoPath path) => Run([path.Value], null) == 1;

        internal static ImmutableArray<RuleFinding> Findings(RepositorySnapshot snapshot)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            Run(snapshot.Files.Keys.Select(path => path.Value).ToArray(), findings);
            return findings.ToImmutable();
        }

        private static int Run(string[] names, ImmutableArray<RuleFinding>.Builder? findings)
        {
            var sizes = names.Select(name => name.Length).ToArray();
            ExceptionDispatchInfo? failure = null;
            var count = IssuedPaths.WithPointers(names, pointers =>
                Rule.Value(pointers, sizes, names.Length, static unit => char.IsDigit((char)unit) ? 1 : 0,
                    findings is null ? null : Add));
            failure?.Throw();
            if (count < 0 || count > names.Length || findings is not null && count != findings.Count)
                throw new InvalidDataException("invalid native instantiation result");
            return count;

            int Add(int index, nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    findings!.Add(new RuleFinding(names[index], Marshal.PtrToStringUni(message, length)));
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

    private static ImmutableArray<RuleFinding> Bootstrap(DeltaRuleContext context) =>
        IssuedCoordinates.Enabled ? BootstrapGate.Findings(context.Changes) :
        context.Changes.Paths
            .Where(BootstrapGate.IsProtected)
            .Select(static path => new RuleFinding(path.Value, BootstrapGate.ProtectedSurfaceMessage))
            .ToImmutableArray();
}
