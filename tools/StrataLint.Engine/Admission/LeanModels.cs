using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dunet;

namespace StrataLint.Engine;

public sealed record LeanDeclaration(
    string Name,
    string Kind,
    string TypeRepresentation,
    ImmutableArray<string> Axioms)
{
    private readonly string? precomputedStatementTypeAddress;
    private Lazy<string>? typeMaterial;

    internal LeanDeclaration(
        string name,
        string kind,
        string statementTypeAddress,
        string statementId,
        ImmutableArray<string> axioms,
        Func<string> loadTypeMaterial)
        : this(name, kind, string.Empty, axioms)
    {
        precomputedStatementTypeAddress = statementTypeAddress;
        PrecomputedStatementId = statementId;
        typeMaterial = new Lazy<string>(
            loadTypeMaterial ?? throw new ArgumentNullException(nameof(loadTypeMaterial)),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string NameKey { get; init; } = Name;

    public bool IncludeInStatement { get; init; } = true;

    public string StatementTypeAddress =>
        TypeRepresentation.Length > 0
            ? CanonicalStatementWriter.StatementTypeAddress(TypeRepresentation)
            : precomputedStatementTypeAddress
                ?? CanonicalStatementWriter.StatementTypeAddress(TypeRepresentation);

    internal string? PrecomputedStatementId { get; init; }

    public (string Name, string Kind, string TypeRepresentation) Signature =>
        (Name, Kind, LoadTypeRepresentation());

    public string LoadTypeRepresentation()
    {
        if (TypeRepresentation.Length > 0)
        {
            return TypeRepresentation;
        }

        if (typeMaterial is null)
        {
            throw new InvalidDataException(
                $"Lean declaration {Name} has no statement material source.");
        }

        return typeMaterial.Value;
    }
}

internal sealed record LeanRefutationEvidence(string ClaimGid, string ResultGid, bool IsClosedNegation);

public sealed record LeanFileReport(
    ImmutableArray<string> Imports,
    ImmutableArray<LeanDeclaration> Declarations,
    string? Error = null)
{
    internal LeanRefutationEvidence? Refutation { get; init; }

    // Retain the producer payload without reading it. Declared-template admission
    // selects registration owners before invoking the strict evidence reader.
    internal JsonElement? InformationTemplates { get; init; }

    // Null means the producer does not supply registration evidence. It is only
    // admissible outside the protected-base candidate delta.
    internal ImmutableArray<string>? InformationRegistrationErrors { get; init; } = [];
}

public sealed class LeanAxiomReport
{
    private LeanAxiomReport(ImmutableDictionary<RepoPath, LeanFileReport> files, bool isScoped)
    {
        Files = files;
        IsScoped = isScoped;
    }

    public ImmutableDictionary<RepoPath, LeanFileReport> Files { get; }

    // Scoped reports are accepted only by consumers that supplied an explicit
    // target scope.  The marker is set by the strict artifact reader, never by
    // callers constructing an in-memory full report for tests.
    internal bool IsScoped { get; }

    public static LeanAxiomReport Create(IReadOnlyDictionary<string, LeanFileReport> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var builder = ImmutableDictionary.CreateBuilder<RepoPath, LeanFileReport>();
        foreach (var (rawPath, report) in reports)
        {
            if (!RepoPath.TryCreate(rawPath, out var path) || !builder.TryAdd(path, report))
            {
                throw new ArgumentException($"Invalid or duplicate Lean report path: {rawPath}.", nameof(reports));
            }
        }

        return new LeanAxiomReport(builder.ToImmutable(), isScoped: false);
    }

    internal static LeanAxiomReport CreateScoped(IReadOnlyDictionary<string, LeanFileReport> reports)
    {
        var report = Create(reports);
        return new LeanAxiomReport(report.Files, isScoped: true);
    }
}

public sealed class AcceptedLeanClosure
{
    private AcceptedLeanClosure(LeanAxiomReport report) => Report = report;

    internal LeanAxiomReport Report { get; }

    internal static AcceptedLeanClosure Create(LeanAxiomReport report) => new(report);

    // Header-only rules can run without a report; Lean-dependent rules must use Create.
    internal static AcceptedLeanClosure CreateWithoutReport() =>
        new(LeanAxiomReport.Create(new Dictionary<string, LeanFileReport>(StringComparer.Ordinal)));
}

[Union(EnableImplicitConversions = false)]
public partial record LeanValidationOutcome
{
    public partial record Accepted
    {
        internal Accepted(AcceptedLeanClosure capability) =>
            Capability = capability ?? throw new ArgumentNullException(nameof(capability));

        public AcceptedLeanClosure Capability { get; }
    }

    public partial record InfrastructureFailure(string Message);
}

public static class LeanClosureValidator
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int FieldCheck(int mode, string? value, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CheckInputs(byte source, byte report, byte bytes);

    private static readonly Lazy<(FieldCheck Field, CheckInputs Inputs)> Library = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return (Marshal.GetDelegateForFunctionPointer<FieldCheck>(
            NativeLibrary.GetExport(library, "trureturing_lean_field_v1")),
            Marshal.GetDelegateForFunctionPointer<CheckInputs>(
            NativeLibrary.GetExport(library, "trureturing_lean_prerequisites_v1")));
    });

    private static bool Field(int mode, string? value) =>
        Library.Value.Field(mode, value, value?.Length ?? 0) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native Lean field result"),
        };

    public static LeanValidationOutcome Validate(RepositorySnapshot snapshot, LeanAxiomReport report)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(report);
        var issued = IssuedCoordinates.Enabled;
        bool Blank(string? value) => issued ? !Field(1, value) : string.IsNullOrWhiteSpace(value);
        bool Address(string value) => issued ? Field(2, value) : FrozenHashSyntax.IsSha256(value);
        static byte Flag(bool value) => value ? (byte)1 : (byte)0;
        var paths = report.IsScoped
            ? report.Files.Keys.Select(path => (Path: path, File: snapshot.Files.TryGetValue(path, out var source) ? source : null))
            : snapshot.Files.Select(static item => (Path: item.Key, File: (RepositoryFile?)item.Value));
        foreach (var (path, file) in paths)
        {
            if (!(issued ? Field(0, path.Value) : IsReportLean(path.Value)))
            {
                continue;
            }

            var present = report.Files.TryGetValue(path, out var fileReport);
            var available = file is not null && !file.RawBytes.IsDefault;
            var status = issued
                ? Library.Value.Inputs(Flag(file is not null), Flag(present), Flag(available))
                : file is null ? 1 : !present ? 2 : !available ? 3 : 0;
            if (status == 1)
            {
                return new LeanValidationOutcome.InfrastructureFailure(
                    $"Lean environment report source is missing for {path.Value}.");
            }

            if (status == 2)
            {
                return new LeanValidationOutcome.InfrastructureFailure(
                    $"Lean environment report is missing for {path.Value}.");
            }

            if (status == 3)
            {
                return new LeanValidationOutcome.InfrastructureFailure(
                    $"Lean source bytes are unavailable for {path.Value}.");
            }

            if (status != 0)
                throw new InvalidDataException("invalid native Lean prerequisite result");

            if (fileReport!.Imports.Any(Blank)
                || fileReport.Declarations.Any(declaration =>
                    Blank(declaration.Name)
                    || Blank(declaration.NameKey)
                    || Blank(declaration.Kind)
                    || !Address(declaration.StatementTypeAddress)
                    || declaration.PrecomputedStatementId is not null
                        && !Address(declaration.PrecomputedStatementId)
                    || declaration.Axioms.Any(Blank)))
            {
                return new LeanValidationOutcome.InfrastructureFailure(
                    $"Lean environment report is malformed for {path.Value}.");
            }

            // Axiom allowlisting is admission semantics and is stamped as SL-020 by RuleCatalog.
        }

        return new LeanValidationOutcome.Accepted(AcceptedLeanClosure.Create(report));
    }

    // Report membership includes declaration proofs. Mathematical consumers retain
    // IsManagedLean: Reg has no GID, Scribe, header, deposit or utility obligations.
    public static bool IsReportLean(string path) => IsManagedLean(path)
        || path.StartsWith("Reg/", StringComparison.Ordinal) && path.EndsWith(".lean", StringComparison.Ordinal);

    public static bool IsManagedLean(string path) =>
        string.Equals(path, "Trureturing.lean", StringComparison.Ordinal)
        || path.StartsWith("D5/", StringComparison.Ordinal) && path.EndsWith(".lean", StringComparison.Ordinal);
}
