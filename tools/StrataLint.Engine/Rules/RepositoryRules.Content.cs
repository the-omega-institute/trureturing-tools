using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Trureturing.Truth;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    [FindingEdge(FindingEdgeKind.Local)]
    internal static ImmutableArray<RuleFinding> FormulaValidation(CurrentRuleContext context) =>
        ValidateRegisteredFormulas(context, AppContext.BaseDirectory);

    internal static ImmutableArray<RuleFinding> ValidateRegisteredFormulas(CurrentRuleContext context, string applicationDirectory)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        RepositoryFile[] materials;
        try { materials = RegisteredCheckMaterials.Read(context.Current, "SL-015", applicationDirectory); }
        catch (InvalidDataException exception)
        {
            return [new RuleFinding(RegisteredCheckMaterials.PathIn(context.Current), exception.Message)];
        }
        foreach (var material in materials)
        {
            var path = material.Path;
            if (HistoricalTheoryPaths.IsAuxiliaryData(path)
                || RepositoryPathPolicy.Validate(path, context.Policy) is not null
                || !path.Value.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }

            ValidateFormulas(path.Value, material.Text, findings);
        }

        return findings.ToImmutable();
    }

    [FindingEdge(FindingEdgeKind.Local)]
    internal static ImmutableArray<RuleFinding> GidCharacterSet(CurrentRuleContext context)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, file) in context.Current.Files.OrderBy(item => item.Key.Value, StringComparer.Ordinal))
        {
            if (HistoricalTheoryPaths.IsAuxiliaryData(path)
                || RepositoryPathPolicy.Validate(path, context.Policy) is not null
                || !TryHeader(file.Text, out var header))
            {
                continue;
            }

            if (!SafeFieldPattern.IsMatch(header.Gid))
            {
                findings.Add(new RuleFinding(path.Value, "GID violates the machine-field character set"));
            }
        }

        return findings.ToImmutable();
    }

    [FindingEdge(FindingEdgeKind.Local)]
    internal static ImmutableArray<RuleFinding> HeaderAnchorCanonicality(CurrentRuleContext context)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, file) in context.Current.Files.OrderBy(item => item.Key.Value, StringComparer.Ordinal))
        {
            if (HistoricalTheoryPaths.IsAuxiliaryData(path)
                || RepositoryPathPolicy.Validate(path, context.Policy) is not null
                || !TryHeader(file.Text, out var header))
            {
                continue;
            }

            foreach (var anchor in header.Anchors)
            {
                if (!Anchor.IsExternalFamily(anchor)
                    || Anchor.TryParseCanonical(anchor) is AnchorParseResult.Invalid)
                {
                    findings.Add(new RuleFinding(
                        path.Value,
                        $"anchor '{anchor}' is not a canonical external anchor"));
                }
            }
        }

        return findings.ToImmutable();
    }

    [FindingEdge(FindingEdgeKind.Interaction)]
    internal static ImmutableArray<RuleFinding> DuplicateGidCollisions(CurrentRuleContext context)
    {
        var seenGids = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (path, file) in context.Current.Files.OrderBy(item => item.Key.Value, StringComparer.Ordinal))
        {
            if (HistoricalTheoryPaths.IsAuxiliaryData(path)
                || RepositoryPathPolicy.Validate(path, context.Policy) is not null
                || !TryHeader(file.Text, out var header)
                || !SafeFieldPattern.IsMatch(header.Gid))
            {
                continue;
            }

            if (!seenGids.TryGetValue(header.Gid, out var paths))
            {
                paths = new List<string>();
                seenGids.Add(header.Gid, paths);
            }

            paths.Add(path.Value);
        }

        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var duplicate in seenGids.Where(item =>
                     item.Value.Count > 1))
        {
            var locations = string.Join(", ", duplicate.Value.Order(StringComparer.Ordinal));
            foreach (var path in duplicate.Value)
            {
                findings.Add(new RuleFinding(path, $"duplicate GID {duplicate.Key} at {locations}"));
            }
        }

        return findings.ToImmutable();
    }

    [FindingEdge(FindingEdgeKind.Interaction)]
    internal static ImmutableArray<RuleFinding> EvidenceSelectorCollisions(CurrentRuleContext context)
    {
        var evidence = new Dictionary<(string Coordinates, string Selector), List<string>>();
        foreach (var (path, _) in context.Current.Files.OrderBy(item => item.Key.Value, StringComparer.Ordinal))
        {
            if (RepositoryPathPolicy.Validate(path, context.Policy) is not null
                || !RepositoryPathPolicy.TryResolve(path, context.Policy, out var gid)
                || gid is null
                || !gid.Value.Contains("/E/", StringComparison.Ordinal))
            {
                continue;
            }

            var gidText = gid.Value;
            var separator = gidText.LastIndexOf("--", StringComparison.Ordinal);
            var dot = separator < 0 ? -1 : gidText.LastIndexOf('.', separator);
            if (dot <= 0)
            {
                continue;
            }

            var key = (gidText[..dot], gidText[(dot + 1)..separator]);
            if (!evidence.TryGetValue(key, out var paths))
            {
                paths = new List<string>();
                evidence.Add(key, paths);
            }

            paths.Add(path.Value);
        }

        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var collision in evidence.Where(item => item.Value.Count > 1))
        {
            foreach (var path in collision.Value)
            {
                findings.Add(new RuleFinding(
                    path,
                    "evidence selector has multiple artifact kinds: "
                    + string.Join(", ", collision.Value.Order(StringComparer.Ordinal))));
            }
        }

        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> Literature(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled && QueryPattern.MatchTimeout == Regex.InfiniteMatchTimeout
            && CasePattern.MatchTimeout == Regex.InfiniteMatchTimeout
            && ArxivPattern.MatchTimeout == Regex.InfiniteMatchTimeout)
            return IssuedLiterature.Read(context.Current);

        const string path = "Library/queries.yaml";
        if (!context.Current.TryGetFile(path, out var file))
        {
            return ImmutableArray.Create(new RuleFinding(path, "required governance document is missing"));
        }

        Dictionary<string, object?> root;
        try
        {
            root = (Dictionary<string, object?>)YamlSubsetParser.Parse(file.Text);
        }
        catch (FormatException exception)
        {
            return ImmutableArray.Create(new RuleFinding(path, exception.Message));
        }

        if (!root.TryGetValue("queries", out var rawQueries) || rawQueries is not List<object?> queries)
        {
            return ImmutableArray.Create(new RuleFinding(path, "queries must be a list"));
        }

        var tasks = CollectTaskCodes(context.Current);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawQuery in queries)
        {
            if (rawQuery is not Dictionary<string, object?> query
                || !query.TryGetValue("id", out var rawId)
                || rawId is not string id)
            {
                findings.Add(new RuleFinding(path, "query entry needs an id"));
                continue;
            }

            if (!QueryPattern.IsMatch(id) || !ids.Add(id))
            {
                findings.Add(new RuleFinding(path, $"invalid or duplicate query id {id}"));
            }

            query.TryGetValue("target_gid", out var rawTarget);
            var target = rawTarget as string;
            Gid? targetGid = null;
            if (target is null || !Gid.TryParse(target, out targetGid))
            {
                var reason = target is null
                    ? "target_gid is missing"
                    : target.StartsWith("D5/E/", StringComparison.Ordinal)
                        && !target.Contains("--", StringComparison.Ordinal)
                            ? "Evidence GID needs an explicit supported artifact kind tag"
                            : "target inverse is not an identity";
                findings.Add(new RuleFinding(path, $"query {id} has noncanonical target: {reason}"));
            }

            ValidateQuerySource(context.Current, root, query, id, findings);

            query.TryGetValue("pending_case", out var rawPending);
            if (rawPending is string pending)
            {
                if (!CasePattern.IsMatch(pending) || !tasks.Contains(pending))
                {
                    findings.Add(new RuleFinding(path, $"query {id} has unresolved pending case {pending}"));
                }

                continue;
            }

            if (targetGid is not null && !context.Current.TryGetFile(targetGid.Path.Value, out _))
            {
                findings.Add(new RuleFinding(path, $"query {id} target GID is missing: {targetGid.Value}"));
            }

            var hasIdentifier = query.TryGetValue("doi", out var rawDoi)
                    && rawDoi is string doi
                    && Doi.TryCreate(doi, out _)
                || query.TryGetValue("arxiv", out var rawArxiv)
                    && rawArxiv is string arxiv
                    && ArxivPattern.IsMatch(arxiv);
            if (!hasIdentifier)
            {
                findings.Add(new RuleFinding(path, $"query {id} needs DOI/arXiv or a pending case"));
            }
        }

        return findings.ToImmutable();
    }

    private static class IssuedLiterature
    {
        // Keep the order of policy::literature::Step. The caller owns the parser
        // objects and formats diagnostics only when the native rule requests one.
        private enum Step
        {
            Document, Parse, Queries, Tasks, Next, Id, Target, Gid, Source, Path, SourceFile,
            Pending, Known, TargetFile, Doi, Arxiv,
            MissingDocument, ParseError, MissingList, MissingId, BadId, MissingGid, NeedsTag,
            InvalidGid, InvalidPath, MissingSource, Unresolved, MissingTarget, NoIdentifier,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Exchange exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_literature_v1")));

        internal static ImmutableArray<RuleFinding> Read(RepositorySnapshot snapshot)
        {
            const string path = "Library/queries.yaml";
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            RepositoryFile? file = null;
            Dictionary<string, object?>? root = null, query = null;
            List<object?>? queries = null;
            List<object?>.Enumerator rows = default;
            HashSet<string>? tasks = null;
            string? error = null, id = null, target = null, source = null, pending = null;
            Gid? gid = null;
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = Rule.Value(Visit);
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                rows.Dispose();
            }
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native literature result");
            return findings.ToImmutable();

            int Visit(Step step, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    string? text;
                    switch (step)
                    {
                        case Step.Document: return snapshot.TryGetFile(path, out file) ? 1 : 0;
                        case Step.Parse:
                            try
                            {
                                root = (Dictionary<string, object?>)YamlSubsetParser.Parse(file!.Text);
                                return 1;
                            }
                            catch (FormatException exception)
                            {
                                error = exception.Message;
                                return 0;
                            }
                        case Step.Queries:
                            queries = root!.GetValueOrDefault("queries") as List<object?>;
                            return queries is null ? 0 : 1;
                        case Step.Tasks:
                            tasks = CollectTaskCodes(snapshot);
                            rows = queries!.GetEnumerator();
                            return 1;
                        case Step.Next: return rows.MoveNext() ? 1 : 0;
                        case Step.Id:
                            query = rows.Current as Dictionary<string, object?>;
                            text = id = query?.GetValueOrDefault("id") as string;
                            break;
                        case Step.Target:
                            target = query!.GetValueOrDefault("target_gid") as string;
                            return target is null ? 0 : 1;
                        case Step.Gid:
                            text = Gid.TryParse(target, out gid) ? null : target;
                            break;
                        case Step.Source:
                            if (!query!.TryGetValue("source_path", out var rawSource)) return 0;
                            source = rawSource as string;
                            return 1;
                        case Step.Path: return source is not null && RepoPath.TryCreate(source, out _) ? 1 : 0;
                        case Step.SourceFile: return snapshot.TryGetFile(source!, out _) ? 1 : 0;
                        case Step.Pending:
                            text = pending = query!.GetValueOrDefault("pending_case") as string;
                            break;
                        case Step.Known: return tasks!.Contains(pending!) ? 1 : 0;
                        case Step.TargetFile: return snapshot.TryGetFile(gid!.Path.Value, out _) ? 1 : 0;
                        case Step.Doi:
                            return query!.GetValueOrDefault("doi") is string doi && Doi.TryCreate(doi, out _) ? 1 : 0;
                        case Step.Arxiv:
                            text = query!.GetValueOrDefault("arxiv") as string;
                            break;
                        default:
                            findings.Add(new RuleFinding(path, step switch
                            {
                                Step.MissingDocument => "required governance document is missing",
                                Step.ParseError => error!,
                                Step.MissingList => "queries must be a list",
                                Step.MissingId => "query entry needs an id",
                                Step.BadId => $"invalid or duplicate query id {id}",
                                Step.MissingGid => $"query {id} has noncanonical target: target_gid is missing",
                                Step.NeedsTag => $"query {id} has noncanonical target: Evidence GID needs an explicit supported artifact kind tag",
                                Step.InvalidGid => $"query {id} has noncanonical target: target inverse is not an identity",
                                Step.InvalidPath => $"query {id} source path is not workspace-relative",
                                Step.MissingSource => $"query {id} source path is missing: {source}",
                                Step.Unresolved => $"query {id} has unresolved pending case {pending}",
                                Step.MissingTarget => $"query {id} target GID is missing: {gid!.Value}",
                                Step.NoIdentifier => $"query {id} needs DOI/arXiv or a pending case",
                                _ => throw new InvalidDataException("invalid native literature step"),
                            }));
                            return 1;
                    }
                    if (text is null) return -1;
                    pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                    value = pin.AddrOfPinnedObject();
                    return text.Length;
                }
                catch (Exception exception)
                {
                    failure = ExceptionDispatchInfo.Capture(exception);
                    return -2;
                }
            }
        }
    }

    private static ImmutableArray<RuleFinding> ResolvableAnchors(DeltaRuleContext context) =>
        (context.RuleImplementationChanged || LiteratureAffected(context)
            ? Literature(context.CurrentFacts)
            : ImmutableArray<RuleFinding>.Empty)
        .AddRange(AnchorReferenceRule.Evaluate(context));

    private static void ValidateQuerySource(
        RepositorySnapshot snapshot,
        IReadOnlyDictionary<string, object?> root,
        IReadOnlyDictionary<string, object?> query,
        string id,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        // Positional anchors (source_line/fragment_sha256) are retired: position is
        // not identity, git already content-addresses sources, and line anchors
        // shatter on unrelated edits. The fields are IGNORED (not rejected) so no
        // previously admitted artifact flips to rejected (conservative extension:
        // admits are load-bearing, rejects may loosen). A query cites a source by
        // path only; deeper binding belongs to typed references (Scribe).
        if (!query.TryGetValue("source_path", out var rawSourcePath))
        {
            return;
        }

        if (rawSourcePath is not string sourcePath || !RepoPath.TryCreate(sourcePath, out _))
        {
            findings.Add(new RuleFinding("Library/queries.yaml", $"query {id} source path is not workspace-relative"));
            return;
        }

        if (!snapshot.TryGetFile(sourcePath, out _))
        {
            findings.Add(new RuleFinding("Library/queries.yaml", $"query {id} source path is missing: {sourcePath}"));
        }
    }
}
