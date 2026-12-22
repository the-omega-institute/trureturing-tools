using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using Trureturing.Truth;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    internal const string HeartsPath = "D5/X_Frontier/Hearts.lean";

    private static ImmutableArray<RuleFinding> Imports(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedImports.Read(context);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, moduleReport) in context.Lean.Report.Files.OrderBy(item => item.Key.Value, StringComparer.Ordinal))
        {
            if (!LeanClosureValidator.IsManagedLean(path.Value)) continue;
            foreach (var module in moduleReport.Imports.Where(static item => item.StartsWith("D5.", StringComparison.Ordinal)))
            {
                var target = module.Replace('.', '/') + ".lean";
                if (!context.Current.TryGetFile(target, out _))
                {
                    findings.Add(new RuleFinding(path.Value, $"managed import {target} does not exist"));
                }
                else if (!ImportAllowed(path.Value, target))
                {
                    findings.Add(new RuleFinding(path.Value, $"stratum closure may not import {target}"));
                }
            }
        }

        return findings.ToImmutable();
    }

    private static class IssuedImports
    {
        private enum Operation { Present, Emit }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Import(int file, int row, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Visit(Operation operation, int file, nint value, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate([In] nint[] names, [In] int[] lengths, int count, Import? read, Visit? visit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_stratum_imports_v1")));

        internal static bool AppliesTo(RepoPath path) =>
            IssuedPaths.WithPointers([path.Value], names =>
                Rule.Value(names, [path.Value.Length], 1, null, null)) switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("invalid native managed Lean scope"),
            };

        internal static ImmutableArray<RuleFinding> Read(CurrentRuleContext context)
        {
            var files = context.Lean.Report.Files.ToArray();
            var names = files.Select(item => item.Key.Value).ToArray();
            var lengths = names.Select(name => name.Length).ToArray();
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = IssuedPaths.WithPointers(names, paths =>
                    Rule.Value(paths, lengths, names.Length, GetImport, VisitTarget));
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native import result");
            return findings.ToImmutable();

            // Read only after scope selection, in the order requested by Rust.
            int GetImport(int file, int row, out nint value)
            {
                value = 0;
                if (failure is not null) return -1;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    var imports = files[file].Value.Imports;
                    if (row == -1) return imports.Length;
                    var text = imports[row];
                    var length = text.Length;
                    pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                    value = pin.AddrOfPinnedObject();
                    return length;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }

            int VisitTarget(Operation operation, int file, nint value, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    var text = Marshal.PtrToStringUni(value, length);
                    if (operation == Operation.Present)
                        return context.Current.TryGetFile(text, out _) ? 1 : 0;
                    if (operation != Operation.Emit) return -1;
                    findings.Add(new RuleFinding(names[file], text));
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

    private static ImmutableArray<RuleFinding> RegistrationImportDirection(DeltaRuleContext context)
    {
        var findings = IssuedCoordinates.Enabled
            ? IssuedRegistrationImports.Read(context)
            : RegistrationImportEdges(context);
        findings.AddRange(RegImplementationBoundary.Evaluate(context));
        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding>.Builder RegistrationImportEdges(DeltaRuleContext context)
    {
        // The candidate report is accepted Lean evidence. Base source comes only from
        // the protected snapshot gateway and is parsed as data, never elaborated.
        var baseline = FormalFiles(context.Baseline)
            .SelectMany(item => LeanSourceCatalog.ParseFileImports(item.File)
                .Where(IsRegistrationImport)
                .Select(module => (Path: item.Path, Module: module)))
            .ToHashSet();
        var candidate = context.Lean.Report.Files
            .Where(item => item.Key.Value.StartsWith("D5/", StringComparison.Ordinal)
                && item.Key.Value.EndsWith(".lean", StringComparison.Ordinal))
            .SelectMany(item => item.Value.Imports.Where(IsRegistrationImport)
                .Select(module => (Path: item.Key, Module: module)))
            .ToHashSet();
        if (context.Lean.Report.IsScoped)
        {
            // Unchanged owners outside the report retain their protected-base import debt.
            // A deleted owner contributes no candidate edges.
            candidate.UnionWith(baseline.Where(edge => context.Current.Files.TryGetValue(edge.Path, out var current)
                && !context.Lean.Report.Files.ContainsKey(edge.Path)
                && current.RawBytes.AsSpan().SequenceEqual(context.Baseline.Files[edge.Path].RawBytes.AsSpan())));
        }
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();

        if (baseline.Count == 0)
        {
            // No delta path filter: zero base debt activates the full-tree ban.
            foreach (var edge in candidate.OrderBy(edge => edge.Path.Value, StringComparer.Ordinal)
                .ThenBy(edge => edge.Module, StringComparer.Ordinal))
                findings.Add(new RuleFinding(edge.Path.Value, $"D5 may not add forbidden import {edge.Module}"));
        }
        else
        {
            // Edge identity includes the source path. Counts cannot prevent substitution
            // within one source or moving a debt edge to another source.
            foreach (var edge in candidate.Except(baseline)
                .OrderBy(edge => edge.Path.Value, StringComparer.Ordinal)
                .ThenBy(edge => edge.Module, StringComparer.Ordinal))
                findings.Add(new RuleFinding(edge.Path.Value, $"D5 may not add forbidden import {edge.Module}"));

            foreach (var debt in baseline.GroupBy(edge => edge.Path)
                .OrderBy(group => group.Key.Value, StringComparer.Ordinal))
            {
                var remaining = candidate.Count(edge => edge.Path == debt.Key);
                // Together with subset above: each indebted source is byte-identical or
                // strictly loses edges. Deletion has zero remaining edges and is allowed.
                if (context.Current.Files.TryGetValue(debt.Key, out var current)
                    && !current.RawBytes.AsSpan().SequenceEqual(context.Baseline.Files[debt.Key].RawBytes.AsSpan())
                    && remaining >= debt.Count())
                    findings.Add(new RuleFinding(debt.Key.Value,
                        "changed D5 module must strictly reduce its forbidden imports"));

                findings.Add(new RuleFinding(debt.Key.Value,
                    $"registration import debt: base={debt.Count()}, candidate={remaining}", AdmissionEffect.Observe));
            }
        }

        return findings;
    }

    private static bool IsRegistrationImport(string module) =>
        module is "LeanInformationAudit" or "LeanInformationAuditAnalysis" or "LeanInformationAuditInterface" or "Reg"
        || module.StartsWith("LeanInformationAudit.", StringComparison.Ordinal)
        || module.StartsWith("LeanInformationAuditAnalysis.", StringComparison.Ordinal)
        || module.StartsWith("LeanInformationAuditInterface.", StringComparison.Ordinal)
        || module.StartsWith("Reg.", StringComparison.Ordinal);

    private static ImmutableArray<RuleFinding> Sorry(CurrentRuleContext context) =>
        IssuedCoordinates.Enabled ? IssuedProofFindings.Read(2, context) : Sorry(context.Lean.Report);

    internal static ImmutableArray<RuleFinding> Sorry(LeanAxiomReport lean)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, report) in lean.Files)
        {
            var declarations = report.Declarations
                .Where(static item => item.Axioms.Contains("sorryAx", StringComparer.Ordinal))
                .Select(static item => item.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (declarations.Length > 0
                && (!path.Value.Contains("/X_Frontier/", StringComparison.Ordinal)
                    || path.Value.StartsWith("Reg/", StringComparison.Ordinal)))
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    "sorryAx occurs in declaration closure: " + string.Join(", ", declarations)));
            }
        }

        return findings.ToImmutable();
    }

    // SL-003 capacity limits. These are the single enforcement source shared by
    // the admission rule (Capacity, below) and RepositoryCapacityAudit, so both
    // agree on the exact thresholds with no drift.
    internal const int ArtifactHardLineLimit = 1000;

    internal const int ArtifactSoftLineLimit = 800;

    internal const int DirectoryFileLimit = 96;

    // The repository-wide capacity net tolerates a band above the admission limit.
    // Capacity is pressure, not correctness: an overfull bucket is a signal to split
    // (CLAUDE.md 8), and by the tiers of 20 a reversible content-level fact belongs in
    // detect-and-correct. Without the band, two PRs branched from the same base can each
    // add one file to a bucket holding limit-1, each see the limit and admit, and their union
    // of limit+1 turns the repository-wide scan red - blocking every unrelated PR until
    // someone splits. That is what made strict (now forbidden, 19) load-bearing. The
    // admission rule keeps the unbanded limit, so the next change that introduces a
    // capacity-counted path absent from its protected baseline is still refused and the split
    // pressure lands exactly where it belongs.
    // Thresholds raised 12/24 -> 24/48 by the owner on 2026-08-30 (wave-71 readings: nine
    // Weil/Analytic/Observer buckets at 12 and Weil/Budget at 13 within one day; the band
    // stays one admission limit wide).
    // Raised again 24/48 -> 48/96 by the owner on 2026-09-08 (issue #6405: D5/S3/Arith and
    // D5/S1/Digit both sat exactly at 24, so three atoms whose text assigns a module to one of
    // them had no path the rule would admit, and three lanes were rejected on placement with no
    // available fix. The band still stays one admission limit wide).
    // Raised again 48/96 -> 96/192 by the owner on 2026-09-13 (issue #7538: Library/Recurrence
    // and Library/Arith both sat exactly at 48, so S1/Recurrence literature notes had no
    // admissible path under their domain bucket and were parked in Library/Words, which the
    // architecture seat rejected as "a spare-capacity bucket is not the semantic owner". The band
    // still stays one admission limit wide).
    internal const int DirectoryToleranceLimit = 192;

    // SL-003 current/audit capacity exclusions: theory inputs, the Lake manifest, the backfill
    // inventory, canonical CAS blobs, and generated Blueprint Markdown projections are
    // not artifacts the capacity pressure rule bounds. Machine inventories grow one entry
    // per admitted unit and are never navigated as content buckets. A
    // Blueprint document's structural slot is its .scribe.cs source. The .md is a FILEMAP
    // generated projection at the same stem, so counting both paths would cap a lawful
    // limit-sized Lean bucket at half that many blueprinted modules. This exclusion concerns
    // only structural capacity; it gives the projection no content or history authority. Single
    // source shared with RepositoryCapacityAudit.
    internal static bool IsCapacityExcluded(string path) =>
        IssuedCoordinates.Enabled ? IssuedCapacity.Exclusions(path) == 3 :
        path.StartsWith("docs/develop/", StringComparison.Ordinal)
        || string.Equals(path, "lake-manifest.json", StringComparison.Ordinal)
        || string.Equals(path, "Meta/BACKFILL.yaml", StringComparison.Ordinal)
        || path.StartsWith("Meta/Digestion/backfill/", StringComparison.Ordinal)
        || path.StartsWith("Meta/Digestion/atoms/sha256/", StringComparison.Ordinal)
        || FrozenStatePath.IsUnderRoot(path)
        || (path.StartsWith("Blueprint/", StringComparison.Ordinal)
            && path.EndsWith(".md", StringComparison.Ordinal));

    // The literature problem pool (spec §11.20.3) is a flat slug-addressed pool of registered
    // candidates that grows one file per registered candidate. As the spec states, pool
    // membership conveys no resolution status; it is never navigated as a content bucket.
    // Spec line 83: "容量只约束骨骼". This exclusion applies to DIRECTORY occupancy only;
    // dossiers stay bounded by the artifact line limits.
    internal static bool IsDirectoryCapacityExcluded(string path) =>
        IssuedCoordinates.Enabled ? (IssuedCapacity.Exclusions(path) & 1) != 0 :
        IsCapacityExcluded(path) || ProblemPoolPaths.IsCanonicalPath(path);

    // Data formats have no line budget: record count and serialization layout do not
    // measure source complexity. This exemption does not change directory occupancy.
    internal static bool IsArtifactLineCapacityExcluded(string path) =>
        IssuedCoordinates.Enabled ? (IssuedCapacity.Exclusions(path) & 2) != 0 :
        IsCapacityExcluded(path)
        || IsLibraryDocument(path)
        || string.Equals(path, "CLAUDE.md", StringComparison.Ordinal)
        || Path.GetExtension(path).ToLowerInvariant() is
            ".json" or ".jsonl" or ".ndjson" or ".json5" or ".jsonc"
            or ".yaml" or ".yml" or ".toml" or ".csv" or ".tsv" or ".xml" or ".trx" or ".b64";

    // The canonical artifact line count: newline-delimited lines, not counting a
    // trailing terminator. Shared with RepositoryCapacityAudit so both tiers agree exactly.
    internal static int CountArtifactLines(string text) =>
        IssuedCoordinates.Enabled ? IssuedCapacity.Lines(text) :
        text.Split('\n').Length - (text.EndsWith('\n') ? 1 : 0);

    internal static Dictionary<string, HashSet<string>> CapacityPathsByDirectory(
        IEnumerable<RepoPath> paths)
    {
        var directories = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (IsDirectoryCapacityExcluded(path.Value))
            {
                continue;
            }

            var directory = DirectoryOf(path.Value);
            if (!directories.TryGetValue(directory, out var directoryPaths))
            {
                directoryPaths = new HashSet<string>(StringComparer.Ordinal);
                directories.Add(directory, directoryPaths);
            }

            directoryPaths.Add(path.Value);
        }

        return directories;
    }

    private static ImmutableArray<RuleFinding> Capacity(DeltaRuleContext context) =>
        Capacity(context.Current, context.Baseline, context.Changes);

    internal static ImmutableArray<RuleFinding> Capacity(
        RepositorySnapshot current, RepositorySnapshot baseline, RawChangeSet changes)
    {
        var evaluator = Environment.GetEnvironmentVariable("TRURETURING_CURRENT_CAPACITY");
        if (evaluator is not null)
        {
            if (IssuedCapacity.Paired(evaluator))
                return InstalledCapacity(evaluator, "delta-capacity",
                    () => IssuedCapacity.DeltaRequest(current, baseline, changes));
            return InstalledCapacity(evaluator, "delta-capacity", new
            {
                document = LibraryDocumentLineLimit,
                limit = DirectoryFileLimit,
                tolerance = DirectoryToleranceLimit,
                changes = changes.Entries.Select(change => new
                {
                    path = change.Path.Value,
                    kind = change.Kind.ToString(),
                    lines = current.Files.TryGetValue(change.Path, out var file)
                        ? CountArtifactLines(file.Text) : (int?)null,
                }),
                directories = DeltaDirectories(current, baseline),
            });
        }

        var directories = CapacityPathsByDirectory(current.Files.Keys);
        var baselineDirectories = CapacityPathsByDirectory(baseline.Files.Keys);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        findings.AddRange(LibraryCapacity(current, changes));
        // Count the whole candidate but report only touched directories. An overfull
        // bucket blocks exactly when its current membership is not a subset of the
        // protected baseline. Non-growing overfull buckets retain Observe diagnostics.
        // Rename destinations are new membership even when total occupancy is unchanged.
        var touched = changes.Paths
            .Select(static path => DirectoryOf(path.Value))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in directories.Where(item => item.Value.Count > DirectoryFileLimit
            && touched.Contains(item.Key)))
        {
            var baselinePaths = baselineDirectories.GetValueOrDefault(item.Key);
            if (baselinePaths is null || !item.Value.IsSubsetOf(baselinePaths))
            {
                findings.Add(new RuleFinding(
                    item.Key,
                    $"directory contains {item.Value.Count} files (admission limit "
                    + $"{DirectoryFileLimit}, repository tolerance "
                    + $"{DirectoryToleranceLimit}; split per CLAUDE.md 8)"));
            }
            else
            {
                findings.Add(new RuleFinding(
                    item.Key,
                    $"directory is overfull at {item.Value.Count} files (admission limit "
                    + $"{DirectoryFileLimit}, repository tolerance "
                    + $"{DirectoryToleranceLimit}), but this change introduced no capacity-counted "
                    + "path absent from the protected baseline; split per CLAUDE.md 8",
                    AdmissionEffect.Observe));
            }
        }

        return findings.ToImmutable();
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "." : path[..slash];
    }

    private static ImmutableArray<RuleFinding> Mirrors(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedMirrors.Read(context.Current);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, file) in FormalFiles(context.Current))
        {
            if (!TryHeader(file.Text, out var header))
            {
                continue;
            }

            ValidateMirror(path.Value, "mirror-B", header.MirrorB, "D5/B/", context.Current, findings);
            ValidateMirror(path.Value, "mirror-E", header.MirrorE, "D5/E/", context.Current, findings);
        }

        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> Badges(CurrentRuleContext context) =>
        IssuedCoordinates.Enabled && BadgePattern.MatchTimeout == Regex.InfiniteMatchTimeout
            ? IssuedBadges.Findings(context) :
        context.Current.Files
            .Where(item => IsStatusScope(item.Key.Value)
                && BadgePattern.IsMatch(item.Value.Text))
            .Select(static item => new RuleFinding(item.Key.Value, "hand-written status badge is forbidden"))
            .ToImmutableArray();

    private static ImmutableArray<RuleFinding> CurrentHearts(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedFrozen.Current(context);
        try
        {
            ReadHeartsAuthorization(context.Current);
        }
        catch (FormatException exception)
        {
            return ImmutableArray.Create(
                new RuleFinding(HeartsAuthorizationLedger.Path, exception.Message));
        }

        return FrozenStates(context);
    }

    private static void ReadHeartsAuthorization(RepositorySnapshot current)
    {
        if (current.TryGetFile(HeartsAuthorizationLedger.Path, out var file))
            _ = HeartsAuthorizationLedger.Read(file.Text);
    }

    private static ImmutableArray<RuleFinding> Hearts(DeltaRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedHeartsDelta.Findings(context);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var change in context.Changes.Entries)
        {
            if (change.Path.Value == HeartsPath
                && change.Kind is RawChangeKind.Modified or RawChangeKind.Deleted)
            {
                findings.Add(HeartsChange(change.Path.Value));
            }
        }

        foreach (var path in context.Changes.Paths.Where(path => FrozenStatePath.IsUnderRoot(path.Value)).OrderBy(path => path.Value, StringComparer.Ordinal))
        {
            if (context.Current.Files.TryGetValue(path, out var file)
                && FrozenStatePath.TryToModulePath(path.Value, out var module))
            {
                try { ObservePinChange(context, file, module, FrozenStateRecordLoader.Load(file), findings); }
                catch (FormatException) { /* Current reports invalid pins. */ }
            }
        }

        return findings.ToImmutable();
    }

    private static RuleFinding HeartsChange(string path) => new(path,
        "Hearts.lean is immutable; change SL-008 in the same changeset and pass the "
        + "SL-022 protected-surface gate");

    private static ImmutableArray<RuleFinding> Generality(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedGenerality.Findings(context);
        var report = context.Lean.Report;
        var headers = FormalFiles(context.Current, report)
            .Select(item => (item.Path, Header: TryHeader(item.File, out var header) ? header : null))
            .Where(static item => item.Header is not null)
            .ToDictionary(static item => item.Path.Value, static item => item.Header, StringComparer.Ordinal);
        var imports = report.Files.ToDictionary(item => item.Key.Value,
            item => D5ImportPaths(item.Value.Imports), StringComparer.Ordinal);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (source, header) in headers)
        {
            if (header?.Generality != "G")
            {
                continue;
            }

            foreach (var target in ImportClosure(source, imports))
            {
                if (headers.TryGetValue(target, out var imported)
                    && imported?.Generality is "I" or "E")
                {
                    findings.Add(new RuleFinding(
                        source,
                        $"G artifact imports {imported.Generality} fact {target}"));
                }
            }
        }

        return findings.ToImmutable();
    }

    private static ImmutableArray<string> D5ImportPaths(IEnumerable<string> imports) =>
        imports.Where(static module => module.StartsWith("D5.", StringComparison.Ordinal))
            .Select(static module => module.Replace('.', '/') + ".lean")
            .ToImmutableArray();

    private static ImmutableArray<RuleFinding> Domains(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedDomains.Findings(context);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var path in context.Current.Files.Keys)
        {
            var parts = path.Value.Split('/');
            int stratumIndex;
            string label;
            if (parts.Length >= 4 && parts[0] == "D5")
            {
                stratumIndex = 1;
                label = "domain";
            }
            else if (parts.Length >= 5
                && (parts[0] is "Blueprint" or "Evidence")
                && parts[1] == "D5")
            {
                stratumIndex = 2;
                label = parts[0] == "Blueprint" ? "mirror domain" : "domain";
            }
            else
            {
                continue;
            }

            if (!IsStratum(parts[stratumIndex]))
            {
                continue;
            }

            var stratum = parts[stratumIndex];
            var domain = parts[stratumIndex + 1];
            var policyDomain = context.Policy.Domains.FirstOrDefault(
                item => string.Equals(item.Key.Value, domain, StringComparison.Ordinal));
            if (policyDomain.Key is null)
            {
                findings.Add(new RuleFinding(path.Value, $"{label} '{domain}' is not controlled"));
            }
            else if (!string.Equals(policyDomain.Value.ToString(), stratum, StringComparison.Ordinal))
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    $"domain {domain} belongs to {policyDomain.Value}, not {stratum}"));
            }
        }

        return findings.ToImmutable();
    }

    private static ImmutableArray<RuleFinding> Headers(CurrentRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedHeaders.Read(context.Current);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        var headers = new List<(RepoPath Path, HeaderData Header)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, file) in FormalFiles(context.Current))
        {
            if (!TryHeader(file, out var header))
            {
                findings.Add(new RuleFinding(
                    path.Value,
                    "expected the canonical Lean header at byte zero "
                    + "(six-line legacy header or seven-line header with utility)"));

                continue;
            }

            headers.Add((path, header));
            counts[header.Gid] = counts.GetValueOrDefault(header.Gid) + 1;
        }

        foreach (var (path, header) in headers)
        {
            var expected = path.Value[..^5];
            if (counts[header.Gid] == 1
                && Gid.TryParse(header.Gid, out _)
                && !string.Equals(header.Gid, expected, StringComparison.Ordinal))
            {
                findings.Add(new RuleFinding(path.Value, $"GID '{header.Gid}' does not match '{expected}'"));
            }
        }

        return findings.ToImmutable();
    }

}

