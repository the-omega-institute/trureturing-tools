using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Runtime;

namespace StrataLint.Engine;

/// <summary>
/// An independently selected set of Lean module paths and its source-derived
/// utility inputs and repository import closure. Report consumers construct this value from
/// their explicit request targets; a report cannot enlarge its own scope.
/// </summary>
internal sealed class LeanReportScope
{
    private LeanReportScope(RepositorySnapshot sourceSnapshot, ImmutableArray<RepoPath> targets,
        ImmutableHashSet<RepoPath> paths)
    {
        SourceSnapshot = sourceSnapshot;
        Targets = targets;
        Paths = paths;
    }

    internal RepositorySnapshot SourceSnapshot { get; }

    internal ImmutableHashSet<RepoPath> Paths { get; }

    internal ImmutableArray<RepoPath> Targets { get; }

    internal static LeanReportScope CreateIssued(RepositorySnapshot inventory, IEnumerable<RepoPath> targets,
        string root, string executable)
    {
        var requested = targets.Distinct().OrderBy(path => path.Value, StringComparer.Ordinal).ToImmutableArray();
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            targets = requested.Select(path => path.Value),
            paths = inventory.Files.Keys.Select(path => path.Value),
            manifest = inventory.TryGetFile(ReportProducerScope.InputManifest, out var declaration) ? declaration.Text : null,
            unavailable = inventory.Files.Values.Where(item => item.RawBytes.IsDefault).Select(item => item.Path.Value),
            supplied = inventory.Files.Values.Where(item => item.ContentWasRead
                    && item.Path.Value.EndsWith(".lean", StringComparison.Ordinal))
                .ToDictionary(item => item.Path.Value, item => item.Text, StringComparer.Ordinal),
        });
        var response = BoundedProcessRunner.Run(executable, ["scope-frozen"], root,
            BoundedProcessRunner.HangDetectionBudget, Array.MaxLength, request);
        if (response.ExitCode != 0)
            throw new InvalidOperationException(Encoding.UTF8.GetString(response.StandardError).TrimEnd());
        using var document = JsonDocument.Parse(response.StandardOutput);
        var result = document.RootElement;
        if (!result.GetProperty("targets").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(requested.Select(path => path.Value), StringComparer.Ordinal))
            throw new InvalidDataException("issued scope changed the requested targets");
        var files = inventory.Files.ToBuilder();
        var dependencies = result.GetProperty("dependencies").EnumerateArray()
            .Select(item => RepoPath.CreateKnown(item.GetString()!)).ToImmutableHashSet();
        if (dependencies.Any(path => !path.Value.EndsWith(".lean", StringComparison.Ordinal)
            || !files.TryGetValue(path, out var dependency) || dependency.RawBytes.IsDefault))
            throw new InvalidDataException("unexpected dependency in issued scope");
        foreach (var item in result.GetProperty("loaded").EnumerateObject())
        {
            var path = RepoPath.CreateKnown(item.Name);
            if (!files.TryGetValue(path, out var file) || file.ContentWasRead
                || !(LeanClosureValidator.IsReportLean(path.Value) || dependencies.Contains(path)))
                throw new InvalidDataException("unexpected source in issued scope: " + item.Name);
            var text = item.Value.GetString() ?? throw new InvalidDataException("expected source text");
            files[path] = new RepositoryFile(path, ImmutableArray.CreateRange(Encoding.UTF8.GetBytes(text)), text);
        }
        var selected = result.GetProperty("paths").EnumerateArray()
            .Select(item => RepoPath.CreateKnown(item.GetString()!)).ToImmutableHashSet();
        if (selected.Count != result.GetProperty("paths").GetArrayLength()
            || !selected.IsSupersetOf(requested) || selected.Any(path => !LeanClosureValidator.IsReportLean(path.Value)
                || !files.TryGetValue(path, out var file) || !file.ContentWasRead))
            throw new InvalidDataException("incomplete issued report scope");
        return new(RepositorySnapshot.Create(files.ToImmutable(), inventory.PathInventory), requested, selected);
    }

    internal static LeanReportScope Create(
        RepositorySnapshot sourceSnapshot,
        IEnumerable<RepoPath> requestedTargets,
        Func<RepoPath, RepositoryFile>? readSource = null)
    {
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        ArgumentNullException.ThrowIfNull(requestedTargets);

        var roots = requestedTargets
            .Distinct()
            .OrderBy(static path => path.Value, StringComparer.Ordinal)
            .ToImmutableArray();
        if (roots.IsEmpty)
            throw new ArgumentException("scoped Lean report targets must be nonempty", nameof(requestedTargets));

        var dependencySources = LeanReportDependencySources.Select(sourceSnapshot).ToHashSet();
        var modules = sourceSnapshot.Files
            .Where(item => LeanClosureValidator.IsReportLean(item.Key.Value) || dependencySources.Contains(item.Key))
            .ToDictionary(
                static item => LeanImportClosure.ModuleName(item.Key),
                static item => (Path: item.Key, File: item.Value),
                StringComparer.Ordinal);
        var pending = new Stack<RepoPath>();
        foreach (var root in roots)
        {
            if (!LeanClosureValidator.IsReportLean(root.Value)
                || !sourceSnapshot.Files.ContainsKey(root))
            {
                throw new InvalidOperationException(
                    $"scoped Lean report target does not exist or is not a report module: {root.Value}");
            }

            pending.Push(root);
        }

        var paths = ImmutableHashSet.CreateBuilder<RepoPath>();
        var visited = new HashSet<RepoPath>();
        var loadedSources = readSource is null ? null : sourceSnapshot.Files.ToBuilder();
        while (pending.TryPop(out var path))
        {
            if (!visited.Add(path)) continue;
            if (LeanClosureValidator.IsReportLean(path.Value)) paths.Add(path);
            var source = readSource is null ? sourceSnapshot.Files[path] : readSource(path);
            if (source.Path != path || !source.ContentWasRead)
                throw new InvalidOperationException("scoped Lean report source bytes are unavailable: " + path.Value);
            if (loadedSources is not null) loadedSources[path] = source;
            if (RepositoryRules.TryHeader(source.Text, out var header)
                && UtilitySyntax.TryParse(header.Utility, out var utility, out _)
                && utility is not null)
            {
                IEnumerable<Gid> references = roots.Contains(path)
                    ? UtilityDeclarationValidator.DeclarationReferences(utility)
                    : utility is { BasisKind: UtilityBasisKind.Refutes, Claim: { } claim, Result: not null }
                        ? [claim]
                        : Enumerable.Empty<Gid>();
                foreach (var reference in references)
                {
                    if (!sourceSnapshot.Files.ContainsKey(reference.Path))
                        throw new InvalidOperationException("scoped Lean report utility input source is missing: " + reference.Path.Value);
                    pending.Push(reference.Path);
                }
            }
            var imports = LeanSourceCatalog.ParseFileImports(source);
            foreach (var import in imports)
            {
                if (modules.TryGetValue(import, out var dependency))
                {
                    pending.Push(dependency.Path);
                    continue;
                }

                // Repository-owned Lean modules have a path in the source
                // snapshot.  A missing one is a broken authoritative closure;
                // package/toolchain imports are intentionally external.
                if (IsRepositoryModule(import))
                {
                    throw new InvalidOperationException(
                        $"scoped Lean report import closure is missing module {import} imported by {path.Value}");
                }
            }
        }

        var loadedSnapshot = loadedSources is null ? sourceSnapshot
            : RepositorySnapshot.Create(loadedSources.ToImmutable(), sourceSnapshot.PathInventory);
        return new LeanReportScope(loadedSnapshot, roots, paths.ToImmutable());
    }

    private static bool IsRepositoryModule(string module) =>
        module == "Trureturing"
        || module.StartsWith("D5.", StringComparison.Ordinal)
        || module.StartsWith("Reg.", StringComparison.Ordinal);

}
