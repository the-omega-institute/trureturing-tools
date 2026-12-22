using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

public sealed partial class RuleCatalog
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CheckCatalog([In] byte[] expected, int expectedCount, [In] byte[] supplied, int suppliedCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PlanPhases(byte includeCurrent, byte selected, byte current, byte delta,
        byte hasDelta, byte recheck, byte changed);

    private static readonly Lazy<(CheckCatalog Exact, PlanPhases Plan)> Dispatch = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return (Marshal.GetDelegateForFunctionPointer<CheckCatalog>(
            NativeLibrary.GetExport(library, "trureturing_rule_catalog_v1")),
            Marshal.GetDelegateForFunctionPointer<PlanPhases>(
            NativeLibrary.GetExport(library, "trureturing_rule_phases_v1")));
    });

    private static bool ExactCatalog(ImmutableArray<RuleId> expected, ImmutableArray<RuleId> supplied)
    {
        static byte Number(RuleId id) => byte.Parse(id.Value.AsSpan(3), System.Globalization.CultureInfo.InvariantCulture);
        return Dispatch.Value.Exact(expected.Select(Number).ToArray(), expected.Length,
            supplied.Select(Number).ToArray(), supplied.Length) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native rule catalog response"),
        };
    }

    private static (bool Current, bool Delta) IssuedPhases(RuleRegistration registration,
        bool includeCurrent, bool selected, DeltaRuleContext? delta, RuleApplicabilityMeasure? measure)
    {
        static byte Flag(bool value) => value ? (byte)1 : (byte)0;
        var rule = registration.Rule;
        // Predicate getters and applicability callbacks are observable. Preserve their short circuits.
        var plan = Dispatch.Value.Plan(Flag(includeCurrent), Flag(selected),
            Flag(selected && includeCurrent && rule.HasCurrentPredicate), Flag(delta is not null),
            Flag(selected && delta is not null && rule.HasDeltaPredicate),
            Flag(registration.RecheckOnImplementationChange), Flag(delta?.RuleImplementationChanged == true));
        if (plan is < 0 or > 5)
            throw new InvalidDataException("invalid native rule phase response");
        var runDelta = (plan & 2) != 0 || (plan & 4) != 0 &&
            (measure is null ? rule.IsAffectedBy(delta!) : measure(() => rule.IsAffectedBy(delta!)));
        return ((plan & 1) != 0, runDelta);
    }
}
