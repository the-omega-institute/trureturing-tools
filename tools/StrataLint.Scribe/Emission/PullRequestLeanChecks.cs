using System.Collections.Immutable;
using System.Text.Json;
using StrataLint.Engine;

namespace StrataLint.Scribe;

internal sealed record PullRequestLeanPlan(ImmutableArray<string> Targets, ImmutableArray<string> Programs,
    ImmutableArray<string> Paths, ImmutableDictionary<string, string[]> Definitions)
{
    internal bool ProjectionAffected { get; init; }
}

internal static class PullRequestLeanChecks
{
    private const string Inspector = "tools/lean-inspector/";
    private const string Interface = "tools/lean-inspector-interface/";

    // Resolve Lake's module name independently of whether the file survived the diff.
    private static string? Module(string path)
    {
        if (LeanClosureValidator.IsReportLean(path)) return path[..^5].Replace('/', '.');
        if (!path.EndsWith(".lean", StringComparison.Ordinal) || path.EndsWith("/lakefile.lean", StringComparison.Ordinal))
            return null;
        if (path.StartsWith("src/", StringComparison.Ordinal)) return path[4..^5].Replace('/', '.');
        var prefix = path.StartsWith(Inspector, StringComparison.Ordinal) ? Inspector : Interface;
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..^5].Replace('/', '.') : null;
    }

    private static RepositorySnapshot Sources(string root)
    {
        var raw = GitRepositorySnapshotReader.ReadCurrent(root, readContents: path => Module(path) is not null
            || FrozenStatePath.IsUnderRoot(path) || path == ReportProducerScope.InputManifest,
            pathspecs: ["D5", "Reg", "src", "Trureturing.lean", Inspector, Interface, "Golden/Frozen/state",
                ReportProducerScope.InputManifest, ":(glob)Meta/*"]);
        return SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded accepted => accepted.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
        };
    }

    internal static ImmutableArray<string> ExpandReleasePaths(string root, ImmutableArray<string> paths, string? baseRevision)
    {
        if (!paths.Contains(ToolsRelease.PinPath)) return paths;
        if (baseRevision is null) throw new InvalidDataException("a tools release change requires a base commit");
        return [.. paths.Where(path => !path.StartsWith("tools/", StringComparison.Ordinal)),
            .. ToolsRelease.Changes(root, baseRevision).Select(change => change.Path)];
    }

    // Once the archives have been compared, the lock is provenance for the selected
    // inputs. Admission still needs the expanded change set including the lock.
    internal static RawChangeSet SemanticChanges(RawChangeSet expanded) => expanded.ContainsPath(ToolsRelease.PinPath)
        ? RawChangeSet.CreateWithKinds(expanded.Entries.Where(change => change.Path.Value != ToolsRelease.PinPath)
            .Select(change => (change.Path.Value, change.Kind)))
        : expanded;

    internal static int Plan(string root, ImmutableArray<string> paths, TextWriter output, string? baseRevision = null)
    {
        var changes = SemanticChanges(RawChangeSet.Create(ExpandReleasePaths(root, paths, baseRevision)));
        var frozenPaths = changes.Paths.Select(static path => path.Value)
            .Where(FrozenStatePath.IsUnderRoot).ToHashSet(StringComparer.Ordinal);
        var needImports = frozenPaths.Count > 0 || changes.Paths.Any(path => Module(path.Value) is not null);
        var raw = GitRepositorySnapshotReader.ReadCurrent(root, readContents: path =>
            needImports && Module(path) is not null
            || frozenPaths.Contains(path)
            || path == ReportProducerScope.InputManifest || path.StartsWith("Meta/", StringComparison.Ordinal)
            || path.StartsWith("Golden/Projection/", StringComparison.Ordinal));
        var snapshot = Decode(raw);
        var baseline = baseRevision is null || frozenPaths.Count == 0 ? null
            : Decode(GitRepositorySnapshotReader.ReadRevision(root, baseRevision, [.. frozenPaths]));
        var plan = CreatePlan(root, snapshot, changes, baseline: baseline);
        output.WriteLine(JsonSerializer.Serialize(plan, JsonSerializerOptions.Web));
        return 0;
    }

    private static RepositorySnapshot Decode(RawRepositorySnapshot raw) => SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded accepted => accepted.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
        };

    internal static PullRequestLeanPlan CreatePlan(string root, RepositorySnapshot snapshot, RawChangeSet changes,
        Func<bool>? installedProjection = null, IReadOnlySet<string>? unchangedModules = null,
        RepositorySnapshot? moduleSources = null, RepositorySnapshot? baseline = null)
    {
        ImmutableArray<string> paths = [.. changes.Paths.Select(path => path.Value)];
        var scribePaths = paths.ToHashSet(StringComparer.Ordinal);
        foreach (var path in paths.Where(path => path.StartsWith("Blueprint/", StringComparison.Ordinal)))
        {
            var stem = path.EndsWith(".md", StringComparison.Ordinal) ? path[..^3]
                : path.EndsWith(".scribe.cs", StringComparison.Ordinal) ? path[..^10] : null;
            if (stem is null) continue;
            if (snapshot.TryGetFile(stem + ".md", out _) && !snapshot.TryGetFile(stem + ".scribe.cs", out _))
                throw new InvalidDataException("Blueprint markdown has no matching .scribe.cs source: " + stem + ".md");
            scribePaths.Add(stem + ".scribe.cs");
        }
        // Only archived import seeds can be unchanged. Keep the complete delta for projection and governance.
        var changed = paths.Where(path => unchangedModules?.Contains(path) != true)
            .Select(Module).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var programs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (FrozenStatePath.IsUnderRoot(path))
            {
                if (FrozenStatePath.TryToModulePath(path, out var owner)
                    && snapshot.Files.ContainsKey(owner) && Module(owner.Value) is { } module)
                {
                    // SL-008 still needs the owner's current report. Its consumers depend on Lean
                    // sources and frozen identities, neither of which an annotation edit changes.
                    if (LeanClosureValidator.IsReportLean(owner.Value)
                        && AnnotationOnlyChange(path, snapshot, baseline))
                        targets.Add(module);
                    else
                        changed.Add(module);
                }
                else if (snapshot.TryGetFile(path, out _))
                    throw new InvalidDataException("invalid frozen state owner: " + path);
            }
            if (path.StartsWith("D5/", StringComparison.Ordinal) && path.EndsWith(".lean", StringComparison.Ordinal)
                && snapshot.TryGetFile("Reg/" + path, out var mirror))
                targets.Add(LeanImportClosure.ModuleName(mirror.Path));
        }
        if (changed.Count > 0)
            AddAffectedModules(moduleSources ?? snapshot, changed, targets, programs,
                includeInternal: paths.Any(path => path.StartsWith("src/", StringComparison.Ordinal) && Module(path) is not null));
        var selected = ScribeDefinitionSelector.Select(
            path => snapshot.TryGetFile(path, out var file) ? file.RawBytes.ToArray() : null, scribePaths);
        if (!selected.IsSuccess) throw new InvalidDataException(selected.Failure);
        var definitions = selected.Paths.IsEmpty ? ImmutableDictionary<string, string[]>.Empty
            : ScribeLeanInputs.ByDefinition(root, selected,
                RegisteredCheckMaterials.ReadScribeSdkRules(snapshot, changes, AppContext.BaseDirectory));
        targets.UnionWith(definitions.Values.SelectMany(static roots => roots));
        var projectionAffected = installedProjection?.Invoke() ?? StatementProjectionReconciliation.IsAffectedBy(snapshot, changes);
        if (projectionAffected)
            targets.UnionWith(StatementProjectionFixtureLoader.LoadStatements(root).Keys.Select(LeanImportClosure.ModuleName));
        if (targets.Count > 0 && snapshot.TryGetFile(RepositoryRules.AxiomDebtPath, out var debt))
            targets.Add(LeanImportClosure.ModuleName(debt.Path));
        return new([.. targets.Order(StringComparer.Ordinal)], [.. programs.Order(StringComparer.Ordinal)],
            selected.Paths, definitions) { ProjectionAffected = projectionAffected };
    }

    private static bool AnnotationOnlyChange(string path, RepositorySnapshot snapshot, RepositorySnapshot? baseline)
    {
        if (baseline is null || !baseline.TryGetFile(path, out var previous)
            || !previous.ContentWasRead || !snapshot.TryGetFile(path, out var current) || !current.ContentWasRead
            || current.RawBytes.AsSpan().SequenceEqual(previous.RawBytes.AsSpan()))
            return false;

        var before = FrozenStateRecordLoader.Load(previous);
        var after = FrozenStateRecordLoader.Load(current);
        return before.StatementId == after.StatementId && before.HasInventory(after.Declarations);
    }

    internal static void AddAffectedModules(RepositorySnapshot snapshot, HashSet<string> changed,
        HashSet<string> targets, HashSet<string> programs, bool includeInternal)
    {
        var consumers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in snapshot.Files.Values)
        {
            if (!includeInternal && file.Path.Value.StartsWith("src/", StringComparison.Ordinal)) continue;
            if (Module(file.Path.Value) is not { } name) continue;
            sources.Add(name, file.Path.Value);
            IEnumerable<string> dependencies = LeanSourceCatalog.ParseFileImports(file);
            if (RepositoryRules.TryHeader(file, out var header)
                && UtilitySyntax.TryParse(header.Utility, out var utility, out _) && utility is not null)
                dependencies = dependencies.Concat(UtilityDeclarationValidator.DeclarationReferences(utility)
                    .Select(static reference => LeanImportClosure.ModuleName(reference.Path)));
            foreach (var dependency in dependencies)
            {
                if (!consumers.TryGetValue(dependency, out var importers))
                    consumers[dependency] = importers = new(StringComparer.Ordinal);
                importers.Add(name);
            }
        }

        var pending = new Queue<string>(changed);
        while (pending.TryDequeue(out var name))
        {
            if (sources.TryGetValue(name, out var path))
            {
                if (LeanClosureValidator.IsReportLean(path)) targets.Add(name);
                else programs.Add(name);
            }
            else if (snapshot.TryGetFile(FrozenStatePath.Root + name.Replace('.', '/') + ".lean.json", out _))
                throw new InvalidDataException("frozen module is missing: " + name);
            if (consumers.TryGetValue(name, out var importers))
                foreach (var importer in importers)
                    if (changed.Add(importer)) pending.Enqueue(importer);
        }
    }

    internal static ImmutableArray<RuleFinding> ProofFindings(LeanAxiomReport report) =>
        RepositoryRules.Sorry(report).AddRange(RepositoryRules.Axioms(report));

    internal static int Check(string root, string? artifact, ImmutableArray<string> targets,
        ImmutableArray<string> paths, TextWriter output, TextWriter error)
    {
        if (targets.IsEmpty)
        {
            if (artifact is not null)
                throw new InvalidDataException("omit --report when the Lean target manifest is empty");
            var selection = ScribeDefinitionSelector.Select(root, paths);
            if (!selection.IsSuccess)
                throw new InvalidDataException(selection.Failure);
            if (!selection.Paths.IsEmpty)
                throw new InvalidDataException("selected Scribe definitions require Lean targets");
            return ScribeContentChecks.Run(root, paths, LeanAxiomReport.CreateScoped(new Dictionary<string, LeanFileReport>()), true, output, error);
        }
        if (artifact is null)
            throw new InvalidDataException("nonempty Lean targets require --report");

        var snapshot = Sources(root);
        var scope = LeanReportScope.Create(snapshot, targets.Select(RepoPath.CreateKnown));
        var report = RawLeanReportArtifact.ReadFileForScope(artifact, scope, validateMaterials: true);
        var lean = LeanClosureValidator.Validate(scope.SourceSnapshot, report) switch
        {
            LeanValidationOutcome.Accepted accepted => accepted.Capability,
            LeanValidationOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
        };
        var frozen = snapshot.Files.Values.Where(file => FrozenStatePath.TryToModulePath(file.Path.Value, out var owner)
            && scope.Paths.Contains(owner));
        var findings = RepositoryRules.FrozenStates(scope.SourceSnapshot, lean, frozen).AddRange(ProofFindings(report));
        foreach (var finding in findings) error.WriteLine(finding.Path + ": " + finding.Message);
        if (!findings.IsEmpty) return 1;
        var emitted = ScribeEmitter.EmitPaths(root, paths, true, output, error, report);
        return emitted != 0 ? emitted : ScribeContentChecks.Run(root, paths, report, true, output, error);
    }
}
