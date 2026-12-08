using System.Collections.Immutable;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Scribe;

namespace StrataLint.Cli;

internal sealed record PreparedRepository(string Revision, RawChangeSet Changes,
    ImmutableArray<string> RetiredTools = default, ProtectedDeltaBaseline? DeltaBaseline = null)
{
    internal RawChangeSet? GitChangesBeforeReleaseExpansion { get; init; }
}

internal sealed record ProtectedDeltaBaseline(RawRepositorySnapshot Snapshot,
    IReadOnlyDictionary<string, string> Projects);

internal sealed record FrozenRevisionIdentity(string Revision, string CommitOid, string TreeOid);

internal sealed record CheckArguments(
    string? ProtectedBase,
    string? ChangedPaths,
    string? ScopedReports,
    string? ScopeBase);

internal interface IRepositoryGateway
{
    AdmissionTopologyOutcome InspectAdmissionTopology();

    PreparedRepository Prepare(string? protectedBase);

    PreparedRepository PrepareDelta(string revision, RawRepositorySnapshot current) => Prepare(revision);

    PreparedRepository PrepareSourceOrScope(string revision, RawRepositorySnapshot current) => Prepare(revision);

    RawRepositorySnapshot ReadSourceBaseline(PreparedRepository prepared) =>
        AdmissionRepositoryInputs.ReadBaseline(this, prepared.Revision);

    FrozenRevisionIdentity ResolveCurrentRevision();

    FrozenRevisionIdentity ResolveFrozenRevision(string revision) =>
        throw new InvalidOperationException("fixed revision identity is not supported by this gateway");

    RawRepositorySnapshot ReadCurrent();

