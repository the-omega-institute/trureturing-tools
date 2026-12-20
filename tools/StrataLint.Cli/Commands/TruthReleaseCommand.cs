using System.Collections.Immutable;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Scribe;
using Trureturing.Truth;

namespace StrataLint.Cli;

internal static class TruthReleaseCommand
{
    private const string SourceRepository = "the-omega-institute/trureturing";
    private const string ProducerRepository = "the-omega-institute/trureturing-tools";

    internal static ExplicitCommandResult Run(IRepositoryGateway repository,
        IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!TryParseArguments(arguments, out var options, out var missingScribePack))
            return missingScribePack ? MissingScribePackUsage() : Usage();

        try
        {
            var suppliedDefinitions = ScribePackInput.ReadDefinitions(
                options.ScribePackPath, options.ScribePackDigest);
            TruthExportValidation.RequireGitObjectId(
                options.ProducerPackageCommit,
                "producer_package_commit");
            var identity = DagLedgerCommandPreparation.Ask(repository.ResolveCurrentRevision);
            var contentHashes = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
            var snapshot = Decode(DagLedgerCommandPreparation.Ask(
                () => repository.ReadRevisionProjection(identity.Revision, IsReleaseInput,
                    (path, hash) => contentHashes.Add(path, hash))));
            using var rawLeanReport = File.OpenRead(options.CandidateLeanReport);
            var report = RawLeanReportArtifact.ReadForPublication(rawLeanReport, snapshot, out var rawLeanReportDigest);
            var prior = TruthReleaseBase.Open(options.BaseRelease, options.ProducerPackageCommit, identity.Revision, repository);
            var closure = options.NativeClosure is { } checker
                ? LeanClosureValidator.ValidatePublication(checker, snapshot, report)
                : DagLedgerCommandPreparation.ValidateLean(snapshot, report);
            var truth = new TruthContext(snapshot, closure, report);
            var states = options.NativeClosure is { } projector
                ? LeanClosureValidator.PublicationStates(projector, snapshot, truth.Lean)
                : LeanTruthStates.Resolve(snapshot, truth.Lean);
            var sourceTree = Bare(identity.TreeOid);
            var projection = TruthDagProjectionAssembler.Build(truth.Snapshot, truth.Lean, states,
                options.NativeTopology is { } topology ? request => NativeTruthExport.Projection(topology, "topology", request) : null);
            ImmutableArray<byte> truthExportBytes;
            TruthExportModel truthExport;
            if (options.NativeExporter is { } exporter)
            {
                FrozenContentAddress.ValidateStateEvidence(truth.Snapshot, truth.Lean, states);
                rawLeanReport.Position = 0;
                truthExportBytes = NativeTruthExport.Generate(exporter, snapshot, projection,
                    rawLeanReport, identity.Revision, sourceTree);
                truthExport = TruthExportJsonReader.ReadOwned(truthExportBytes.AsMemory());
            }
            else
            {
                truthExport = ProjectClosedTruth(truth, states, prior, identity.Revision, sourceTree);
                truthExportBytes = TruthExportJsonWriter.Write(truthExport);
            }
            var truthGraph = AssembleTruthGraph(
                contentHashes, truth, projection, rawLeanReportDigest, suppliedDefinitions, options.NativeGraph,
                options.NativeDocuments, out var unresolvedReferences);
            ImmutableArray<byte> truthGraphBytes;
            if (options.NativeGraph is { } graphWriter)
            {
                truthGraphBytes = NativeTruthExport.Graph(graphWriter, truthGraph, truthExport, prior?.ReusedGraphNodes);
                var marked = TruthGraphJsonReader.ReadOwned(truthGraphBytes.AsMemory());
                if (marked.Provenance != truthGraph.Provenance || marked.Truth.Nodes.Length != truthGraph.Truth.Nodes.Length)
                    throw new FormatException("Truth graph writer returned a different projection.");
                truthGraph = marked;
            }
            else
            {
                truthGraph = TruthGraphModelBuilder.WithDeclarationMarkers(truthGraph, truthExport, prior?.ReusedGraphNodes);
                truthGraphBytes = TruthGraphJsonWriter.Write(truthGraph);
            }
            var dagMarkdownBytes = CanonicalDagWriter.Write(projection, truthGraph.Truth);
            var blueprintIndexBytes = BlueprintIndexAssembler.Assemble(snapshot, prior, options.NativeReuse);
            var sourceSnapshot = SourceSnapshotAssembler.Assemble(
                snapshot,
                identity,
                SourceRepository,
                options.ProducerPackageCommit,
                truthGraphBytes,
                rawLeanReportDigest,
                dagMarkdownBytes,
                truthExportBytes,
                options.NativeSnapshot);
            rawLeanReport.Position = 0;
            var bundle = new TruthReleaseBundleInput(
                    sourceSnapshot,
                    truthGraphBytes,
                    default,
                    truthExportBytes,
                    blueprintIndexBytes,
                    new TruthReleaseSource(SourceRepository, identity.Revision, sourceTree),
                    options.Trust,
                    new TruthReleaseProducer(
                        ProducerRepository,
                        options.ProducerPackageCommit,
                        ReadOnly: true),
                    options.ProducedAt)
                {
                    ManifestSchema = TruthReleaseManifestReader.ScheduledSchema,
                };
            var digest = options.NativeBundler is { } bundler
                ? NativeTruthExport.WriteBundle(bundler, options.OutDirectory, bundle, rawLeanReport)
                : TruthReleaseBundleWriter.WriteBundle(options.OutDirectory, bundle, rawLeanReport);
            if (options.DagOutput is not null)
            {
                using var dagOutput = new FileStream(options.DagOutput, FileMode.CreateNew, FileAccess.Write);
                dagOutput.Write(dagMarkdownBytes.AsSpan());
            }
            return new ExplicitCommandResult(
                0,
                $"TRUTH_RELEASE release_digest={digest} source_commit={identity.Revision} "
                    + $"reused_export_nodes={prior?.ReusedGraphNodes.Count ?? 0} unresolved_references={unresolvedReferences} out={Path.GetFullPath(options.OutDirectory)}\n",
                string.Empty);
        }
        catch (Exception exception) when (
            exception is DagLedgerCommandPreparation.RepositoryUnavailableException
                or InvalidOperationException
                or FormatException
                or ArgumentException
                or JsonException
                or IOException
                or UnauthorizedAccessException)
        {
            return new ExplicitCommandResult(
                2,
                string.Empty,
                $"TRUTH_RELEASE_INVALID {exception.Message}\n");
        }
    }

    private static TruthExportModel ProjectClosedTruth(TruthContext truth, ImmutableDictionary<RepoPath, TruthState> states,
        TruthReleaseBase? prior, string revision, string sourceTree)
    {
        var frozen = FrozenStateCatalog.Load(truth.Snapshot, prior?.Changes);
        var adjacency = LeanImportAdjacency.BuildFromSources(truth.Snapshot);
        FrozenContentAddress.ValidateStateEvidence(truth.Snapshot, truth.Lean, states);
        var nodes = ImmutableArray.CreateBuilder<TruthExportNode>();
        FrozenNodeId? Reuse(RepoPath path, ImmutableArray<FrozenNodeId> prerequisites)
        {
            if (prior?.Reuse(path, prerequisites) is not { } previous) return null;
            nodes.Add(previous);
            return FrozenNodeId.Create(previous.FrozenNodeId);
        }
        FrozenContentAddress.VisitClosed(truth.Lean, states, adjacency, prior is null ? null : Reuse, material =>
        {
            var record = frozen.Records.GetValueOrDefault(material.RepoPath);
            if (record is null && prior is not null && FrozenStatePath.TryFromModulePath(material.RepoPath, out var statePath)
                && truth.Snapshot.Files.TryGetValue(statePath, out var stateFile))
                record = FrozenStateRecordLoader.Load(stateFile);
            nodes.Add(TruthExportProjection.ProjectNode(material, record is not null, record, truth.Report));
        });
        return TruthExportModel.Create(nodes.ToImmutable(), revision, sourceTree);
    }

    private static TruthGraphExportModel AssembleTruthGraph(
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> contentHashes,
        TruthContext truth,
        TruthDagProjection projection,
        string rawLeanReportDigest,
        IReadOnlyList<DocumentDefinition> suppliedDefinitions, string? graphWriter, string? documentSelector,
        out int unresolvedReferences)
    {
        var documents = suppliedDefinitions.Select(static definition => definition.RelativePath.Value);
        var provenance = new TruthGraphProvenance(
            graphWriter is null ? SnapshotContentDigest.ComputeContentHashes(contentHashes, documents)
                : NativeTruthExport.ContentDigest(graphWriter, contentHashes, documents),
            rawLeanReportDigest);
        return TruthGraphModelBuilder.Create(
            projection,
            provenance,
            suppliedDefinitions,
            DeclarationCatalog.Create(truth.Report),
            out unresolvedReferences, documentSelector is null ? null :
                request => NativeTruthExport.Projection(documentSelector, "documents", request));
    }

    internal static bool IsReleaseInput(string path) =>
        !path.StartsWith("Meta/Digestion/", StringComparison.Ordinal)
        && !path.StartsWith("docs/", StringComparison.Ordinal);

    private static RepositorySnapshot Decode(RawRepositorySnapshot raw) =>
        SnapshotDecoder.Decode(raw) switch
        {
            SnapshotDecodeOutcome.Decoded decoded => decoded.Snapshot,
            SnapshotDecodeOutcome.InfrastructureFailure failure => throw new InvalidOperationException(
                "immutable revision snapshot is invalid: " + failure.Message),
        };

    private static string Bare(string taggedOid)
    {
        var separator = taggedOid.IndexOf(':', StringComparison.Ordinal);
        return separator < 0 ? taggedOid : taggedOid[(separator + 1)..];
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> arguments,
        out TruthReleaseArguments options,
        out bool missingScribePack)
    {
        options = default;
        missingScribePack = false;
        if (arguments.Count % 2 != 0)
        {
            return false;
        }

        string? outDirectory = null;
        string? dagOutput = null;
        string? baseRelease = null;
        string? nativeExporter = null;
        string? nativeBundler = null;
        string? nativeSnapshot = null;
        string? nativeReuse = null;
        string? nativeGraph = null;
        string? nativeTopology = null;
        string? nativeDocuments = null;
        string? nativeClosure = null;
        string? candidateLeanReport = null;
        string? producerPackageCommit = null;
        string? producedAt = null;
        string? scribePackPath = null;
        string? scribePackDigest = null;
        bool? commitOnProtectedDev = null;
        var requiredChecks = ImmutableArray.CreateBuilder<TruthReleaseRequiredCheck>();
        for (var index = 0; index < arguments.Count; index += 2)
        {
            var value = arguments[index + 1];
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            switch (arguments[index])
            {
                case "--native-exporter" when nativeExporter is null:
                    nativeExporter = value;
                    break;
                case "--native-documents" when nativeDocuments is null:
                    nativeDocuments = value;
                    break;
                case "--native-topology" when nativeTopology is null:
                    nativeTopology = value;
                    break;
                case "--native-graph" when nativeGraph is null:
                    nativeGraph = value;
                    break;
                case "--native-reuse" when nativeReuse is null:
                    nativeReuse = value;
                    break;
                case "--native-snapshot" when nativeSnapshot is null:
                    nativeSnapshot = value;
                    break;
                case "--native-bundler" when nativeBundler is null:
                    nativeBundler = value;
                    break;
                case "--native-closure" when nativeClosure is null:
                    nativeClosure = value;
                    break;
                case "--base-release" when baseRelease is null:
                    baseRelease = value;
                    break;
                case "--dag-output" when dagOutput is null:
                    dagOutput = value;
                    break;
                case "--out" when outDirectory is null:
                    outDirectory = value;
                    break;
                case "--candidate-lean-report" when candidateLeanReport is null:
                    candidateLeanReport = value;
                    break;
                case "--producer-package-commit" when producerPackageCommit is null:
                    producerPackageCommit = value;
                    break;
                case "--produced-at" when producedAt is null:
                    producedAt = value;
                    break;
                case "--scribe-pack" when scribePackPath is null:
                    scribePackPath = value;
                    break;
                case "--scribe-pack-digest" when scribePackDigest is null:
                    scribePackDigest = value;
                    break;
                case "--commit-on-protected-dev" when commitOnProtectedDev is null
                    && bool.TryParse(value, out var parsedCommitOnProtectedDev):
                    commitOnProtectedDev = parsedCommitOnProtectedDev;
                    break;
                case "--required-check" when TryParseRequiredCheck(value, out var requiredCheck):
                    requiredChecks.Add(requiredCheck);
                    break;
                default:
                    return false;
            }
        }

        if (outDirectory is null
            || candidateLeanReport is null
            || producerPackageCommit is null
            || producedAt is null
            || commitOnProtectedDev is null)
        {
            return false;
        }

        if (scribePackPath is null || scribePackDigest is null)
        {
            missingScribePack = true;
            return false;
        }

        if (!ScribePackInput.IsDigest(scribePackDigest))
        {
            return false;
        }

        options = new TruthReleaseArguments(
            outDirectory,
            baseRelease,
            dagOutput,
            candidateLeanReport,
            producerPackageCommit,
            producedAt,
            new TruthReleaseTrust(
                commitOnProtectedDev.Value,
                requiredChecks.ToImmutable(),
                BlessedBy: null),
            scribePackPath,
            scribePackDigest,
            nativeExporter,
            nativeBundler,
            nativeSnapshot,
            nativeReuse,
            nativeGraph,
            nativeTopology,
            nativeDocuments,
            nativeClosure);
        return true;
    }

    private static bool TryParseRequiredCheck(
        string value,
        out TruthReleaseRequiredCheck requiredCheck)
    {
        requiredCheck = null!;
        var separator = value.IndexOf('=', StringComparison.Ordinal);
        if (separator <= 0 || separator == value.Length - 1)
        {
            return false;
        }

        requiredCheck = new TruthReleaseRequiredCheck(
            value[..separator],
            value[(separator + 1)..]);
        return true;
    }

    private static ExplicitCommandResult Usage() => new(
        1,
        string.Empty,
        "USAGE: StrataLint truth-release --out DIR [--base-release DIR] [--native-exporter FILE] [--native-bundler FILE] [--native-snapshot FILE] [--native-reuse FILE] [--native-graph FILE] [--native-topology FILE] [--native-documents FILE] [--native-closure FILE] [--dag-output FILE] --candidate-lean-report FILE "
            + "--producer-package-commit COMMIT --produced-at TIMESTAMP "
            + "--commit-on-protected-dev true|false "
            + "[--required-check NAME=CONCLUSION] "
            + "--scribe-pack FILE --scribe-pack-digest HEX64\n");

    private static ExplicitCommandResult MissingScribePackUsage() => new(
        2,
        string.Empty,
        "TRUTH_RELEASE_INVALID required Scribe resource pack: "
            + "--scribe-pack FILE --scribe-pack-digest HEX64\n");

    private readonly record struct TruthReleaseArguments(
        string OutDirectory,
        string? BaseRelease,
        string? DagOutput,
        string CandidateLeanReport,
        string ProducerPackageCommit,
        string ProducedAt,
        TruthReleaseTrust Trust,
        string ScribePackPath,
        string ScribePackDigest,
        string? NativeExporter,
        string? NativeBundler,
        string? NativeSnapshot,
        string? NativeReuse,
        string? NativeGraph,
        string? NativeTopology,
        string? NativeDocuments,
        string? NativeClosure);
}
