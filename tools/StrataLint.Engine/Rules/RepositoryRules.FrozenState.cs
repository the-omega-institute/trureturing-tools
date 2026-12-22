using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private static ImmutableArray<RuleFinding> FrozenStates(CurrentRuleContext context) =>
        FrozenStates(context.Current, context.Lean, context.Current.Files.Values
            .Where(static file => FrozenStatePath.IsUnderRoot(file.Path.Value)));

    internal static ImmutableArray<RuleFinding> FrozenStates(RepositorySnapshot current, AcceptedLeanClosure lean,
        IEnumerable<RepositoryFile> files)
    {
        if (IssuedCoordinates.Enabled) return IssuedFrozen.Check(current, lean, files);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        var affected = files.OrderBy(static file => file.Path.Value, StringComparer.Ordinal).ToImmutableArray();
        if (affected.IsEmpty)
        {
            return findings.ToImmutable();
        }

        var states = LeanTruthStates.Resolve(current, lean);
        foreach (var file in affected)
        {
            var displayPath = "frozen state " + file.Path.Value;
            if (!FrozenStatePath.TryToModulePath(file.Path.Value, out var modulePath))
            {
                findings.Add(new RuleFinding(displayPath, InvalidFrozenPath));
                continue;
            }

            FrozenStateRecord record;
            try
            {
                record = FrozenStateRecordLoader.Load(file);
            }
            catch (FormatException exception)
            {
                findings.Add(new RuleFinding(
                    displayPath,
                    exception.InnerException?.Message ?? exception.Message));
                continue;
            }

            if (!current.Files.ContainsKey(modulePath))
            {
                findings.Add(new RuleFinding(displayPath, MissingFrozenModule(modulePath)));
                continue;
            }

            // Every pin still needs a canonical path, record and live module.
            // Only owners in the verified closure have candidate kernel facts.
            if (lean.Report.IsScoped && !lean.Report.Files.ContainsKey(modulePath)) continue;

            if (!states.TryGetValue(modulePath, out var state) || state is not TruthState.Closed)
            {
                findings.Add(new RuleFinding(displayPath, NonClosedModule(modulePath, state)));
                continue;
            }

            if (!lean.Report.Files.TryGetValue(modulePath, out var report))
            {
                findings.Add(new RuleFinding(displayPath, MissingFrozenReport(modulePath)));
                continue;
            }

            if (!record.HasInventory(FrozenStateRecord.Project(report)))
                findings.Add(new RuleFinding(displayPath, InventoryMismatch(modulePath)));

            try { record.ValidatePairedStatements(report); }
            catch (FormatException exception) { findings.Add(new RuleFinding(displayPath, exception.Message)); }

            var actual = FrozenContentAddress.ComputeModuleStatementId(modulePath, report);
            if (record.StatementId != actual)
            {
                findings.Add(new RuleFinding(displayPath, PinMismatch(modulePath, record.StatementId, actual)));
            }
        }

        return findings.ToImmutable();
    }

    private const string InvalidFrozenPath = "path must encode exactly one canonical repository Lean module";
    private static string MissingFrozenModule(RepoPath path) => $"module {path.Value} does not exist";
    private static string NonClosedModule(RepoPath path, TruthState state) =>
        $"module {path.Value} has TruthState={state}, expected Closed";
    private static string MissingFrozenReport(RepoPath path) => $"module {path.Value} has no current Lean report";
    private static string InventoryMismatch(RepoPath path) => $"selector {path.Value} declaration list mismatch with current report";
    private static string PinMismatch(RepoPath path, StatementId stored, StatementId actual) =>
        $"selector {path.Value} pin mismatch: stored={stored.Value} actual={actual.Value}";

    private static class IssuedFrozen
    {
        private enum Phase { Selection, Authorization, ComparePin }

        // Mirrors policy::frozen::Step up to the native-only control steps.
        private enum Step
        {
            Authorization, BadAuthorization, Resolve, Path, Record, Module, Scoped, Owner,
            State, Report, Inventory, Statements, Pin,
            BadPath, BadRecord, MissingModule, NotClosed, MissingReport,
            InventoryMismatch, StatementError, PinMismatch,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Phase phase, [In] nint[] paths, [In] int[] sizes, int count, Exchange? exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_frozen_current_v1")));

        private static int Run(Phase phase, string[] names, Exchange? visit)
        {
            var sizes = names.Select(name => name.Length).ToArray();
            ExceptionDispatchInfo? failure = null;
            var status = IssuedPaths.WithPointers(names, paths =>
                Rule.Value(phase, paths, sizes, names.Length, visit is null ? null : ExchangeSafely));
            failure?.Throw();
            return status;

            int ExchangeSafely(Step step, int index)
            {
                if (failure is not null) return -1;
                try { return visit!(step, index); }
                catch (Exception exception)
                {
                    failure = ExceptionDispatchInfo.Capture(exception);
                    return -1;
                }
            }
        }

        internal static ImmutableArray<RuleFinding> Current(CurrentRuleContext context)
        {
            string? error = null;
            RuleFinding? finding = null;
            // Access context.Lean only on Select, even when there are no pins.
            return Run(Phase.Authorization, [], Visit) switch
            {
                0 when finding is not null => [finding],
                1 => FrozenStates(context),
                _ => throw new InvalidDataException("invalid native Hearts result"),
            };

            int Visit(Step step, int index)
            {
                if (step == Step.BadAuthorization)
                {
                    finding = new RuleFinding(HeartsAuthorizationLedger.Path, error!);
                    return 1;
                }
                if (step != Step.Authorization) return -1;
                try { ReadHeartsAuthorization(context.Current); return 1; }
                catch (FormatException exception) { error = exception.Message; return 0; }
            }
        }

        internal static ImmutableArray<RuleFinding> Check(RepositorySnapshot current, AcceptedLeanClosure lean,
            IEnumerable<RepositoryFile> files)
        {
            // Explicit selections may repeat a path with different record bytes.
            var rows = files.ToArray();
            var names = rows.Select(file => file.Path.Value).ToArray();
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            ImmutableDictionary<RepoPath, TruthState>? states = null;
            RepoPath? module = null;
            FrozenStateRecord? record = null;
            TruthState state = default;
            LeanFileReport? report = null;
            StatementId? actual = null;
            string? error = null;
            if (Run(Phase.Selection, names, Visit) != 0) throw new InvalidDataException("invalid native frozen state result");
            return findings.ToImmutable();

            int Visit(Step step, int index)
            {
                switch (step)
                {
                    case Step.Resolve:
                        states = LeanTruthStates.Resolve(current, lean);
                        return 1;
                    case Step.Path: return FrozenStatePath.TryToModulePath(names[index], out module) ? 1 : 0;
                    case Step.Record:
                        try { record = FrozenStateRecordLoader.Load(rows[index]); return 1; }
                        catch (FormatException exception)
                        {
                            error = exception.InnerException?.Message ?? exception.Message;
                            return 0;
                        }
                    case Step.Module: return current.Files.ContainsKey(module!) ? 1 : 0;
                    case Step.Scoped: return lean.Report.IsScoped ? 1 : 0;
                    case Step.Owner: return lean.Report.Files.ContainsKey(module!) ? 1 : 0;
                    case Step.State: return states!.TryGetValue(module!, out state) ? 1 + (int)state : 0;
                    case Step.Report: return lean.Report.Files.TryGetValue(module!, out report) ? 1 : 0;
                    case Step.Inventory: return record!.HasInventory(FrozenStateRecord.Project(report!)) ? 1 : 0;
                    case Step.Statements:
                        try { record!.ValidatePairedStatements(report!); return 1; }
                        catch (FormatException exception) { error = exception.Message; return 0; }
                    case Step.Pin:
                        actual = FrozenContentAddress.ComputeModuleStatementId(module!, report!);
                        return Run(Phase.ComparePin, [record!.StatementId.Value, actual.Value], null);
                    default:
                        findings.Add(new RuleFinding("frozen state " + names[index], step switch
                        {
                            Step.BadPath => InvalidFrozenPath,
                            Step.BadRecord or Step.StatementError => error!,
                            Step.MissingModule => MissingFrozenModule(module!),
                            Step.NotClosed => NonClosedModule(module!, state),
                            Step.MissingReport => MissingFrozenReport(module!),
                            Step.InventoryMismatch => InventoryMismatch(module!),
                            Step.PinMismatch => PinMismatch(module!, record!.StatementId, actual!),
                            _ => throw new InvalidDataException("invalid native frozen state step"),
                        }));
                        return 1;
                }
            }
        }
    }

    private static void ObservePinChange(
        DeltaRuleContext context,
        RepositoryFile currentFile,
        RepoPath modulePath,
        FrozenStateRecord currentRecord,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        if (!context.Baseline.Files.TryGetValue(currentFile.Path, out var baselineFile))
        {
            return;
        }

        try
        {
            var baselineRecord = FrozenStateRecordLoader.Load(baselineFile);
            if (baselineRecord.StatementId != currentRecord.StatementId)
            {
                findings.Add(PinChange(currentFile, modulePath, baselineRecord, currentRecord));
            }
        }
        catch (FormatException)
        {
            // SL-008 judges only the candidate state; an unreadable old record cannot block it.
        }
    }

    private static RuleFinding PinChange(RepositoryFile file, RepoPath module,
        FrozenStateRecord baseline, FrozenStateRecord current) => new(
        "frozen state " + file.Path.Value,
        $"FROZEN_PIN_CHANGE selector={module.Value} "
        + $"old={baseline.StatementId.Value} new={current.StatementId.Value}",
        AdmissionEffect.Observe);

    private static class IssuedHeartsDelta
    {
        private enum Pass { Scope, Affected, Delta }
        private enum Step { Producer, Block, Current, Baseline, Observe }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass pass, [In] nint[] names, [In] int[] lengths, int count,
            [In] int[]? kinds, Exchange? exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_hearts_delta_v1")));

        internal static bool Scoped(RepoPath path) =>
            Run(Pass.Scope, [path], null, null);

        internal static bool Affected(DeltaRuleContext context) =>
            Run(Pass.Affected, context.Changes.Paths, context, null);

        internal static ImmutableArray<RuleFinding> Findings(DeltaRuleContext context)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            Run(Pass.Delta, context.Changes.Paths, context, findings);
            return findings.ToImmutable();
        }

        private static bool Run(Pass pass, ImmutableArray<RepoPath> paths, DeltaRuleContext? delta,
            ImmutableArray<RuleFinding>.Builder? findings)
        {
            // RawChangeSet derives Paths directly from Entries without reordering.
            var names = paths.Select(path => path.Value).ToArray();
            var lengths = names.Select(name => name.Length).ToArray();
            var kinds = pass == Pass.Delta ? delta!.Changes.Entries.Select(e => (int)e.Kind).ToArray() : null;
            ExceptionDispatchInfo? failure = null;
            RepositoryFile? file = null;
            RepoPath? module = null;
            FrozenStateRecord? current = null, baseline = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = IssuedPaths.WithPointers(names, pointers =>
                    Rule.Value(pass, pointers, lengths, names.Length, kinds, pass == Pass.Scope ? null : Respond));
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }
            failure?.Throw();
            return status switch
            {
                0 => false,
                1 when pass != Pass.Delta => true,
                _ => throw new InvalidDataException("invalid native Hearts delta result"),
            };

            // A missing or malformed record returns -1. All other failures
            // cross the ABI as -2 and are rethrown after the pins are released.
            int Respond(Step step, int index, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    if (step == Step.Producer && pass == Pass.Affected)
                        return LeanReportProducerAffected(delta!) ? 1 : 0;
                    if (pass != Pass.Delta) throw new InvalidDataException("invalid native Hearts query");
                    var key = paths[index];
                    switch (step)
                    {
                        case Step.Block:
                            findings!.Add(HeartsChange(key.Value));
                            return 0;
                        case Step.Current:
                            if (!delta!.Current.Files.TryGetValue(key, out file)
                                || !FrozenStatePath.TryToModulePath(key.Value, out module)) return -1;
                            try { current = FrozenStateRecordLoader.Load(file); }
                            catch (FormatException) { return -1; }
                            return Pin(current, out value);
                        case Step.Baseline:
                            try
                            {
                                if (!delta!.Baseline.Files.TryGetValue(file!.Path, out var old)) return -1;
                                baseline = FrozenStateRecordLoader.Load(old);
                            }
                            catch (FormatException) { return -1; }
                            return Pin(baseline, out value);
                        case Step.Observe:
                            findings!.Add(PinChange(file!, module!, baseline!, current!));
                            return 0;
                        default: throw new InvalidDataException("invalid native Hearts step");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }

            int Pin(FrozenStateRecord record, out nint value)
            {
                var id = record.StatementId.Value;
                pin = GCHandle.Alloc(id, GCHandleType.Pinned);
                value = pin.AddrOfPinnedObject();
                return id.Length;
            }
        }
    }
}
