using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal sealed partial class GitRepositoryGateway
{
    private ImmutableArray<string> ReadRetiredTools(string revision, RawRepositorySnapshot current)
    {
        var selector = Path.Combine(AppContext.BaseDirectory, "tools-release-members");
        if (!File.Exists(selector) || !IsAbsent(Path.Combine(root, ToolsRelease.PinPath))
            || current.Entries.Any(entry => ToolsRelease.IsTool(entry.Path) || entry.Path == ToolsRelease.PinPath))
            return default;
        var previous = ReadSelectedRevision(revision, ["tools", ToolsRelease.PinPath], includeInventory: false,
            expandRelease: false);
        var pin = previous.Entries.SingleOrDefault(entry => entry.Path == ToolsRelease.PinPath);
        if (pin is null || previous.Entries.Any(entry => ToolsRelease.IsTool(entry.Path))) return default;
        var digest = ToolsRelease.ReadDigest(pin.Bytes.AsMemory());
        var archive = Path.Combine(root, "build", "tools-releases", digest + ".tar.gz");
        if (!IsAbsent(archive)) return default;
        var result = BoundedProcessRunner.Run(selector, [digest, "empty"], root, TimeSpan.FromSeconds(15), 4 * 1024 * 1024);
        if (result.ExitCode == 1 && result.StandardOutput.Length == 0 && result.StandardError.Length == 0)
            return default;
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException("tools release inventory failed: " + StrictUtf8.GetString(result.StandardError).Trim());
        var output = StrictUtf8.GetString(result.StandardOutput);
        var paths = output.EndsWith('\n') ? output[..^1].Split('\n') : [];
        if (paths.Length == 0 || paths.Any(path => !ToolsRelease.IsTool(path) || !RepoPath.TryCreate(path, out _))
            || paths.Distinct(StringComparer.Ordinal).Count() != paths.Length)
            throw new InvalidDataException("tools release inventory emitted invalid paths");
        return IsAbsent(archive) && IsAbsent(Path.Combine(root, ToolsRelease.PinPath)) ? [.. paths] : default;
    }

    public RawRepositorySnapshot ReadSourceBaseline(PreparedRepository prepared)
    {
        if (prepared.RetiredTools.IsDefault) return AdmissionRepositoryInputs.ReadBaseline(this, prepared.Revision);
        var snapshot = ReadRevisionProjection(prepared.Revision, AdmissionRepositoryInputs.NeedsBody, null, expandRelease: false);
        // The source prerequisite compares directory membership. Its original FILEMAP and includes are Git entries.
        var entries = snapshot.Entries.Concat(prepared.RetiredTools.Select(path =>
            new RawRepositoryEntry(path, [], ContentWasRead: false)));
        return RawRepositorySnapshot.Create(entries.OrderBy(entry => entry.Path, StringComparer.Ordinal), snapshot.PathInventory);
    }

    private sealed record RetiredDeltaInputs(
        [property: JsonPropertyName("paths")] string[] Paths,
        [property: JsonPropertyName("projects")] Dictionary<string, string> Projects,
        [property: JsonPropertyName("sources")] Dictionary<string, string> Sources);

    private (ImmutableArray<string> Paths, ProtectedDeltaBaseline? Baseline) ReadRetiredDelta(
        string revision, RawRepositorySnapshot current, int changeCount, RawChangeKind pinKind)
    {
        if (!File.Exists(admissionExecutable)) return default;
        var previous = ReadSelectedRevision(revision, ["tools", ToolsRelease.PinPath], includeInventory: false,
            expandRelease: false);
        if (previous.Entries.SingleOrDefault(entry => entry.Path == ToolsRelease.PinPath) is not { } pin
            || previous.Entries.Any(entry => ToolsRelease.IsTool(entry.Path))) return default;

        var digest = ToolsRelease.ReadDigest(pin.Bytes.AsMemory());
        var archive = Path.Combine(root, "build", "tools-releases", digest + ".tar.gz");
        if (!IsAbsent(archive)) return default;
        var currentPin = Path.Combine(root, ToolsRelease.PinPath);
        var tools = Path.Combine(root, "tools");
        static bool IsReleasePath(string path) => path == ToolsRelease.PinPath || ToolsRelease.IsTool(path);
        bool CandidateAbsent() => IsAbsent(currentPin) && IsAbsent(tools);
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            digest,
            change_count = changeCount,
            pin_deleted = pinKind == RawChangeKind.Deleted,
            candidate_has_release_paths = current.Entries.Any(entry => IsReleasePath(entry.Path))
                || current.PathInventory.IsDefault || current.PathInventory.Any(entry => IsReleasePath(entry.Path))
                || !CandidateAbsent(),
        });
        var result = processRunner.Run(admissionExecutable, ["protected-delta-inputs"], root,
            BoundedProcessRunner.HangDetectionBudget, 4 * 1024 * 1024, request);
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException("protected delta inputs: " + StrictUtf8.GetString(result.StandardError).TrimEnd());
        var inputs = JsonSerializer.Deserialize<RetiredDeltaInputs>(result.StandardOutput);
        if (inputs is null) return default;

        var snapshot = ReadRevisionProjection(revision, AdmissionRepositoryInputs.NeedsBody, null, expandRelease: false);
        var entries = snapshot.Entries.Concat(inputs.Paths.Select(path => inputs.Sources.TryGetValue(path, out var source)
            ? RawRepositoryEntry.FromText(path, source)
            : new RawRepositoryEntry(path, [], ContentWasRead: false)));
        // Released members have no Git index identity. Keep the original Git inventory,
        // including both FILEMAP policy and tracked topology endpoints.
        var projected = RawRepositorySnapshot.Create(entries.OrderBy(entry => entry.Path, StringComparer.Ordinal),
            snapshot.PathInventory);
        if (SnapshotDecoder.Decode(projected) is SnapshotDecodeOutcome.Decoded decoded
            && !RegImplementationBoundary.CanReadHistoricalClosure(decoded.Snapshot))
            return default;
        return IsAbsent(archive) && CandidateAbsent() ? ([.. inputs.Paths], new(projected, inputs.Projects)) : default;
    }

    private static bool IsAbsent(string path)
    {
        // The leaf probe can report a missing path when an ancestor blocks traversal.
        // Walk back to the first existing entry and let the comparator handle obstructions.
        try
        {
            for (string? probe = path; probe is not null; probe = Path.GetDirectoryName(probe))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(probe); }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue;
                }

                if (probe == path || (attributes & FileAttributes.Directory) == 0)
                    return false;
                return (attributes & FileAttributes.ReparsePoint) == 0
                    || Directory.ResolveLinkTarget(probe, returnFinalTarget: true) is { Exists: true };
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }
}
