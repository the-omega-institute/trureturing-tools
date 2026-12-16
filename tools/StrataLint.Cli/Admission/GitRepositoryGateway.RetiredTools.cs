using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal sealed partial class GitRepositoryGateway
{
    private static bool Eligible(bool available, bool absent, bool active, bool registration = true) =>
        IssuedGitInventory.Releases
            ? IssuedGitInventory.History<bool>(new { op = "retirement", available, absent, active, registration })
            : available && absent && !active && registration;

    private ImmutableArray<string> ReadRetiredTools(string revision, RawRepositorySnapshot current)
    {
        var selector = Path.Combine(AppContext.BaseDirectory, "tools-release-members");
        if (!Eligible(File.Exists(selector), IsAbsent(Path.Combine(root, ToolsRelease.PinPath)),
            current.Entries.Any(entry => ToolsRelease.IsTool(entry.Path) || entry.Path == ToolsRelease.PinPath)))
            return default;
        var previous = ReadSelectedRevision(revision, ["tools", ToolsRelease.PinPath], includeInventory: false,
            expandRelease: false);
        var pin = previous.Entries.SingleOrDefault(entry => entry.Path == ToolsRelease.PinPath);
        if (ToolsRelease.Source(pin is not null, previous.Entries.Any(entry => ToolsRelease.IsTool(entry.Path))) != 1)
            return default;
        var digest = ToolsRelease.ReadDigest(pin!.Bytes.AsMemory());
        var archive = Path.Combine(root, "build", "tools-releases", digest + ".tar.gz");
        if (!IsAbsent(archive)) return default;
        var result = BoundedProcessRunner.Run(selector, [digest, "empty"], root, TimeSpan.FromSeconds(15), 4 * 1024 * 1024);
        if (result.ExitCode == 1 && result.StandardOutput.Length == 0 && result.StandardError.Length == 0)
            return default;
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException("tools release inventory failed: " + StrictUtf8.GetString(result.StandardError).Trim());
        var output = StrictUtf8.GetString(result.StandardOutput);
        var paths = output.EndsWith('\n') ? output[..^1].Split('\n') : [];
        if (IssuedGitInventory.Releases
            ? !IssuedGitInventory.History<bool>(new { op = "inventory", paths })
            : paths.Length == 0 || paths.Any(path => !ToolsRelease.IsTool(path) || !RepoPath.TryCreate(path, out _))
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
        string revision, RawRepositorySnapshot current, IReadOnlyDictionary<string, RawChangeKind> changes)
    {
        if (!File.Exists(admissionExecutable)) return default;
        const string manifest = AdmissionPlanePolicy.FileMapPath;
        var includesDeclaration = changes.Count == 2 && changes.TryGetValue(manifest, out var change)
            && change == RawChangeKind.Modified;
        var previous = ReadSelectedRevision(revision, includesDeclaration ? ["tools", ToolsRelease.PinPath, manifest]
            : ["tools", ToolsRelease.PinPath], includeInventory: includesDeclaration, expandRelease: false);
        var pin = previous.Entries.SingleOrDefault(entry => entry.Path == ToolsRelease.PinPath);
        if (ToolsRelease.Source(pin is not null, previous.Entries.Any(entry => ToolsRelease.IsTool(entry.Path))) != 1)
            return default;

        var digest = ToolsRelease.ReadDigest(pin!.Bytes.AsMemory());
        var archive = $"build/tools-releases/{digest}.tar.gz";
        if (!IsDeltaPathAbsent(archive)) return default;
        var registrationRemoved = includesDeclaration && RemovedPinRegistration(previous, current);
        var request = new Dictionary<string, object>
        {
            ["digest"] = digest,
            ["change_count"] = changes.Count,
            ["pin_deleted"] = changes[ToolsRelease.PinPath] == RawChangeKind.Deleted,
            ["candidate_has_release_paths"] = HasActiveReleasePaths(current) || HasReleaseObstruction(),
        };
        if (registrationRemoved) request["registration_removed"] = true;
        var result = processRunner.Run(admissionExecutable, ["protected-delta-inputs"], root,
            BoundedProcessRunner.HangDetectionBudget, 4 * 1024 * 1024, JsonSerializer.SerializeToUtf8Bytes(request));
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
        {
            var message = StrictUtf8.GetString(result.StandardError).TrimEnd();
            // Older released selectors reject this optional fact. Restore their original archive path.
            if (registrationRemoved && result.ExitCode == 1 && result.StandardOutput.Length == 0
                && message.StartsWith("unknown field `registration_removed`,", StringComparison.Ordinal)) return default;
            throw new InvalidDataException("protected delta inputs: " + message);
        }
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
        if (!IsDeltaPathAbsent(archive) || HasReleaseObstruction()) return default;
        // Recheck the live index and unignored paths after selection. The original
        // snapshot remains the input for the rest of admission.
        var live = GitRepositorySnapshotReader.ReadCurrent(root, readContents: path => includesDeclaration && path == manifest,
            pathspecs: includesDeclaration ? ["tools", ToolsRelease.PinPath, manifest] : ["tools", ToolsRelease.PinPath]);
        var active = HasActiveReleasePaths(live);
        if (!Eligible(File.Exists(admissionExecutable), IsDeltaPathAbsent(archive), active,
            !includesDeclaration || (!active && RemovedPinRegistration(previous, live))))
            return default;
        return ([.. inputs.Paths], new(projected, inputs.Projects));
    }

    private static bool RemovedPinRegistration(RawRepositorySnapshot previous, RawRepositorySnapshot current)
    {
        const string path = AdmissionPlanePolicy.FileMapPath;
        if (current.PathInventory.IsDefault || previous.PathInventory.IsDefault) return false;
        var before = previous.PathInventory.FirstOrDefault(entry => entry.Path == path);
        var after = current.PathInventory.FirstOrDefault(entry => entry.Path == path);
        if (before?.EffectiveMode != "100644" || after?.IndexMode != before.EffectiveMode
            || after.EffectiveMode != before.EffectiveMode) return false;
        var original = previous.Entries.FirstOrDefault(entry => entry.Path == path && entry.ContentWasRead);
        var candidate = current.Entries.FirstOrDefault(entry => entry.Path == path && entry.ContentWasRead);
        return original is not null && candidate is not null
            && FileMapDocuments.RemovesOnlyRegistration(original.Bytes.AsSpan(), candidate.Bytes.AsSpan(), ToolsRelease.PinPath);
    }

    private static bool HasActiveReleasePaths(RawRepositorySnapshot snapshot)
    {
        static bool IsReleasePath(string path) => path is ToolsRelease.PinPath or "tools" || ToolsRelease.IsTool(path);
        return snapshot.PathInventory.IsDefault || snapshot.PathInventory.Any(entry => IsReleasePath(entry.Path))
            || snapshot.Entries.Any(entry => IsReleasePath(entry.Path));
    }

    private bool HasReleaseObstruction()
    {
        if (!IsDeltaPathAbsent(ToolsRelease.PinPath)) return true;
        var tools = Path.Combine(root, "tools");
        if (IsAbsent(tools)) return false;
        // The independently installed report runtime stages ignored files here.
        // The legacy installer leaves its own stamp. Obstructions and links
        // still disqualify the archive-free comparison, even under an ignore rule.
        if (!IsAbsent(Path.Combine(tools, ".release-sha256"))) return true;
        try
        {
            var pending = new Stack<string>();
            pending.Push(tools);
            while (pending.TryPop(out var directory))
            {
                if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    != FileAttributes.Directory)
                    return true;
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return true;
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                }
            }
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private bool IsDeltaPathAbsent(string path)
    {
        if (!IsAbsent(Path.Combine(root, path))) return false;
        FileMapSymlinkPolicy.RequirePlainAncestors(root, path, new HashSet<string>(StringComparer.Ordinal));
        return true;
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
