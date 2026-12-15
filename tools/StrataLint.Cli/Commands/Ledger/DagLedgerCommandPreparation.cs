using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal static class DagLedgerCommandPreparation
{
    private static bool IsLedgerInput(string path) => path.EndsWith(".lean", StringComparison.Ordinal)
        || path == RepositoryPathPolicy.AssumptionRegistryPath
        || FrozenStatePath.IsUnderRoot(path)
        || path is "lean-toolchain" or "lakefile.toml" or "lake-manifest.json" or "lean-report-inputs.json";

    internal static TruthContext BuildTruthScoped(
        IRepositoryGateway repository,
        ILeanReportSource leanReportSource,
        IReadOnlyCollection<RepoPath> requestedTargets,
        bool requireAllSources = false, string? interfaceRoot = null)
    {
        var inventoryTool = interfaceRoot is null ? null
            : Environment.GetEnvironmentVariable("TRURETURING_FROZEN_INTERFACE_INVENTORY");
        var supplied = !string.IsNullOrEmpty(inventoryTool);
        bool ReadInput(string path) => IsLedgerInput(path) &&
            (requireAllSources || !path.EndsWith(".lean", StringComparison.Ordinal)
                || supplied && IsFrozenInterface(path));
        var verifier = leanReportSource is FileLeanReportSource
            ? Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS") : null;
        var raw = Ask(() => supplied && verifier is not null && repository is GitRepositoryGateway git
            ? git.ReadIssuedHostProjection(requireAllSources, verifier)
            : supplied ? repository.ReadCurrentHostProjection(ReadInput) : repository.ReadCurrentProjection(ReadInput));
        var inventory = Decode(string.IsNullOrEmpty(inventoryTool) ? raw
            : SupplyFrozenInterface(raw, interfaceRoot!, inventoryTool));
        var scope = supplied && verifier is not null && repository is GitRepositoryGateway
            ? LeanReportScope.CreateIssued(inventory, requestedTargets, interfaceRoot!, verifier)
            : LeanReportScope.Create(inventory, requestedTargets, path =>
        {
            if (inventory.Files[path].ContentWasRead) return inventory.Files[path];
            var source = Decode(Ask(() => supplied
                ? repository.ReadCurrentHost([":(literal)" + path.Value])
                : repository.ReadCurrent([":(literal)" + path.Value])));
            return source.Files.TryGetValue(path, out var file) ? file
                : throw new InvalidOperationException("scoped Lean report source bytes are unavailable: " + path.Value);
        });
        var report = leanReportSource.Load(scope);
        var snapshot = scope.SourceSnapshot;
        var closure = verifier is null ? ValidateLean(snapshot, report)
            : LeanClosureValidator.ValidateIssuedScope(snapshot, report, verifier);
        return new(snapshot, closure, report);
    }

    private static bool IsFrozenInterface(string path) =>
        path.StartsWith("tools/lean-inspector-interface/", StringComparison.Ordinal)
        && path.EndsWith(".lean", StringComparison.Ordinal);

    private static RawRepositorySnapshot SupplyFrozenInterface(RawRepositorySnapshot raw, string root, string binary)
    {
        var hasAggregate = raw.Entries.Any(entry => entry.Path == "Meta/tools-release.json");
        var installed = raw.Entries.Where(entry => IsFrozenInterface(entry.Path)).ToArray();
        var listed = !raw.PathInventory.IsDefault && raw.PathInventory.Any(entry => IsFrozenInterface(entry.Path));
        var reader = Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS");
        var issued = !string.IsNullOrEmpty(reader);
        if (!issued && !hasAggregate && (installed.Length > 0 || listed))
            return raw;
        if (!Path.IsPathFullyQualified(issued ? reader! : binary))
            throw new InvalidOperationException("the frozen interface inventory requires an absolute executable path");
        var output = issued
            ? BoundedProcessRunner.Run(reader!, ["select-frozen-interface", binary], root,
                BoundedProcessRunner.HangDetectionBudget, 16 * 1024 * 1024,
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    aggregate = hasAggregate,
                    listed,
                    installed = installed.Select(entry => new { path = entry.Path, bytes = entry.Bytes }),
                }))
            : BoundedProcessRunner.Run(binary, ["--ledger-sources", root], root,
                BoundedProcessRunner.HangDetectionBudget, 16 * 1024 * 1024);
        if (output.ExitCode != 0)
            throw new InvalidDataException("frozen interface inventory failed: "
                + Encoding.UTF8.GetString(output.StandardError).TrimEnd());
        using var document = JsonDocument.Parse(output.StandardOutput);
        if (issued && document.RootElement.ValueKind == JsonValueKind.Null) return raw;
        var sources = new Dictionary<string, RawRepositoryEntry>(StringComparer.Ordinal);
        foreach (var source in document.RootElement.EnumerateArray())
        {
            var path = source.GetProperty("path").GetString();
            if (path is null || !IsFrozenInterface(path) || !RepoPath.TryCreate(path, out _))
                throw new InvalidDataException("invalid frozen interface source path: " + path);
            var bytes = source.GetProperty("bytes").EnumerateArray().Select(static value => value.GetByte()).ToImmutableArray();
            if (!sources.TryAdd(path, new RawRepositoryEntry(path, bytes)))
                throw new InvalidDataException("duplicate frozen interface source: " + path);
        }
        if (sources.Count == 0)
            throw new InvalidDataException("the frozen interface inventory returned no sources");
        if (!issued && hasAggregate)
        {
            // The paired package describes the original source of a bundled host.
            // A different installed interface keeps its own report inputs.
            if (installed.Length > 0 && (installed.Length != sources.Count ||
                installed.Any(entry => !sources.TryGetValue(entry.Path, out var source)
                    || !entry.Bytes.AsSpan().SequenceEqual(source.Bytes.AsSpan()))))
                return raw;
        }
        return RawRepositorySnapshot.Create(raw.Entries.Where(entry => !IsFrozenInterface(entry.Path))
            .Concat(sources.Values), raw.PathInventory);
    }

    /// Runs a gateway call that reads repository state, marking anything it throws. A repository
    /// that cannot be read is a fault in the environment, not a statement about the frozen ledger,
    /// and callers classifying failures cannot tell the two apart otherwise -- both arrive as
    /// IOException or InvalidOperationException. Reference validation is not routed through here:
    /// its refusals are about the ledger's contents.
    internal static T Ask<T>(Func<T> gatewayCall)
    {
        try
        {
            return gatewayCall();
        }
        catch (Exception exception) when (exception is not RepositoryUnavailableException)
        {
            throw new RepositoryUnavailableException(exception);
        }
    }

    /// Raised when a gateway call fails. Never escapes a classifying caller: the original is
    /// rethrown in its place.
    internal sealed class RepositoryUnavailableException(Exception inner)
        : Exception("repository could not be read", inner);

    internal sealed class FileLeanReportSource(string path) : ILeanReportSource
    {
        public LeanAxiomReport Load(LeanReportScope scope) =>
            RawLeanReportArtifact.ReadFileForScope(path, scope, validateMaterials: true,
                identityVerifier: Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_IDENTITIES"),
                materialVerifier: Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS"));
    }

    internal static RepositorySnapshot ReadRetirementSources(IRepositoryGateway repository) =>
        Decode(Ask(() => repository.ReadCurrentProjection(IsLedgerInput)));

    /// Bytes that will not decode are a fault in the repository we were handed, not a verdict about
    /// its ledger -- spec A16 classifies snapshot rejection as infrastructure. The read itself can
    /// succeed here, so marking only the gateway call would leave this failure to arrive as an
    /// ordinary InvalidOperationException and be reported as a ledger fault. The decode message is
    /// kept as the inner exception so callers can still name the cause.
    private static RepositorySnapshot Decode(RawRepositorySnapshot raw) =>
        SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded decoded => decoded.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure =>
                throw new RepositoryUnavailableException(new InvalidOperationException(failure.Message)),
        };

    internal static AcceptedLeanClosure ValidateLean(
        RepositorySnapshot snapshot,
        LeanAxiomReport report) =>
        LeanClosureValidator.Validate(snapshot, report) switch
        {
            LeanValidationOutcome.Accepted accepted => accepted.Capability,
            LeanValidationOutcome.InfrastructureFailure failure =>
                throw new InvalidOperationException(failure.Message),
        };

}