internal static class IssuedRegistrationImports
{
    private enum Field { BasePath, BaseImport, ReportPath, ReportImport, Scoped, Current, Covered, Equal }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Get(Field field, int index, out nint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Emit(int source, nint message, int length, int observe);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Evaluate(Get get, Emit emit);

    private static readonly Lazy<Evaluate> Rule = new(() =>
        Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_registration_imports_v1")));

    internal static ImmutableArray<RuleFinding>.Builder Read(DeltaRuleContext context)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        var paths = new List<RepoPath>();
        using var files = RepositoryRules.FormalFiles(context.Baseline).GetEnumerator();
        IEnumerator<KeyValuePair<RepoPath, LeanFileReport>>? rows = null;
        ImmutableArray<string> imports = default;
        RepositoryFile? current = null;
        ExceptionDispatchInfo? failure = null;
        GCHandle pin = default;
        int status;
        try
        {
            status = Rule.Value(ReadField, Add);
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
            rows?.Dispose();
        }
        failure?.Throw();
        if (status != 0) throw new InvalidDataException("invalid native registration import result");
        return findings;

        int ReadField(Field field, int index, out nint value)
        {
            value = 0;
            if (failure is not null) return -2;
            try
            {
                if (pin.IsAllocated) pin.Free();
                string text;
                switch (field)
                {
                    case Field.BasePath:
                        if (!files.MoveNext()) return -1;
                        paths.Add(files.Current.Path);
                        text = files.Current.Path.Value;
                        break;
                    case Field.ReportPath:
                        rows ??= context.Lean.Report.Files.AsEnumerable().GetEnumerator();
                        if (!rows.MoveNext()) return -1;
                        paths.Add(rows.Current.Key);
                        text = rows.Current.Key.Value;
                        break;
                    case Field.BaseImport:
                    case Field.ReportImport:
                        // Read only selected rows. Length preserves the default
                        // ImmutableArray failure of the original Where overload.
                        if (index == 0)
                            imports = field == Field.BaseImport
                                ? LeanSourceCatalog.ParseFileImports(files.Current.File)
                                : rows!.Current.Value.Imports;
                        if (index == imports.Length) return -1;
                        text = imports[index];
                        break;
                    case Field.Scoped:
                        return context.Lean.Report.IsScoped ? 1 : 0;
                    case Field.Current:
                        return context.Current.Files.TryGetValue(paths[index], out current) ? 1 : 0;
                    case Field.Covered:
                        return context.Lean.Report.Files.ContainsKey(paths[index]) ? 1 : 0;
                    case Field.Equal:
                        return current!.RawBytes.AsSpan().SequenceEqual(
                            context.Baseline.Files[paths[index]].RawBytes.AsSpan()) ? 1 : 0;
                    default: throw new InvalidDataException("invalid native registration import field");
                }
                var length = text.Length;
                pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                value = pin.AddrOfPinnedObject();
                return length;
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                return -2;
            }
        }

        int Add(int source, nint message, int length, int observe)
        {
            if (failure is not null) return -1;
            try
            {
                if ((uint)source >= (uint)paths.Count || message == 0 || length < 0 || observe is not (0 or 1))
                    throw new InvalidDataException("invalid native registration import finding");
                findings.Add(new RuleFinding(paths[source].Value, Marshal.PtrToStringUni(message, length),
                    observe == 1 ? AdmissionEffect.Observe : null));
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
                // The original declaration loop and LINQ axiom enumeration
                // throw different exceptions for a default immutable array.
                if (field == Field.Declarations) return module.Declarations.Length;
                if (field == Field.Count)
                    return ((IReadOnlyCollection<string>)module.Declarations[row].Axioms).Count;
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
