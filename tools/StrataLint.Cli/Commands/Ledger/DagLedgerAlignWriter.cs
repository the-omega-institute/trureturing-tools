using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;

namespace StrataLint.Cli;

internal static class DagLedgerAlignWriter
{
    internal static CommandResult Align(string root, IRepositoryGateway repository, IReadOnlyList<string> arguments,
        FrozenDependencyMeasurement.Measure? measure = null)
    {
        try
        {
            var options = ParseArguments(arguments);
            var selected = options.Selectors.Concat(options.Adds).Distinct().OrderBy(static path => path.Value, StringComparer.Ordinal).ToArray();
            var truth = selected.Length > 0
                ? DagLedgerCommandPreparation.BuildTruthScoped(repository,
                    new DagLedgerCommandPreparation.FileLeanReportSource(options.ReportPath!), selected,
                    requireAllSources: !options.Retirements.IsEmpty,
                    frozenRoot: options.RefreshAnnotations || options.PrepareRepin || !options.Adds.IsEmpty ? root : null)
                : null;
            var snapshot = truth?.Snapshot ?? DagLedgerCommandPreparation.ReadRetirementSources(repository);
            if (options.PrepareRepin && measure is null && truth is not null
                && Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS") is { Length: > 0 } planner)
                return PrepareIssued(root, planner, truth, selected, repin: true);
            var projected = truth is not null && Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS") is { } verifier
                ? Project(verifier, truth, selected) : null;
            var states = truth is null || projected is not null ? null : LeanTruthStates.Resolve(snapshot, truth.Lean);
            var planned = new Dictionary<RepoPath, FrozenStateRecord>();
            var measurementReports = new Dictionary<RepoPath, LeanFileReport>();
            var previousPairs = new Dictionary<RepoPath, HashSet<(string, string)>>();
            var backups = new Dictionary<RepoPath, ImmutableArray<byte>?>();
            foreach (var path in selected)
            {
                var current = FrozenStateWriter.ReadCurrentBytes(root, path);
                backups.Add(path, current);
                if (options.Selectors.Contains(path) && current is null)
                    throw new InvalidOperationException($"selector {path.Value} is not a registered frozen-state member");
                var existing = current is { } bytes ? LoadState(path, bytes) : null;
                if (!snapshot.Files.ContainsKey(path)) throw new InvalidOperationException($"module {path.Value} does not exist");
                var state = projected is null ? default : projected[path].State;
                if ((projected is null && !states!.TryGetValue(path, out state)) || state is not TruthState.Closed)
                    throw new InvalidOperationException($"module {path.Value} has TruthState={state}, expected Closed");
                if (!truth!.Report.Files.TryGetValue(path, out var report))
                    throw new InvalidOperationException($"module {path.Value} has no current Lean report");
                var record = projected is null ? FrozenStateRecord.FromReport(path, report) : projected[path].Record;
                if (existing is not null)
                {
                    var pairs = existing.Declarations.Where(static declaration => declaration.StrictOmega is not null)
                        .Select(static declaration => declaration.Identity).ToHashSet();
                    if (pairs.Count != 0) previousPairs.Add(path, pairs);
                }
                if (options.RefreshAnnotations)
                {
                    if (existing!.StatementId != record.StatementId || !existing.HasInventory(record.Declarations))
                        throw new InvalidOperationException($"selector {path.Value} pin or declaration inventory does not match the current report");
                    record = existing;
                }
                else if (existing is not null && existing.StatementId == record.StatementId)
                {
                    var previous = existing.Declarations.ToDictionary(static declaration => declaration.Identity);
                    record = record with
                    {
                        Declarations = record.Declarations.Select(declaration =>
                            previous.GetValueOrDefault(declaration.Identity, declaration)).ToImmutableArray(),
                    };
                }
                planned.Add(path, record);
                if (existing is null || options.RefreshAnnotations
                    || existing.StatementId != record.StatementId
                        && (previousPairs.ContainsKey(path) || HasSharedMeasuredDeclaration(existing, record)))
                    measurementReports.Add(path, report);
            }
            if (!options.Retirements.IsEmpty)
            {
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, FrozenStatePath.Root), "*", SearchOption.AllDirectories))
                {
                    var statePath = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (!FrozenStatePath.TryToModulePath(statePath, out var module)) throw new FormatException("invalid frozen state path: " + statePath);
                    if (!snapshot.Files.ContainsKey(module) && !options.Retirements.Contains(module))
                        throw new InvalidOperationException($"module {module.Value} does not exist; missing registrations require explicit --retire-registration");
                }
            }
            foreach (var retired in options.Retirements)
            {
                if (!retired.Value.StartsWith("D5/", StringComparison.Ordinal))
                    throw new InvalidOperationException($"registration retirement requires a D5 module: {retired.Value}");
                if (snapshot.Files.ContainsKey(retired)) throw new InvalidOperationException($"cannot retire existing module {retired.Value}");
                var pin = FrozenStateWriter.ReadCurrentBytes(root, retired)
                    ?? throw new InvalidOperationException($"selector {retired.Value} is not a registered frozen-state member");
                _ = LoadState(retired, pin);
                backups.Add(retired, pin);
                foreach (var file in snapshot.Files.Values.Where(static file => LeanClosureValidator.IsReportLean(file.Path.Value)))
                    if (LeanSourceCatalog.ParseFileImports(file).Contains(LeanImportClosure.ModuleName(retired)))
                        throw new InvalidOperationException($"module {file.Path.Value} still imports retired registration {retired.Value}");
            }
            var mathlibOnly = measure is not null ? measure(root, measurementReports, planned)
                : AttachMeasurements(root, options, measurementReports, planned);
            foreach (var (path, record) in planned)
            {
                FrozenStateRecord.ValidateDeclarations(record.Declarations);
                record.ValidatePairedStatements(truth!.Report.Files[path]);
                // The issued writer checks retained measurements against the locked previous state.
                if (!options.PrepareRepin && !mathlibOnly.Contains(path) && previousPairs.TryGetValue(path, out var pairs) && record.Declarations.Any(declaration =>
                        pairs.Contains(declaration.Identity) && declaration.StrictOmega is null))
                    throw new FormatException($"selector {path.Value} update would discard strict_omega measurement");
            }
            if (options.PrepareRepin)
            {
                var plans = selected.Select(path => new
                {
                    module = path.Value,
                    mathlib_only = mathlibOnly.Contains(path),
                    previous = Encoding.UTF8.GetString(backups[path]!.Value.AsSpan()),
                    candidate = Encoding.UTF8.GetString(FrozenStateRecord.Encode(
                        planned[path].StatementId, planned[path].Declarations).AsSpan()),
                });
                return new(true, JsonSerializer.Serialize(plans) + "\n", string.Empty);
            }
            using var writeGuard = FrozenStateWriter.AcquireWriteGuard(root);
            foreach (var (path, previous) in backups)
            {
                var actual = FrozenStateWriter.ReadCurrentBytes(root, path);
                if (actual.HasValue != previous.HasValue
                    || actual.HasValue && !actual.Value.AsSpan().SequenceEqual(previous!.Value.AsSpan()))
                    throw new InvalidOperationException($"selector {path.Value} changed while preparing the write");
            }
            var changed = 0;
            var added = 0;
            var written = new List<RepoPath>();
            try
            {
                foreach (var (path, record) in planned)
                    if (FrozenStateWriter.Write(root, path, record.StatementId, record.Declarations))
                    {
                        written.Add(path);
                        if (backups[path] is null) added++; else changed++;
                    }
                foreach (var path in options.Retirements)
                    if (FrozenStateWriter.Delete(root, path)) written.Add(path);
            }
            catch
            {
                foreach (var path in written) FrozenStateWriter.Restore(root, path, backups[path]);
                throw;
            }
            return new(true, Summary(selected.Length, changed, added, selected.Length - changed - added)
                + (options.Retirements.IsEmpty ? string.Empty : $"LEDGER_RETIRE registrations={options.Retirements.Length}\n"), string.Empty);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or IOException or InvalidDataException
            or InvalidOperationException or JsonException or UnauthorizedAccessException or TimeoutException or KeyNotFoundException
            or DagLedgerCommandPreparation.RepositoryUnavailableException)
        {
            return new(false, Summary(0, 0, 0, 0, 1), "LEDGER_ALIGN_FAILED " + exception.Message
                + (exception.InnerException is null ? string.Empty : " Cause: " + exception.InnerException.Message) + "\n");
        }
    }

    private static IReadOnlySet<RepoPath> AttachMeasurements(string root, AlignOptions options,
        IReadOnlyDictionary<RepoPath, LeanFileReport> reports, IDictionary<RepoPath, FrozenStateRecord> records)
    {
        if (reports.Count == 0 || options.Selectors.IsEmpty
            || Environment.GetEnvironmentVariable("STRATALINT_FROZEN_REFRESH_MEASURER") is not { } pinnedMeasurer)
            return FrozenDependencyMeasurement.Attach(root, reports, records, null);

        if (options.Adds.IsEmpty)
            return FrozenDependencyMeasurement.Attach(root, reports, records, pinnedMeasurer);

        var mathlibOnly = new HashSet<RepoPath>();
        foreach (var group in reports.GroupBy(report => options.Selectors.Contains(report.Key)))
            mathlibOnly.UnionWith(FrozenDependencyMeasurement.Attach(root, group.ToDictionary(), records,
                group.Key ? pinnedMeasurer : null));
        return mathlibOnly;
    }

    private static bool HasSharedMeasuredDeclaration(FrozenStateRecord existing, FrozenStateRecord candidate)
    {
        var measuredIdentities = existing.Declarations
            .Where(static declaration => declaration.Axioms is not null || declaration.Libraries is not null)
            .Select(static declaration => declaration.Identity).ToHashSet();
        return candidate.Declarations.Any(declaration => measuredIdentities.Contains(declaration.Identity));
    }

    private static CommandResult PrepareIssued(string root, string verifier, TruthContext truth,
        RepoPath[] selected, bool repin)
    {
        var plans = new List<JsonElement>();
        foreach (var batch in selected.Chunk(16))
        {
            var rows = batch.Select(path => new
            {
                path = path.Value,
                source = truth.Snapshot.Files[path].Text,
                imports = truth.Report.Files[path].Imports,
                declarations = truth.Report.Files[path].Declarations.Select(d => new
                {
                    name_key = d.NameKey, kind = d.Kind, statement_id = d.PrecomputedStatementId,
                    include_in_statement = d.IncludeInStatement, axioms = d.Axioms,
                    type_sha256 = d.StatementTypeAddress,
                }),
            });
            var result = StrataLint.Runtime.BoundedProcessRunner.Run(verifier,
                ["prepare-frozen", repin ? "--repin" : "--add"], root, TimeSpan.FromMinutes(20),
                Array.MaxLength, JsonSerializer.SerializeToUtf8Bytes(rows));
            if (result.ExitCode != 0)
                throw new FormatException(Encoding.UTF8.GetString(result.StandardError));
            using var response = JsonDocument.Parse(result.StandardOutput);
            if (!repin) return new(true, response.RootElement.GetRawText() + "\n", string.Empty);
            var items = response.RootElement.EnumerateArray().ToArray();
            if (items.Length != batch.Length || !items.Select(item => item.GetProperty("module").GetString())
                .SequenceEqual(batch.Select(path => path.Value), StringComparer.Ordinal))
                throw new FormatException("incomplete or unordered frozen plan");
            plans.AddRange(items.Select(item => item.Clone()));
        }
        return new(true, JsonSerializer.Serialize(plans) + "\n", string.Empty);
    }

    private static Dictionary<RepoPath, (TruthState State, FrozenStateRecord Record)> Project(
        string executable, TruthContext truth, RepoPath[] selected)
    {
        var pending = selected.ToDictionary(path => path.Value, StringComparer.Ordinal);
        var result = StrataLint.Runtime.BoundedProcessRunner.Run(executable, ["project-frozen"],
            Directory.GetCurrentDirectory(), StrataLint.Runtime.BoundedProcessRunner.HangDetectionBudget,
            64 * 1024 * 1024, writeInput: (input, cancellation) =>
            {
                foreach (var path in selected)
                {
                    cancellation.ThrowIfCancellationRequested();
                    JsonSerializer.Serialize(input, new
                    {
                        path = path.Value,
                        source = truth.Snapshot.Files[path].Text,
                        declarations = truth.Report.Files[path].Declarations.Select(d => new
                        {
                            name_key = d.NameKey,
                            kind = d.Kind,
                            statement_id = d.PrecomputedStatementId,
                            include_in_statement = d.IncludeInStatement,
                            axioms = d.Axioms,
                        }),
                    });
                    input.WriteByte(10);
                }
            });
        if (result.ExitCode != 0)
            throw new FormatException(Encoding.UTF8.GetString(result.StandardError));
        using var document = JsonDocument.Parse(result.StandardOutput);
        var records = new Dictionary<RepoPath, (TruthState, FrozenStateRecord)>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = item.GetProperty("path").GetString();
            if (name is null || !pending.Remove(name, out var path))
                throw new FormatException("unexpected or duplicate frozen module");
            var state = item.GetProperty("state").GetString() switch
            {
                "Closed" => TruthState.Closed,
                "Tail" => TruthState.Tail,
                "Open" => TruthState.Open,
                _ => throw new FormatException("invalid projected truth state"),
            };
            var id = item.GetProperty("statement_id").GetString();
            if (id is null || !FrozenHashSyntax.IsSha256(id))
                throw new FormatException("invalid projected statement address");
            var declarations = item.GetProperty("declarations").Deserialize<ImmutableArray<FrozenDeclaration>>();
            if (state is TruthState.Closed) FrozenStateRecord.ValidateDeclarations(declarations);
            records.Add(path, (state, new FrozenStateRecord(StatementId.Create(id), declarations)));
        }
        if (pending.Count != 0) throw new FormatException("missing projected frozen module");
        return records;
    }

    private static FrozenStateRecord LoadState(RepoPath path, ImmutableArray<byte> bytes) =>
        FrozenStateRecordLoader.Load(new(FrozenStatePath.FromModulePath(path), bytes, Encoding.UTF8.GetString(bytes.AsSpan())));

    private static AlignOptions ParseArguments(IReadOnlyList<string> arguments)
    {
        string? report = null;
        var refresh = false;
        var prepareRepin = false;
        var selectors = ImmutableArray.CreateBuilder<RepoPath>();
        var adds = ImmutableArray.CreateBuilder<RepoPath>();
        var retirements = ImmutableArray.CreateBuilder<RepoPath>();
        for (var index = 0; index < arguments.Count; index++)
            switch (arguments[index])
            {
                case "--candidate-lean-report" when ++index < arguments.Count && report is null: report = arguments[index]; break;
                case "--refresh-annotations" when !refresh: refresh = true; break;
                case "--prepare-repin" when !prepareRepin: prepareRepin = true; break;
                case "--selector" when ++index < arguments.Count: selectors.Add(Module(arguments[index])); break;
                case "--add" when ++index < arguments.Count: adds.Add(Module(arguments[index])); break;
                case "--retire-registration" when ++index < arguments.Count: retirements.Add(Module(arguments[index])); break;
                default: throw Usage();
            }
        var selectionCount = selectors.Count + adds.Count + retirements.Count;
        if (selectionCount == 0 || (selectors.Count + adds.Count > 0 && string.IsNullOrWhiteSpace(report))) throw Usage();
        if (refresh && (adds.Count > 0 || retirements.Count > 0)) throw Usage();
        if (prepareRepin && (refresh || selectors.Count != selectionCount)) throw Usage();
        if (selectors.Concat(adds).Concat(retirements).GroupBy(static path => path).Any(static group => group.Count() != 1))
            throw new InvalidOperationException("duplicate or conflicting module selector");
        return new(report, selectors.ToImmutable(), adds.ToImmutable(), retirements.ToImmutable(), refresh, prepareRepin);
    }

    private static RepoPath Module(string value)
    {
        if (!RepoPath.TryCreate(value, out var path)) throw new FormatException("module selector is not canonical: " + value);
        _ = FrozenStatePath.FromModulePath(path);
        return path;
    }
    private static InvalidOperationException Usage() => new("USAGE: StrataLint ledger-align [--candidate-lean-report FILE] "
        + "(--selector MODULE | --add MODULE | --retire-registration MODULE)... "
        + "(report required for --selector or --add). Use --refresh-annotations with --selector to preserve existing pins.");
    private static string Summary(int considered, int changed, int added, int unchanged, int conflicts = 0) =>
        $"LEDGER_ALIGN selectors_considered={considered} changed={changed} added={added} unchanged={unchanged} conflicts={conflicts}\n";
    private sealed record AlignOptions(string? ReportPath, ImmutableArray<RepoPath> Selectors,
        ImmutableArray<RepoPath> Adds, ImmutableArray<RepoPath> Retirements, bool RefreshAnnotations, bool PrepareRepin);
}
