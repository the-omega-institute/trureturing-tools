using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Trureturing.Truth;

/// <summary>The typed inputs needed to assemble the five-artifact truth-release bundle.</summary>
public sealed record TruthReleaseBundleInput(
    SourceSnapshotModel SourceSnapshot,
    ImmutableArray<byte> TruthGraphBytes,
    ImmutableArray<byte> RawLeanReportBytes,
    ImmutableArray<byte> TruthExportBytes,
    ImmutableArray<byte> BlueprintIndexBytes,
    TruthReleaseSource Source,
    TruthReleaseTrust Trust,
    TruthReleaseProducer Producer,
    string ProducedAt)
{
    public string ManifestSchema { get; init; } = TruthReleaseManifestReader.Schema;
}

/// <summary>
/// The package-owned write authority for a truth-release bundle. It assigns every wire filename,
/// hashes the exact artifact bytes it writes, emits canonical SHA256SUMS, emits the canonical manifest,
/// and finally publishes a transport-neutral coordinate for downstream services.
/// </summary>
public static class TruthReleaseBundleWriter
{
    // Transport filenames are stable; the manifest and snapshot carry their own schema tags.
    public const string SourceSnapshotFileName = "source-snapshot.v1.json";
    public const string TruthGraphFileName = "truth-graph.v1.json";
    public const string RawLeanReportFileName = "raw-lean-report.json";
    // Transport name is stable; the artifact's schema_version/dialect specify its V2 content contract.
    public const string TruthExportFileName = "truth-export.v1.json";
    public const string BlueprintIndexFileName = "blueprint-index.v1.json";
    public const string Sha256SumsFileName = "SHA256SUMS";
    public const string ManifestFileName = "release-manifest.v1.json";
    public const string PublicationFileName = "truth-release-publication.v1.json";

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string WriteBundle(string outputDirectory, TruthReleaseBundleInput input)
        => WriteBundle(outputDirectory, input, rawLeanReport: null);

    public static string WriteBundle(string outputDirectory, TruthReleaseBundleInput input, Stream? rawLeanReport)
    {
        ArgumentNullException.ThrowIfNull(outputDirectory);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.SourceSnapshot);
        ArgumentNullException.ThrowIfNull(input.Source);
        ArgumentNullException.ThrowIfNull(input.Trust);
        ArgumentNullException.ThrowIfNull(input.Producer);
        ArgumentNullException.ThrowIfNull(input.ProducedAt);

        Directory.CreateDirectory(outputDirectory);
        var artifacts = new[]
        {
            new ArtifactBytes(SourceSnapshotFileName, SourceSnapshotJsonWriter.Write(input.SourceSnapshot)),
            new ArtifactBytes(TruthGraphFileName, input.TruthGraphBytes),
            new ArtifactBytes(TruthExportFileName, input.TruthExportBytes),
            new ArtifactBytes(BlueprintIndexFileName, input.BlueprintIndexBytes),
        };

        foreach (var artifact in artifacts)
        {
            File.WriteAllBytes(Path.Combine(outputDirectory, artifact.File), artifact.Bytes.ToArray());
        }

        var hexByName = artifacts.ToDictionary(
            static artifact => artifact.File,
            static artifact => Sha256Sums.HashHex(artifact.Bytes.AsSpan()),
            StringComparer.Ordinal);
        var reportPath = Path.Combine(outputDirectory, RawLeanReportFileName);
        if (rawLeanReport is null)
        {
            File.WriteAllBytes(reportPath, input.RawLeanReportBytes.AsSpan());
            hexByName.Add(RawLeanReportFileName, Sha256Sums.HashHex(input.RawLeanReportBytes.AsSpan()));
        }
        else
        {
            using (var output = File.Create(reportPath))
                rawLeanReport.CopyTo(output);
            using var written = File.OpenRead(reportPath);
            var digest = Convert.ToHexStringLower(SHA256.HashData(written));
            if (!string.Equals("sha256:" + digest, input.SourceSnapshot.RawLeanReportSha256, StringComparison.Ordinal))
                throw new FormatException("Raw Lean report changed after validation.");
            hexByName.Add(RawLeanReportFileName, digest);
        }

        var sumsBytes = Utf8.GetBytes(Sha256Sums.Format(hexByName));
        File.WriteAllBytes(Path.Combine(outputDirectory, Sha256SumsFileName), sumsBytes);
        var releaseDigest = Sha256Sums.ReleaseDigest(sumsBytes);

        TruthReleaseArtifact Artifact(string file) => new(file, "sha256:" + hexByName[file]);
        var manifest = new TruthReleaseManifest(
            input.Source,
            input.Trust,
            input.Producer,
            new TruthReleaseArtifacts(
                Artifact(SourceSnapshotFileName),
                Artifact(TruthGraphFileName),
                Artifact(RawLeanReportFileName),
                Artifact(TruthExportFileName),
                Artifact(BlueprintIndexFileName)),
            releaseDigest,
            input.ProducedAt)
        {
            Schema = input.ManifestSchema,
        };
        var manifestBytes = TruthReleaseManifestJsonWriter.Write(manifest);
        File.WriteAllBytes(Path.Combine(outputDirectory, ManifestFileName), manifestBytes.ToArray());

        // This coordinate is intentionally outside SHA256SUMS. It names the already-complete bundle
        // by the out-of-band release digest and carries no physical locator, queue, or consumer semantics.
        var publication = new TruthReleasePublication(
            releaseDigest,
            releaseDigest,
            input.Source.SourceCommit,
            input.Source.SourceTree,
            input.Producer.PackageCommit);
        var publicationBytes = TruthReleasePublicationJsonWriter.Write(publication);
        File.WriteAllBytes(
            Path.Combine(outputDirectory, PublicationFileName),
            publicationBytes.ToArray());
        return releaseDigest;
    }

    private sealed record ArtifactBytes(string File, ImmutableArray<byte> Bytes);
}