    /// Preserves the whole path inventory and link policy while selecting regular bodies.
    /// An optional observer receives each original file's raw SHA256, including omitted bodies.
    RawRepositorySnapshot ReadCurrentProjection(Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
    {
        var snapshot = ReadCurrent();
        if (observeContentDigest is not null && snapshot.Entries.Any(static entry => !entry.ContentWasRead))
            throw new InvalidOperationException("Full provenance requires original bodies, not unread placeholders.");
        foreach (var entry in snapshot.Entries)
            observeContentDigest?.Invoke(entry.Path, System.Security.Cryptography.SHA256.HashData(entry.Bytes.AsSpan()));
        return ProjectBodies(snapshot, readContents);
    }

    /// Reads the files at the given paths from the current repository snapshot. A
    /// directory selects everything under it, and the same FILEMAP/symlink policy as
    /// the whole-tree reader is applied.
    RawRepositorySnapshot ReadCurrent(IReadOnlyList<string> paths);

    /// Searches current paths without reading their file bodies.
    IReadOnlyList<string> SearchCurrentPaths(IReadOnlyList<string> paths);

    RawRepositorySnapshot ReadRevision(string revision);

    RawRepositorySnapshot ReadRevisionProjection(string revision, Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
    {
        var snapshot = ReadRevision(revision);
        if (observeContentDigest is not null && snapshot.Entries.Any(static entry => !entry.ContentWasRead))
            throw new InvalidOperationException("Full provenance requires original bodies, not unread placeholders.");
        foreach (var entry in snapshot.Entries)
            observeContentDigest?.Invoke(entry.Path, System.Security.Cryptography.SHA256.HashData(entry.Bytes.AsSpan()));
        return ProjectBodies(snapshot, readContents);
    }

    private static RawRepositorySnapshot ProjectBodies(RawRepositorySnapshot snapshot, Func<string, bool> readContents)
    {
        ArgumentNullException.ThrowIfNull(readContents);
        var links = snapshot.PathInventory.IsDefault ? new HashSet<string>(StringComparer.Ordinal)
            : snapshot.PathInventory.Where(static entry => entry.State == "symlink")
                .Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        return RawRepositorySnapshot.Create(snapshot.Entries.Select(entry =>
            readContents(entry.Path) || links.Contains(entry.Path) || FileMapDocuments.IsPolicyPath(entry.Path)
                ? entry : entry with { Bytes = [], ContentWasRead = false }), snapshot.PathInventory);
    }

    /// Reads selected paths and the FILEMAP inputs and link referents needed to validate them.
    RawRepositorySnapshot ReadRevision(string revision, IReadOnlyList<string> paths) =>
        throw new InvalidOperationException("scoped revision reads are not supported by this gateway");

    IReadOnlySet<string>? ChangedPathsBetween(string fromCommit, string toCommit) => null;

    RawChangeSet ReadCurrentChanges();

    /// Reads the working-tree delta against an explicit revision, in the caller-supplied
    /// revision's own words -- no remote-ref resolution happens here (CLAUDE.md 第Ⅵ节 git
    /// reference discipline: only the caller may name a revision; this gateway just diffs it).
    RawChangeSet ReadChanges(string revision);

}

internal interface ILeanReportSource
{
    LeanAxiomReport Load(LeanReportScope scope);
}

internal static class LeanReportSourceScope
{
    internal static LeanAxiomReport Load(
        ILeanReportSource source,
        RepositorySnapshot snapshot,
        IEnumerable<RepoPath> requestedTargets)
    {
        ArgumentNullException.ThrowIfNull(source);
        var scope = LeanReportScope.Create(snapshot, requestedTargets);
        return source.Load(scope);
    }
}

internal sealed partial class ProductionCliEnvironment : ICliEnvironment
{
    private static readonly JsonSerializerOptions RouteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly string repositoryRoot;
    private readonly IRepositoryGateway repository;
    private readonly ILeanReportSource leanReportSource;
    private readonly IScribeEmissionVerifier? scribeEmissionVerifier;
    private readonly TimeProvider timeProvider;

    internal ProductionCliEnvironment(string repositoryRoot)
        : this(
            repositoryRoot,
            new GitRepositoryGateway(repositoryRoot),
            new PrecomputedLeanReportSource(repositoryRoot),
            new ProductionScribeEmissionVerifier())
    {
    }

    internal ProductionCliEnvironment(
        string repositoryRoot,
        IRepositoryGateway repository,
        ILeanReportSource leanReportSource)
        : this(
            repositoryRoot,
            repository,
            leanReportSource,
            scribeEmissionVerifier: null)
    {
    }

    internal ProductionCliEnvironment(
        string repositoryRoot,
        IRepositoryGateway repository,
        ILeanReportSource leanReportSource,
        IScribeEmissionVerifier? scribeEmissionVerifier)
        : this(
            repositoryRoot,
            repository,
            leanReportSource,
            scribeEmissionVerifier,
            TimeProvider.System)
    {
    }

    internal ProductionCliEnvironment(
        string repositoryRoot,
        IRepositoryGateway repository,
        ILeanReportSource leanReportSource,
        IScribeEmissionVerifier? scribeEmissionVerifier,
        TimeProvider timeProvider)
    {
        this.repositoryRoot = Path.GetFullPath(repositoryRoot);
        this.repository = repository;
        this.leanReportSource = leanReportSource;
        this.scribeEmissionVerifier = scribeEmissionVerifier;
        this.timeProvider = timeProvider;
    }

    public ExplicitCommandResult CapacityAudit(IReadOnlyList<string> arguments) =>
        CapacityAuditCommand.Run(arguments, repositoryRoot);

    internal AdmissionOutcome EvaluateAdmission(string? protectedBase, Func<RepositorySnapshot, LeanAxiomReport>? readReport)
    {
        var timing = new AdmissionCheckTiming(timeProvider);
        ImmutableArray<Diagnostic> planeObservations = [];
        try
        {
            var repositoryPhase = timing.Measure(
                "repository-prepare",
                () =>
                {
                    var prepared = repository.Prepare(protectedBase);
                    var bootstrap = BootstrapGate.Evaluate(prepared.Changes);
                    return (
                        Prepared: prepared,
                        Bootstrap: bootstrap);
                },
                result => result.Bootstrap is BootstrapOutcome.InfrastructureFailure || readReport is null);
            var prepared = repositoryPhase.Prepared;
            var bootstrap = repositoryPhase.Bootstrap;
            if (bootstrap is BootstrapOutcome.InfrastructureFailure bootstrapFailure)
            {
                return new AdmissionOutcome.InfrastructureFailure(bootstrapFailure.Message);
            }
            if (readReport is null)
            {
                return new AdmissionOutcome.InfrastructureFailure(
                    "admission requires a Lean report");
            }
            var rawSnapshots = timing.Measure(
                "repository-read",
                () => (
                    Current: AdmissionRepositoryInputs.ReadCurrent(repository),
                    Baseline: AdmissionRepositoryInputs.ReadBaseline(repository, prepared.Revision)));
            var currentRaw = rawSnapshots.Current;
            var baselineRaw = rawSnapshots.Baseline;
            var admissionPlane = timing.Measure(
                "admission-plane",
                () => EvaluateAdmissionPlane(currentRaw, baselineRaw, prepared.Changes, out planeObservations),
                static result => result is not null);
            if (admissionPlane is not null)
            {
                return admissionPlane;
            }

            var snapshots = timing.Measure(
                "snapshot-load",
                () =>
                {
                    var current = Decode(currentRaw);
                    var baseline = Decode(baselineRaw);
                    return (Current: current, Baseline: baseline);
                });
            var current = snapshots.Current;
            var baseline = snapshots.Baseline;
            var candidateLeanReport = timing.Measure(
                "lean-report-load",
                () => readReport(current));
            var verifiedScribeEmissions = timing.Measure(
                "scribe-verify",
                () => VerifyScribeForAdmission(
                    scribeEmissionVerifier,
                    current,
                    candidateLeanReport,
                    prepared.Changes));
            return WithAdmissionPlaneObservations(SnapshotAdmissionCore.Evaluate(
                current,
                baseline,
                candidateLeanReport,
                prepared.Changes,
                bootstrap,
                verifiedScribeEmissions,
                timing).Outcome, planeObservations);
        }
        catch (Exception exception)
        {
            return WithAdmissionPlaneObservations(new AdmissionOutcome.InfrastructureFailure(exception.Message), planeObservations);
        }
    }

    public CommandResult SelfTest(IReadOnlyList<string> arguments)
    {
        try
        {
            var observe = arguments is ["--observations"];
            if (arguments.Count != 0 && !observe)
            {
                return new CommandResult(false, string.Empty, "USAGE: StrataLint selftest\n");
            }

            var fileMap = LoadPolicy();
            var probe = new ManifestSyntax("D5", "F", "Carrier", "Probe", "G", string.Empty, "lean", string.Empty, null);
            var route = RouteEngine.Route(fileMap.Policy, probe);
            if (observe)
            {
                var policy = fileMap.Policy;
                var observed = route as RouteOutcome.Routed;
                var facts = new
                {
                    canonical_filemap = System.Text.Encoding.UTF8.GetString(policy.CanonicalFileMapBytes.AsSpan()),
                    canonical_domains = System.Text.Encoding.UTF8.GetString(policy.CanonicalDomainsBytes.AsSpan()),
                    gid = observed?.Result.Gid.Value,
                    path = observed?.Result.Path.Value,
                    data = policy.Manifest.Entries.Where(static entry => entry.Kind == FileMapKind.Data)
                        .Select(static entry => new { pattern = entry.Pattern, exclude = entry.Exclude }),
                    rules = RuleCatalog.Default.Descriptors.Select(static rule => new
                    {
                        id = rule.Id.Value,
                        deferred = rule.Lifecycle is RuleLifecycle.Deferred,
                        case_id = rule.DeferredCase?.Value,
                    }),
                };
                return new CommandResult(true, JsonSerializer.Serialize(facts) + "\n", string.Empty);
            }
            if (route is not RouteOutcome.Routed routed
                || routed.Result.Gid.Value != "D5/S0/Carrier/Probe"
                || routed.Result.Path.Value != "D5/S0/Carrier/Probe.lean")
            {
                return new CommandResult(false, string.Empty, "SELFTEST FAIL invariant mismatch\n");
            }

            var governanceFindings = SelfTestGovernancePolicy.InspectRepository(repositoryRoot);
            if (governanceFindings.Length > 0)
            {
                return new CommandResult(
                    false,
                    string.Empty,
                    string.Concat(governanceFindings.Select(static finding =>
                        $"SELFTEST FAIL governance={finding}\n")));
            }

            var rules = string.Join(",", RuleCatalog.Default.Descriptors
                .Select(static item => item.Id.Value)
                .Order(StringComparer.Ordinal));
            var deferred = string.Join(
                ",",
                RuleCatalog.Default.Descriptors
                    .Where(static item => item.Lifecycle is RuleLifecycle.Deferred)
                    .Select(static item => $"{item.Id.Value}:{item.DeferredCase?.Value}")
                    .Order(StringComparer.Ordinal));
            var output = "SELFTEST PASS\n"
                + $"CANONICAL_FILEMAP {fileMap.Policy.FileMapSha256}\n"
                + $"CANONICAL_DOMAINS {fileMap.Policy.DomainsSha256}\n"
                + "GOVERNANCE tower=pass banned-api=pass banned-symbols=pass tools-namespace=pass\n"
                + $"RULES {rules}\n"
                + $"DEFERRED {deferred}\n";
            return new CommandResult(true, output, string.Empty);
        }
        catch (Exception exception)
        {
            return new CommandResult(false, string.Empty, $"SELFTEST FAIL {exception.Message}\n");
        }
    }

    internal static VerifiedScribeEmissions? VerifyScribeForAdmission(
        IScribeEmissionVerifier? verifier,
        RepositorySnapshot snapshot,
        LeanAxiomReport report,
        RawChangeSet? changes)
    {
        if (verifier is null)
        {
            return null;
        }

        return verifier.Verify(snapshot, report, changes);
    }

    public CommandResult AlignLedger(IReadOnlyList<string> arguments) =>
        DagLedgerAlignWriter.Align(repositoryRoot, repository, arguments);

    public ExplicitCommandResult TruthRelease(IReadOnlyList<string> arguments) =>
        TruthReleaseCommand.Run(repository, arguments);

    public CommandResult CleanLanes(IReadOnlyList<string> arguments) =>
        CleanLanesCommand.Run(repositoryRoot, arguments, TimeProvider.System.GetUtcNow());

    public CommandResult Worktree(IReadOnlyList<string> arguments) =>
        WorktreeCommand.Run(repositoryRoot, arguments);

    private PolicyLoadOutcome.Accepted LoadPolicy()
    {
        var outcome = RepositoryPolicyLoader.LoadRepository(repositoryRoot);
        return outcome is PolicyLoadOutcome.Accepted accepted
            ? accepted
            : throw new InvalidOperationException(((PolicyLoadOutcome.InfrastructureFailure)outcome).Message);
    }

    private byte[] ReadRepositoryFile(string relativePath)
    {
        if (!RepoPath.TryCreate(relativePath, out var path))
        {
            throw new InvalidOperationException("manifest path must be repository-relative");
        }

        return File.ReadAllBytes(Path.Combine(repositoryRoot, path.Value));
    }

    private static byte[] ReadStandardInput()
    {
        using var memory = new MemoryStream();
        Console.OpenStandardInput().CopyTo(memory);
        return memory.ToArray();
    }

    private static CheckArguments ParseCheckArguments(IReadOnlyList<string> arguments)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < arguments.Count; index += 2)
        {
            var name = arguments[index];
            if (index + 1 >= arguments.Count
                || name is not ("--protected-base" or "--changed-paths-from" or "--scoped-reports-from" or "--scope-base")
                || string.IsNullOrWhiteSpace(arguments[index + 1])
                || !options.TryAdd(name, arguments[index + 1]))
                throw CheckUsage();
        }

        return new(options.GetValueOrDefault("--protected-base"),
            options.GetValueOrDefault("--changed-paths-from"), options.GetValueOrDefault("--scoped-reports-from"),
            options.GetValueOrDefault("--scope-base"));
    }

    private static InvalidOperationException CheckUsage() => new(
        "USAGE: check-current [--scope-base SHA] | check-delta --protected-base SHA. "
        + "Supply --changed-paths-from FILE [--scoped-reports-from FILE]");

    private static RepositorySnapshot Decode(RawRepositorySnapshot raw) =>
        SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded decoded => decoded.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure =>
                throw new InvalidOperationException(failure.Message),
        };

}
