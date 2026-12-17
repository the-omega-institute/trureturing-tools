using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;
using Trureturing.Truth;

namespace StrataLint.Cli;

internal static class SourceSnapshotAssembler
{
    internal static SourceSnapshotModel Assemble(
        RepositorySnapshot snapshot,
        FrozenRevisionIdentity identity,
        string sourceRepository,
        string producerPackageCommit,
        ImmutableArray<byte> truthGraphBytes,
        string rawLeanReportDigest,
        ImmutableArray<byte> dagMarkdownBytes,
        ImmutableArray<byte> truthExportBytes,
        string? nativeSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRepository);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerPackageCommit);

        if (nativeSnapshot is not null)
        {
            var request = new
            {
                source_repo = sourceRepository,
                source_commit = identity.Revision,
                source_tree = identity.TreeOid,
                producer_package_commit = producerPackageCommit,
                toolchain = snapshot.TryGetFile("lean-toolchain", out var toolchain) ? toolchain.Text : null,
                manifest = snapshot.TryGetFile("lake-manifest.json", out var manifest) ? manifest.Text : null,
                truth_graph_sha256 = Digest(truthGraphBytes),
                raw_lean_report_sha256 = rawLeanReportDigest,
                dag_md_sha256 = Digest(dagMarkdownBytes),
                declarations_sha256 = Digest(truthExportBytes),
            };
            ProcessOutput result;
            try
            {
                result = BoundedProcessRunner.Run(Path.GetFullPath(nativeSnapshot), ["snapshot"], AppContext.BaseDirectory,
                    BoundedProcessRunner.HangDetectionBudget, 1024 * 1024, JsonSerializer.SerializeToUtf8Bytes(request));
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new InvalidOperationException("Could not execute the selected Truth snapshot writer.", error);
            }
            if (result.ExitCode != 0)
            {
                var error = Encoding.UTF8.GetString(result.StandardError).TrimEnd();
                const string prefix = "truth-export: ";
                throw new FormatException(error.StartsWith(prefix, StringComparison.Ordinal)
                    ? error[prefix.Length..] : $"Truth snapshot writer exited with {result.ExitCode}: {error}");
            }
            var model = SourceSnapshotJsonReader.Read(result.StandardOutput);
            if (model.SourceRepo != sourceRepository || model.SourceCommit != identity.Revision
                || model.SourceTree != Bare(identity.TreeOid) || model.ProducerPackageCommit != producerPackageCommit
                || model.TruthGraphSha256 != request.truth_graph_sha256 || model.RawLeanReportSha256 != rawLeanReportDigest
                || model.DagMdSha256 != request.dag_md_sha256 || model.DeclarationsSha256 != request.declarations_sha256)
                throw new FormatException("Truth snapshot writer returned a different source or payload.");
            return model;
        }

        return new SourceSnapshotModel(
            SourceSnapshotJsonReader.Schema,
            sourceRepository,
            identity.Revision,
            Bare(identity.TreeOid),
            LeanToolchain(snapshot),
            MathlibRevision(snapshot),
            producerPackageCommit,
            Digest(truthGraphBytes),
            rawLeanReportDigest,
            Digest(dagMarkdownBytes),
            Digest(truthExportBytes));
    }

    private static string LeanToolchain(RepositorySnapshot snapshot)
    {
        var text = RequiredFile(snapshot, "lean-toolchain").Text;
        if (text.Contains('\r', StringComparison.Ordinal))
        {
            throw new FormatException("lean-toolchain contains CR bytes.");
        }

        var value = text.EndsWith('\n') ? text[..^1] : text;
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\n', StringComparison.Ordinal))
        {
            throw new FormatException("lean-toolchain must contain exactly one non-empty line.");
        }

        return value;
    }

    private static string MathlibRevision(RepositorySnapshot snapshot)
    {
        try
        {
            using var document = JsonDocument.Parse(RequiredFile(snapshot, "lake-manifest.json").Text);
            if (!document.RootElement.TryGetProperty("packages", out var packages)
                || packages.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("lake-manifest.json packages must be an array.");
            }

            var matches = packages.EnumerateArray()
                .Where(static package => package.ValueKind == JsonValueKind.Object
                    && package.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && name.GetString() == "mathlib")
                .ToArray();
            if (matches.Length != 1
                || !matches[0].TryGetProperty("rev", out var revision)
                || revision.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(revision.GetString()))
            {
                throw new FormatException(
                    "lake-manifest.json must contain exactly one mathlib package with a rev.");
            }

            return revision.GetString()!;
        }
        catch (JsonException exception)
        {
            throw new FormatException("lake-manifest.json is invalid JSON.", exception);
        }
    }

    private static RepositoryFile RequiredFile(RepositorySnapshot snapshot, string path) =>
        snapshot.TryGetFile(path, out var file)
            ? file
            : throw new FormatException($"immutable revision is missing {path}.");

    private static string Digest(ImmutableArray<byte> bytes) =>
        "sha256:" + Sha256Sums.HashHex(bytes.AsSpan());

    private static string Bare(string taggedOid)
    {
        var separator = taggedOid.IndexOf(':', StringComparison.Ordinal);
        return separator < 0 ? taggedOid : taggedOid[(separator + 1)..];
    }
}
