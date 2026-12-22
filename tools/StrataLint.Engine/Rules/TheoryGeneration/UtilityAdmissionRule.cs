using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

// SL-031. Changed unfrozen content and first-freeze utility admission.
internal static class UtilityAdmissionRule
{
    internal static bool IsAffectedBy(DeltaRuleContext context) =>
        IssuedCoordinates.Enabled ? IssuedUtilitySelection.Affected(context) :
        context.RuleImplementationChanged
        || DeclaredTemplateBindingRule.IsAffectedBy(context)
        || SelectedPaths(context).Any()
        || context.Changes.Paths.Any(path => IsBaselineFrozen(context, path)
            && IsChangedUtilityHeader(context, path));

    internal static ImmutableArray<RuleFinding> Evaluate(DeltaRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        AddRatchetFindings(context, findings);
        AddInformationRegistrationFindings(context, findings);
        findings.AddRange(DeclaredTemplateBindingRule.Evaluate(context));
        var modules = new Dictionary<RepoPath, UtilityValidationPhase>();
        foreach (var path in SelectedPaths(context))
        {
            if (!FrozenStatePath.IsUnderRoot(path.Value))
            {
                modules.TryAdd(path, UtilityValidationPhase.ChangedContent);
                continue;
            }

            if (!FrozenStatePath.TryToModulePath(path.Value, out var modulePath))
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    $"UTILITY-INPUT-UNKNOWN module={path.Value} reason=invalid-frozen-state-path"));
                continue;
            }

            modules[modulePath] = UtilityValidationPhase.FirstFreeze;
        }

        var issued = FirstFreezeAdmission.Evaluate(context, modules);
        foreach (var (modulePath, phase) in modules.OrderBy(static item => item.Key.Value, StringComparer.Ordinal))
        {
            AddClassificationFindings(context, modulePath, findings);
            if (!context.Current.TryGetFile(modulePath.Value, out var module)
                || !RepositoryRules.TryHeader(module.Text, out var header))
            {
                AddObservation(findings, modulePath, declaration: null);
                findings.Add(new RuleFinding(
                    modulePath.Value,
                    $"UTILITY-MISSING module={modulePath.Value}"));
                continue;
            }

            if (issued.TryGetValue(modulePath, out var finding))
            {
                _ = UtilitySyntax.TryParse(header.Utility, out var declaration, out _);
                AddObservation(findings, modulePath, declaration);
                if (finding is not null) findings.Add(new RuleFinding(modulePath.Value, finding));
                continue;
            }

            var validation = UtilityDeclarationValidator.Validate(
                phase,
                modulePath,
                header.Utility,
                context.Current,
                () => context.Lean.Report);
            AddObservation(findings, modulePath, validation.Declaration);
            if (!validation.IsAccepted)
            {
                findings.Add(new RuleFinding(
                    modulePath.Value,
                    $"{RuleFailureCode(validation.Failure)} module={modulePath.Value}"
                    + DetailSuffix(validation.Detail)));
                continue;
            }
        }

        return findings.ToImmutable();
    }

    // The same protected-base selection as changed-content utility admission.
    // First pin alone does not expand registration gates to unchanged modules.
    private static void AddInformationRegistrationFindings(
        DeltaRuleContext context, ImmutableArray<RuleFinding>.Builder findings)
    {
        foreach (var path in SelectedPaths(context).Where(path => !FrozenStatePath.IsUnderRoot(path.Value)))
        {
            if (!context.Lean.Report.Files.TryGetValue(path, out var report)
                || report.Error is not null || report.InformationRegistrationErrors is not { } errors)
            {
                findings.Add(new RuleFinding(path.Value,
                    $"INFORMATION-REGISTRATION-EVIDENCE-MISSING module={path.Value}"));
                continue;
            }
            foreach (var message in errors) findings.Add(new RuleFinding(path.Value, message));
        }
    }

    private static IEnumerable<RepoPath> SelectedPaths(DeltaRuleContext context) =>
        SelectInputPaths(context.Current, context.Baseline, context.Changes);

    internal static IEnumerable<RepoPath> SelectInputPaths(
        RepositorySnapshot current, RepositorySnapshot baseline, RawChangeSet changes) =>
        changes.Paths.Where(path => IssuedCoordinates.Enabled
            ? IssuedUtilitySelection.Select(current, baseline, path)
            : current.Files.ContainsKey(path)
            && (FrozenStatePath.IsUnderRoot(path.Value)
                ? !baseline.Files.ContainsKey(path)
                : path.Value.StartsWith("D5/", StringComparison.Ordinal)
                    && path.Value.EndsWith(".lean", StringComparison.Ordinal)
                    && (!baseline.Files.TryGetValue(path, out var previous)
                        || !current.Files[path].RawBytes.AsSpan().SequenceEqual(previous.RawBytes.AsSpan()))
                    && (!FrozenStatePath.TryFromModulePath(path, out var state)
                        || !baseline.Files.ContainsKey(state))));

    // Keep the original Where iterator. It owns enumeration, including
    // early disposal, resuming after a predicate exception and independent replays.
    private static class IssuedUtilitySelection
    {
        private enum Pass { Select, Affected }
        private enum Step
        {
            Implementation, Template, Current, Path, FirstPinBase, Previous, Bytes,
            Canonical, Pinned, Header,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index, out nint data, out nint old, out int oldLength);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass pass, int count, Exchange exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_utility_selection_v1")));

        internal static bool Affected(DeltaRuleContext context) =>
            Run(Pass.Affected, context.Current, context.Baseline, context.Changes.Paths, context);

        internal static bool Select(RepositorySnapshot current, RepositorySnapshot baseline, RepoPath path) =>
            Run(Pass.Select, current, baseline, [path], null);

        private static bool Run(Pass pass, RepositorySnapshot current, RepositorySnapshot baseline,
            ImmutableArray<RepoPath> paths, DeltaRuleContext? context)
        {
            ExceptionDispatchInfo? failure = null;
            RepositoryFile? previous = null;
            RepoPath? state = null;
            GCHandle pin = default, oldPin = default;
            int result;
            try
            {
                result = Rule.Value(pass, paths.Length, Respond);
            }
            finally
            {
                Release();
            }
            failure?.Throw();
            return result switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("invalid native utility selection result"),
            };

            void Release()
            {
                if (pin.IsAllocated) pin.Free();
                if (oldPin.IsAllocated) oldPin.Free();
            }

            int Respond(Step step, int index, out nint data, out nint old, out int oldLength)
            {
                data = old = 0;
                oldLength = 0;
                if (failure is not null) return -1;
                try
                {
                    Release();
                    if (step == Step.Implementation) return context!.RuleImplementationChanged ? 1 : 0;
                    if (step == Step.Template) return DeclaredTemplateBindingRule.IsAffectedBy(context!) ? 1 : 0;
                    var path = paths[index];
                    switch (step)
                    {
                        case Step.Current: return current.Files.ContainsKey(path) ? 1 : 0;
                        case Step.Path:
                            pin = GCHandle.Alloc(path.Value, GCHandleType.Pinned);
                            data = pin.AddrOfPinnedObject();
                            return path.Value.Length;
                        case Step.FirstPinBase: return baseline.Files.ContainsKey(path) ? 1 : 0;
                        case Step.Previous: return baseline.Files.TryGetValue(path, out previous) ? 1 : 0;
                        case Step.Bytes:
                            // Evaluate the current indexer before touching the previous body.
                            var now = ImmutableCollectionsMarshal.AsArray(current.Files[path].RawBytes);
                            var before = ImmutableCollectionsMarshal.AsArray(previous!.RawBytes);
                            if (now is { Length: > 0 })
                            {
                                pin = GCHandle.Alloc(now, GCHandleType.Pinned);
                                data = pin.AddrOfPinnedObject();
                            }
                            if (before is { Length: > 0 })
                            {
                                oldPin = GCHandle.Alloc(before, GCHandleType.Pinned);
                                old = oldPin.AddrOfPinnedObject();
                                oldLength = before.Length;
                            }
                            return now?.Length ?? 0;
                        case Step.Canonical: return FrozenStatePath.TryFromModulePath(path, out state) ? 1 : 0;
                        case Step.Pinned: return baseline.Files.ContainsKey(state!) ? 1 : 0;
                        case Step.Header: return IsChangedUtilityHeader(context!, path) ? 1 : 0;
                        default: throw new InvalidDataException("invalid native utility selection query");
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

    private static bool IsBaselineFrozen(DeltaRuleContext context, RepoPath path) =>
        IsD5Lean(path.Value)
        && FrozenStatePath.TryFromModulePath(path, out var statePath)
        && context.Baseline.Files.ContainsKey(statePath);

    private static void AddClassificationFindings(
        DeltaRuleContext context,
        RepoPath path,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        if (IssuedCoordinates.Enabled)
        {
            if (IssuedClassification.Check(context, path, Observe)) Reject();
            return;
        }

        if (!context.Baseline.Files.TryGetValue(path, out var baseline)
            || !context.Current.Files.TryGetValue(path, out var current))
        {
            return;
        }

        var before = ClassificationDisplay(baseline);
        var after = ClassificationDisplay(current);
        if (before == after) return;
        Observe(before, after);
        if (UtilityDeclarationValidator.IsClassificationDowngrade(baseline, current)) Reject();

        void Observe(string oldDisplay, string newDisplay) =>
            findings.Add(new RuleFinding(path.Value,
                $"UTILITY-CLASSIFICATION-CHANGED module={path.Value} "
                + $"before={oldDisplay} after={newDisplay} semantics=unverified-by-machine",
                AdmissionEffect.Observe));

        void Reject() =>
            findings.Add(new RuleFinding(path.Value,
                $"UTILITY-CLASSIFICATION-DOWNGRADE module={path.Value} reason=ordinary-body-unchanged"));
    }

    private static string ClassificationDisplay(RepositoryFile file)
    {
        if (!RepositoryRules.TryHeader(file.Text, out var header) || header.Utility is null)
            return "missing";
        return UtilitySyntax.TryParse(header.Utility, out var declaration, out _)
            ? KindDisplay(declaration!.Kind)
            : "unparsed";
    }

    internal static class IssuedClassification
    {
        private enum Query
        {
            Baseline, Current, Before, After, Observe,
            OldHeader, NewHeader, OldUtility, NewUtility, OldKind, NewKind, Bodies,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Query query, out nint old, out int oldLengthOrKind,
            out nint next, out int nextLength);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(int direct, Exchange exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_utility_classification_v1")));

        internal static bool Check(DeltaRuleContext context, RepoPath path, Action<string, string> observe) =>
            Run(context, path, observe, null, null);

        internal static bool Downgrade(RepositoryFile baseline, RepositoryFile current) =>
            Run(null, null, null, baseline, current);

        private static bool Run(DeltaRuleContext? context, RepoPath? path, Action<string, string>? observe,
            RepositoryFile? baseline, RepositoryFile? current)
        {
            string? before = null, after = null;
            RepositoryRules.HeaderData? oldHeader = null, newHeader = null;
            UtilityDeclaration? oldDeclaration = null, newDeclaration = null;
            GCHandle oldPin = default, newPin = default;
            ExceptionDispatchInfo? failure = null;
            int result;
            try
            {
                result = Rule.Value(observe is null ? 1 : 0, Respond);
            }
            finally
            {
                Release();
            }
            failure?.Throw();
            return result switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("invalid native utility classification result"),
            };

            void Release()
            {
                if (oldPin.IsAllocated) oldPin.Free();
                if (newPin.IsAllocated) newPin.Free();
            }

            static nint Pin(string text, int start, out GCHandle pin, out int length)
            {
                length = text.AsSpan(start).Length;
                pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                return pin.AddrOfPinnedObject() + (nint)start * sizeof(char);
            }

            int Respond(Query query, out nint old, out int oldLengthOrKind, out nint next, out int nextLength)
            {
                old = next = 0;
                oldLengthOrKind = nextLength = 0;
                if (failure is not null) return -1;
                try
                {
                    Release();
                    switch (query)
                    {
                        case Query.Baseline: return context!.Baseline.Files.TryGetValue(path!, out baseline) ? 1 : 0;
                        case Query.Current: return context!.Current.Files.TryGetValue(path!, out current) ? 1 : 0;
                        case Query.Before:
                            before = ClassificationDisplay(baseline!);
                            return 1;
                        case Query.After:
                            after = ClassificationDisplay(current!);
                            old = Pin(before!, 0, out oldPin, out oldLengthOrKind);
                            next = Pin(after, 0, out newPin, out nextLength);
                            return 1;
                        case Query.Observe:
                            observe!(before!, after!);
                            return 1;
                        // Re-read both headers before parsing either declaration, even after display.
                        case Query.OldHeader: return RepositoryRules.TryHeader(baseline!.Text, out oldHeader) ? 1 : 0;
                        case Query.NewHeader: return RepositoryRules.TryHeader(current!.Text, out newHeader) ? 1 : 0;
                        case Query.OldUtility:
                            return UtilitySyntax.TryParse(oldHeader!.Utility, out oldDeclaration, out _) ? 1 : 0;
                        case Query.NewUtility:
                            return UtilitySyntax.TryParse(newHeader!.Utility, out newDeclaration, out _) ? 1 : 0;
                        case Query.OldKind:
                            oldLengthOrKind = (int)oldDeclaration!.Kind;
                            return 1;
                        case Query.NewKind:
                            oldLengthOrKind = (int)newDeclaration!.Kind;
                            return 1;
                        case Query.Bodies:
                            old = Pin(baseline!.Text, oldHeader!.BodyOffset, out oldPin, out oldLengthOrKind);
                            next = Pin(current!.Text, newHeader!.BodyOffset, out newPin, out nextLength);
                            return 1;
                        default: throw new InvalidDataException("invalid native utility classification query");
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

    private static void AddObservation(
        ImmutableArray<RuleFinding>.Builder findings,
        RepoPath modulePath,
        UtilityDeclaration? declaration)
    {
        var declaredFields = declaration is null
            ? "kind=unparsed basis=n/a target=n/a"
            : $"kind={KindDisplay(declaration.Kind)} "
                + $"basis={BasisDisplay(declaration.BasisKind)} "
                + $"target={BasisTargetDisplay(declaration)}";
        findings.Add(new RuleFinding(
            modulePath.Value,
            $"UTILITY-OBSERVED module={modulePath.Value} {declaredFields} "
            + "semantics=unverified-by-machine",
            AdmissionEffect.Observe));
    }

    private static void AddRatchetFindings(
        DeltaRuleContext context,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        foreach (var path in context.Changes.Paths
                     .Where(static path => IsD5Lean(path.Value))
                     .OrderBy(static path => path.Value, StringComparer.Ordinal))
        {
            if (!FrozenStatePath.TryFromModulePath(path, out var statePath)
                || !context.Baseline.Files.ContainsKey(statePath)
                || !IsChangedUtilityHeader(context, path))
            {
                continue;
            }

            findings.Add(new RuleFinding(
                path.Value,
                $"UTILITY-RATCHET module={path.Value}"));
        }
    }

    private static bool IsChangedUtilityHeader(DeltaRuleContext context, RepoPath path)
    {
        if (!IsD5Lean(path.Value))
        {
            return false;
        }

        // A retired module has no candidate header to compare. Its frozen
        // registration is handled by the deletion/retirement rules; the
        // utility ratchet only protects headers that survive in the candidate.
        if (!context.Current.TryGetFile(path.Value, out _))
        {
            return false;
        }

        var currentValid = TryGetUtility(context.Current, path, out var currentUtility);
        var baselineValid = TryGetUtility(context.Baseline, path, out var baselineUtility, allowWrappedAnchors: currentValid);
        if (!baselineValid || !currentValid)
        {
            return baselineValid != currentValid;
        }

        return !string.Equals(
            baselineUtility,
            currentUtility,
            StringComparison.Ordinal);
    }

    private static bool TryGetUtility(
        RepositorySnapshot snapshot,
        RepoPath path,
        out string? utility,
        bool allowWrappedAnchors = false)
    {
        utility = null;
        if (!snapshot.TryGetFile(path.Value, out var file)) return false;

        var valid = RepositoryRules.TryHeader(file, out var header)
            || (allowWrappedAnchors && RepositoryRules.TryHeaderWithWrappedAnchors(file.Text, out header));
        utility = header.Utility;
        return valid;
    }

    private static bool IsD5Lean(string path) =>
        path.StartsWith("D5/", StringComparison.Ordinal)
        && path.EndsWith(".lean", StringComparison.Ordinal);

    private static string KindDisplay(UtilityKind kind) => kind switch
    {
        UtilityKind.None => "none",
        UtilityKind.BoundedEnumeration => "bounded-enumeration",
        UtilityKind.Checker => "checker",
        UtilityKind.NumericReduction => "numeric-reduction",
        UtilityKind.CertifiedInstance => "certified-instance",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string BasisDisplay(UtilityBasisKind kind) => kind switch
    {
        UtilityBasisKind.None => "none",
        UtilityBasisKind.Consumer => "consumer",
        UtilityBasisKind.Refutes => "refutes",
        UtilityBasisKind.Terminal => "terminal",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string BasisTargetDisplay(UtilityDeclaration utility) =>
        utility.BasisTarget is null
            ? "none"
            : utility.BasisKind is UtilityBasisKind.Consumer
                ? utility.BasisTarget.Value
                : TargetDisplay(utility.BasisTarget);

    private static string TargetDisplay(UtilityTarget target) =>
        target.Kind switch
        {
            UtilityTargetKind.Gid => $"gid:{target.Value}",
            UtilityTargetKind.Atom => $"atom:{target.Value}",
            UtilityTargetKind.Task => $"task:{target.Value}",
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };

    private static string RuleFailureCode(UtilityValidationFailure failure) => failure switch
    {
        UtilityValidationFailure.Missing => "UTILITY-MISSING",
        UtilityValidationFailure.Syntax => "UTILITY-SYNTAX",
        UtilityValidationFailure.InstanceMissing => "UTILITY-INSTANCE-MISSING",
        UtilityValidationFailure.PremisesMissing => "UTILITY-PREMISES-MISSING",
        UtilityValidationFailure.InputUnknown => "UTILITY-INPUT-UNKNOWN",
        UtilityValidationFailure.TargetDangling => "UTILITY-TARGET-DANGLING",
        UtilityValidationFailure.ConsumerUnreachable => "UTILITY-CONSUMER-UNREACHABLE",
        UtilityValidationFailure.OrdinaryInstanceForbidden => "UTILITY-ORDINARY-INSTANCE-BANNED",
        UtilityValidationFailure.ClassificationDowngrade => "UTILITY-CLASSIFICATION-DOWNGRADE",
        UtilityValidationFailure.RefutationInvalid => "UTILITY-REFUTATION-INVALID",
        UtilityValidationFailure.RefutationEvidenceMissing => "UTILITY-REFUTATION-EVIDENCE-MISSING",
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private static string DetailSuffix(string detail) =>
        detail.Length == 0 ? string.Empty : " " + detail;
}
