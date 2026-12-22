using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static class IssuedProofFindings
{
    private enum Field { Path, Error, Declarations, Kind, Name, Count, Axiom }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Get(Field field, int file, int row, int col, out nint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Emit(int file, nint value, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Evaluate(int rule, int count, int owner, int scoped, int registered, Get get, Emit emit);

    private static readonly Lazy<Evaluate> Rule = new(() =>
        Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_proof_findings_v1")));

    // Only the installed current checks enter here. Scribe's report-only
    // overloads do not have a current snapshot or an owner requirement.
    internal static ImmutableArray<RuleFinding> Read(int rule, CurrentRuleContext context)
    {
        var report = context.Lean.Report;
        var files = report.Files.ToArray();
        var owner = rule == 20
            ? Array.FindIndex(files, file => file.Key.Value == RepositoryRules.AxiomDebtPath)
            : -1;
        var registered = rule == 20 && context.Current.TryGetFile(RepositoryRules.AxiomDebtPath, out _);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        ExceptionDispatchInfo? failure = null;
        GCHandle pin = default;
        int result;
        try
        {
            result = Rule.Value(rule, files.Length, owner, report.IsScoped ? 1 : 0, registered ? 1 : 0,
                GetField, AddFinding);
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
        }
        failure?.Throw();
        return result switch
        {
            0 => findings.ToImmutable(),
            1 => throw new InvalidDataException(
                "scoped Lean evidence is missing the registered axiom owner " + RepositoryRules.AxiomDebtPath),
            _ => throw new InvalidDataException("invalid native proof findings result"),
        };

        int GetField(Field field, int file, int row, int col, out nint value)
        {
            value = 0;
            if (failure is not null) return -2;
            try
            {
                if (pin.IsAllocated) pin.Free();
                var (path, module) = files[file];
                if (field == Field.Declarations) return Count(module.Declarations);
                if (field == Field.Count) return Count(module.Declarations[row].Axioms);
                var text = field switch
                {
                    Field.Path => path.Value,
                    Field.Error => module.Error ?? string.Empty,
                    Field.Kind => module.Declarations[row].Kind,
                    Field.Name => module.Declarations[row].Name,
                    Field.Axiom => module.Declarations[row].Axioms[col],
                    _ => throw new InvalidDataException("invalid native proof findings field"),
                };
                if (text is null) return -1;
                pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                value = pin.AddrOfPinnedObject();
                return text.Length;
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                return -2;
            }
        }

        // In-memory reports may contain a default array. The original LINQ
        // enumeration throws its own exception before accessing any elements.
        static int Count<T>(ImmutableArray<T> items) => ((IReadOnlyCollection<T>)items).Count;

        int AddFinding(int file, nint value, int length)
        {
            if (failure is not null) return -1;
            try
            {
                findings.Add(new RuleFinding(files[file].Key.Value, Marshal.PtrToStringUni(value, length)));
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
