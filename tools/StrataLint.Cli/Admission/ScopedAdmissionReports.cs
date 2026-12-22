using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;
using StrataLint.Scribe;

namespace StrataLint.Cli;

internal static class ScopedAdmissionReports
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static RawChangeSet ChangedPaths(string root, string manifest, PreparedRepository? prepared)
    {
        var supplied = ReadManifest(manifest).ToImmutableArray();
        var changed = prepared is { RetiredTools.IsDefault: false } && supplied.Contains(ToolsRelease.PinPath)
            ? RawChangeSet.Create(supplied.Where(path => !ToolsRelease.IsTool(path)).Concat(prepared.RetiredTools))
            : RawChangeSet.Create(PullRequestLeanChecks.ExpandReleasePaths(root, supplied, prepared?.Revision));
        if (prepared is not null)
        {
            // A copy source appears in --find-copies-harder output as provenance
            // even though its bytes did not change in the candidate.
            var expected = prepared.Changes.Entries.Where(change => change.Kind != RawChangeKind.Copied)
                .Select(change => change.Path);
            var matches = IssuedCoordinates.Enabled
                ? MatchesProtectedPaths(expected, changed.Paths)
                : expected.ToHashSet().SetEquals(changed.Paths);
            if (!matches)
                throw new InvalidDataException("changed-path manifest differs from the protected-base delta");
        }
        return PullRequestLeanChecks.SemanticChanges(changed);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ComparePaths([In] nint[] paths, [In] int[] lengths, int count, int split);

    private static readonly Lazy<ComparePaths> Compare = Bind("trureturing_protected_paths_v1");
    private static readonly Lazy<ComparePaths> ScopedInputs = Bind("trureturing_scoped_inputs_v1");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ModuleRows([In] nint[] paths, [In] int[] lengths, int count, int previous,
        [Out] int[] rows, int capacity);

    private static readonly Lazy<ModuleRows> MergeRows = new(() =>
        Marshal.GetDelegateForFunctionPointer<ModuleRows>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_scoped_module_rows_v1")));

    private static int[] FirstRows(RepoPath[] previous, LeanAxiomReport report)
    {
        var names = previous.Select(path => path.Value)
            .Concat(report.Files.Select(pair => pair.Key.Value)).ToArray();
        var lengths = names.Select(name => name.Length).ToArray();
        var rows = new int[report.Files.Count];
        var count = IssuedPaths.WithPointers(names, pointers =>
            MergeRows.Value(pointers, lengths, names.Length, previous.Length, rows, rows.Length));
        if (count != rows.Length || rows.Any(index => index < -1 || index >= previous.Length))
            throw new InvalidDataException("invalid native scoped report rows");
        return rows;
    }

    private static Lazy<ComparePaths> Bind(string entry) => new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<ComparePaths>(
            NativeLibrary.GetExport(library, entry));
    });

    private static bool MatchesProtectedPaths(IEnumerable<RepoPath> expected, ImmutableArray<RepoPath> supplied)
    {
        var names = expected.Concat(supplied).Select(path => path.Value).ToArray();
        return CheckNames(Compare.Value, names, names.Length - supplied.Length);
    }

    private static bool CheckNames(ComparePaths check, string[] names, int split)
    {
        var lengths = names.Select(name => name.Length).ToArray();
        return IssuedPaths.WithPointers(names, pointers =>
            check(pointers, lengths, names.Length, split)) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native protected path result"),
        };
    }

    // The installed reader calls back synchronously. Capture owns the entire
    // nested pass, including disposal, before the next artifact can be opened.
    private enum Step
    {
        Project, Workspace, Capture, Agreement,
        Roots, Load, Verify, Observe, Origins, Digest, Retain, Repeat,
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Perform(Step step, int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ScopedReader(int bundle, int artifacts, int targets, int changes, Perform perform);

    private static readonly Lazy<ScopedReader> Reader = new(() =>
        Marshal.GetDelegateForFunctionPointer<ScopedReader>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_scoped_reader_v1")));

    private static void Drive(int bundle, int artifacts, int targets, bool changes, Perform perform)
    {
        ExceptionDispatchInfo? failure = null;
        var status = Reader.Value(bundle, artifacts, targets, changes ? 1 : 0, Respond);
        failure?.Throw();
        if (status != 0) throw new InvalidDataException("invalid native scoped report reader");

        int Respond(Step step, int index)
        {
            if (failure is not null) return -2;
            try { return perform(step, index); }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                return -2;
            }
        }
    }

    internal static LeanAxiomReport Read(string repositoryRoot, RepositorySnapshot snapshot,
        ImmutableArray<string> expectedTargets, string? manifest, string? reportWorkspace,
        RawChangeSet? sourceChanges = null)
    {
        var paths = manifest is null ? [] : ReadManifest(manifest)
            .Select(path => Path.GetFullPath(path, repositoryRoot)).ToArray();
        var unique = IssuedCoordinates.Enabled
            ? CheckNames(ScopedInputs.Value, paths, -1)
            : paths.Length == paths.Distinct(StringComparer.Ordinal).Count();
        if (!unique)
            throw new InvalidDataException("duplicate artifact in scoped report manifest");

        var expected = expectedTargets.ToImmutableHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new Dictionary<string, LeanFileReport>(StringComparer.Ordinal);
        var digests = new Dictionary<RepoPath, string>();
        var repeated = new List<string[]>();
        var issued = Environment.GetEnvironmentVariable("TRURETURING_NATIVE_REPORT_AGREEMENT") == "1";
        var reportSnapshot = snapshot;
        if (issued && IssuedCoordinates.Enabled)
        {
            Drive(0, paths.Length, expected.Count, sourceChanges is not null, ReadStep);
            return LeanAxiomReport.CreateScoped(files);
        }

        if (paths.Length > 0 && sourceChanges is not null)
            reportSnapshot = InstalledReportDependencySources.Read(repositoryRoot, snapshot, sourceChanges);
        foreach (var path in paths)
        {
            RequireWorkspace();
            using var bundle = new PrecomputedLeanReportSource.CapturedBundle(repositoryRoot, path);
            using var provenance = bundle.CaptureProvenance();
            var roots = ReadRoots(path, provenance);
            var report = Load(bundle, roots);
            // Check configuration, dependency sources and production provenance against this checkout.
            bundle.ValidateForEmission(reportWorkspace!);
            seen.UnionWith(roots);

            // The bundle verifier authenticates each per-module digest against its complete
            // report row. Two document batches may share roots and import dependencies.
            var origins = provenance.RootElement.GetProperty("module_origins");
            foreach (var (source, row) in report.Files)
            {
                var digest = ReadDigest(origins, source);
                if (digests.TryAdd(source, digest))
                    files.Add(source.Value, row);
                else if (issued)
                    repeated.Add([source.Value, digests[source], digest]);
                else if (!string.Equals(digests[source], digest, StringComparison.Ordinal))
                    throw new InvalidDataException("scoped reports disagree on " + source.Value);
            }
        }
        if (issued && (paths.Length > 0 || expected.Count > 0))
            CheckAgreement(repositoryRoot, expected, seen, repeated);
        else if (!seen.SetEquals(expected))
            throw new InvalidDataException("scoped Lean report is missing roots: " + string.Join(", ", expected.Except(seen).Order(StringComparer.Ordinal)));
        return LeanAxiomReport.CreateScoped(files);

        void RequireWorkspace()
        {
            if (string.IsNullOrWhiteSpace(reportWorkspace) || !Path.IsPathFullyQualified(reportWorkspace))
                throw new InvalidDataException("scoped reports require an absolute TRURETURING_ADMISSION_REPORT_WORKSPACE");
        }

        string[] ReadRoots(string path, JsonDocument provenance)
        {
            var inputRoots = provenance.RootElement.GetProperty("inputs").GetProperty("scope").GetProperty("roots");
            var roots = inputRoots.EnumerateArray().Select(root => root.GetString()
                ?? throw new InvalidDataException("null root in scoped Lean report")).ToArray();
            var allowed = IssuedCoordinates.Enabled
                ? CheckNames(ScopedInputs.Value, [.. expected, .. roots], expected.Count)
                : roots.Length > 0 && roots.All(expected.Contains);
            if (!allowed)
                throw new InvalidDataException($"unexpected roots in scoped Lean report {path}");
            return roots;
        }

        LeanAxiomReport Load(PrecomputedLeanReportSource.CapturedBundle bundle, string[] roots) =>
            bundle.Load(LeanReportScope.Create(reportSnapshot,
                roots.Select(root => RepoPath.CreateKnown(root.Replace('.', '/') + ".lean"))));

        static string ReadDigest(JsonElement origins, RepoPath source) =>
            origins.GetProperty(LeanImportClosure.ModuleName(source)).GetProperty("report_sha256").GetString()
                ?? throw new InvalidDataException("missing scoped report module digest");

        int ReadStep(Step step, int index)
        {
            switch (step)
            {
                case Step.Project:
                    reportSnapshot = InstalledReportDependencySources.Read(repositoryRoot, snapshot, sourceChanges!);
                    break;
                case Step.Workspace:
                    RequireWorkspace();
                    break;
                case Step.Capture:
                    Capture(paths[index]);
                    break;
                case Step.Agreement:
                    CheckAgreement(repositoryRoot, expected, seen, repeated);
                    break;
                default:
                    return -2;
            }
            return 0;
        }

        void Capture(string path)
        {
            using var bundle = new PrecomputedLeanReportSource.CapturedBundle(repositoryRoot, path);
            using var provenance = bundle.CaptureProvenance();
            string[] roots = null!;
            LeanAxiomReport report = null!;
            JsonElement origins = default;
            RepoPath[] previous = null!;
            int[] rows = null!;
            IEnumerator<KeyValuePair<RepoPath, LeanFileReport>>? cursor = null;
            string digest = null!;
            try { Drive(1, 0, 0, false, BundleStep); }
            finally { cursor?.Dispose(); }

            int BundleStep(Step step, int index)
            {
                switch (step)
                {
                    case Step.Roots:
                        roots = ReadRoots(path, provenance);
                        break;
                    case Step.Load:
                        report = Load(bundle, roots);
                        break;
                    case Step.Verify:
                        bundle.ValidateForEmission(reportWorkspace!);
                        break;
                    case Step.Observe:
                        seen.UnionWith(roots);
                        break;
                    case Step.Origins:
                        origins = provenance.RootElement.GetProperty("module_origins");
                        previous = digests.Keys.ToArray();
                        rows = FirstRows(previous, report);
                        cursor = report.Files.GetEnumerator();
                        return rows.Length;
                    case Step.Digest:
                        if (!cursor!.MoveNext()) throw new InvalidDataException("invalid native scoped report rows");
                        digest = ReadDigest(origins, cursor.Current.Key);
                        return rows[index];
                    case Step.Retain:
                        var (source, row) = cursor!.Current;
                        digests.Add(source, digest);
                        files.Add(source.Value, row);
                        break;
                    case Step.Repeat:
                        repeated.Add([cursor!.Current.Key.Value, digests[previous[index]], digest]);
                        break;
                    default:
                        return -2;
                }
                return 0;
            }
        }
    }

    private static void CheckAgreement(string root, ImmutableHashSet<string> requested,
        HashSet<string> observed, List<string[]> repeated)
    {
        var program = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        var request = JsonSerializer.SerializeToUtf8Bytes(new { requested, observed, repeated });
        var result = BoundedProcessRunner.Run(program, ["report-agreement"], root,
            BoundedProcessRunner.HangDetectionBudget, 1024 * 1024, request);
        if (result.ExitCode != 0)
            throw new InvalidDataException(StrictUtf8.GetString(result.StandardError).TrimEnd());
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint ManifestStatus(string text, int length);

    private static readonly Lazy<ManifestStatus> ValidateManifest = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<ManifestStatus>(
            NativeLibrary.GetExport(library, "trureturing_path_manifest_v1"));
    });

    private static string[] ReadManifest(string manifest)
    {
        var text = StrictUtf8.GetString(File.ReadAllBytes(manifest));
        if (IssuedCoordinates.Enabled)
            return ValidateManifest.Value(text, text.Length) switch
            {
                0 => text.Length == 0 ? [] : text[..^1].Split('\0'),
                1 => throw new InvalidDataException("expected a NUL-terminated path manifest: " + manifest),
                2 => throw new InvalidDataException("empty path in manifest: " + manifest),
                _ => throw new InvalidDataException("invalid native path manifest result"),
            };
        if (text.Length == 0) return [];
        if (text[^1] != '\0')
            throw new InvalidDataException("expected a NUL-terminated path manifest: " + manifest);
        var paths = text[..^1].Split('\0');
        if (paths.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("empty path in manifest: " + manifest);
        return paths;
    }
}
