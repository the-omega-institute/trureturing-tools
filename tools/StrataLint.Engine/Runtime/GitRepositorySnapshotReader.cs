using StrataLint.Runtime;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;

namespace StrataLint.Engine;

internal static class GitRepositorySnapshotReader
{
    private const int MaximumGitOutputBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint SnapshotPlan(uint operation, uint flags, uint oidLength);

    private static readonly Lazy<SnapshotPlan> Plan = new(() =>
        Marshal.GetDelegateForFunctionPointer<SnapshotPlan>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_git_snapshot_v1")));

    private static uint Decide(uint operation, uint flags, uint maximum, uint oidLength = 0)
    {
        var result = Plan.Value(operation, flags, oidLength);
        return result <= maximum ? result : throw new InvalidDataException("invalid native Git snapshot decision");
    }

    private enum ProbeKind : uint { Link, Directory, Absent, Irregular, Regular, Executable }

    [Flags]
    private enum ReadAction : uint { None = 0, Body = 1, Digest = 2 }

    // readContents only projects regular bodies, never entries or link bytes.
    // FILEMAP policy bytes are retained for the same structural validation and
    // effective inventory as the full reader. pathspecs bound enumeration itself:
    // a scoped reader probes only paths inside them plus the referents of links it
    // retains, so its cost follows its inputs rather than the repository size, and
    // each retained link is validated as the full reader validates it. Include the
    // policy documents in the scope when links inside it must be validated.
    internal static RawRepositorySnapshot ReadCurrent(string repositoryRoot, Func<string, bool>? include = null,
        Func<string, bool>? readContents = null, IReadOnlyList<string>? pathspecs = null)
        => ReadCurrentCore(repositoryRoot, include, null, readContents, pathspecs);

    internal static RawRepositorySnapshot ReadCurrentProjection(string repositoryRoot,
        Func<string, bool> readContents, Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
    {
        ArgumentNullException.ThrowIfNull(readContents);
        return ReadCurrentCore(repositoryRoot, null, null, readContents,
            observeContentDigest: observeContentDigest);
    }

    // Visit every file while retaining only the bytes needed for the same link
    // validation as a full snapshot. Identity consumers need the complete path
    // inventory, but do not need all file bodies alive at once.
    internal static ImmutableArray<RepositoryPathInventoryEntry> VisitCurrent(string repositoryRoot, Action<RawRepositoryEntry> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        return ReadCurrentCore(repositoryRoot, null, visit).PathInventory;
    }

    private static RawRepositorySnapshot ReadCurrentCore(string repositoryRoot, Func<string, bool>? include,
        Action<RawRepositoryEntry>? visit, Func<string, bool>? readContents = null,
        IReadOnlyList<string>? pathspecs = null,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var root = Path.GetFullPath(repositoryRoot);
        var read = Collect(root, include, visit, readContents, pathspecs, observeContentDigest);
        if (pathspecs is not null)
        {
            // A referent that is not itself an enumerated path may lie wholly or partly
            // outside the scope. Chains and links inside target directories are rejected,
            // so one widening reaches every path the full reader checks for these links.
            var discovered = read.Paths.ToHashSet(StringComparer.Ordinal);
            var missing = read.Entries.Where(entry => read.Links.Contains(entry.Path))
                .Select(static entry => FileMapSymlinkPolicy.Referent(entry.Path, entry.Bytes.AsSpan()))
                .OfType<string>()
                .Where(referent => !discovered.Contains(referent))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (missing.Length > 0)
                read = Collect(root, include, visit, readContents,
                    [.. pathspecs, .. missing.Select(static referent => ":(literal)" + referent)], observeContentDigest);
        }

        FileMapSymlinkPolicy.ValidateSnapshot(read.Entries, read.Links, read.Paths, path =>
        {
            FileMapSymlinkPolicy.RequirePlainAncestors(root, path, read.InspectedDirectories);
            var info = new FileInfo(Path.Combine(root, path));
            return info.Exists || Directory.Exists(info.FullName) || info.LinkTarget is not null;
        });
        return RawRepositorySnapshot.Create(read.Entries, read.Inventory.ToImmutable());
    }

    private static (ImmutableArray<RawRepositoryEntry>.Builder Entries,
        ImmutableArray<RepositoryPathInventoryEntry>.Builder Inventory, HashSet<string> Links, string[] Paths,
        HashSet<string> InspectedDirectories) Collect(string root, Func<string, bool>? include,
        Action<RawRepositoryEntry>? visit, Func<string, bool>? readContents, IReadOnlyList<string>? pathspecs,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest)
    {
        var scopes = IssuedGitInventory.Enabled
            ? IssuedGitInventory.Scopes(null, pathspecs)
            : EnumerationScopes(pathspecs).ToArray();
        var tracked = GitIndexRepositoryFiles.Read(root, scopes[0]);
        if (scopes.Length > 1)
        {
            for (var index = 1; index < scopes.Length; index++)
            {
                var scope = scopes[index];
                var additional = GitIndexRepositoryFiles.Read(root, scope);
                if (IssuedGitInventory.Enabled)
                    IssuedGitInventory.RequireStableModes(tracked, additional);
                foreach (var (path, entry) in additional)
                {
                    if (!IssuedGitInventory.Enabled
                        && tracked.TryGetValue(path, out var previous) && previous.Mode != entry.Mode)
                        throw new InvalidOperationException($"git index mode changed during enumeration: {path}");
                    tracked[path] = entry;
                }
            }
        }
        var untrackedScopes = IssuedGitInventory.Enabled
            ? IssuedGitInventory.Scopes(root, pathspecs)
            : UntrackedEnumerationScopes(root, pathspecs);
        var untracked = new List<string>();
        foreach (var scope in untrackedScopes)
        {
            var bytes = Git(root, ["ls-files", "--others", "--exclude-standard", "-z", .. scope]);
            untracked.AddRange(IssuedGitInventory.Enabled
                ? IssuedGitInventory.Untracked(bytes) : ParseNulStrings(bytes));
        }
        var release = ToolsRelease.Current(root);
        var releasePaths = release?.Files.Keys.Where(path => pathspecs is null || pathspecs.Count == 0
            || pathspecs.Any(selection => MatchesRevisionSelection(path, selection))).ToArray() ?? [];
        if (!IssuedGitInventory.Enabled && releasePaths.Any(tracked.ContainsKey))
            throw new InvalidDataException("candidate contains both tracked tools and a tools release pin");
        var paths = IssuedGitInventory.Enabled
            ? IssuedGitInventory.Merge(tracked.Keys, releasePaths, untracked)
            : tracked.Keys.Concat(releasePaths).Concat(untracked)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var entries = ImmutableArray.CreateBuilder<RawRepositoryEntry>();
        var inventory = ImmutableArray.CreateBuilder<RepositoryPathInventoryEntry>();
        var links = new HashSet<string>(StringComparer.Ordinal);
        var inspectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        void Retain(RawRepositoryEntry entry, bool link = false)
        {
            visit?.Invoke(entry);
            var document = visit is not null && !link && FileMapDocuments.IsPolicyPath(entry.Path);
            var keep = IssuedGitInventory.Projects
                ? Decide(2, (visit is null ? 0u : 1u) | (link ? 2u : 0u) | (document ? 4u : 0u), 1) == 1
                : visit is null || link || document;
            entries.Add(keep ? entry : entry with { Bytes = [], ContentWasRead = false });
        }
        for (var offset = 0; offset < paths.Length; offset += ProbeWindowPaths)
        {
            var probes = new PathProbe[Math.Min(ProbeWindowPaths, paths.Length - offset)];
            // Path validation and ancestor inspection keep path order; each failure is
            // raised when its own path is reached, exactly as a sequential read would.
            for (var index = 0; index < probes.Length; index++)
            {
                var path = paths[offset + index];
                var probe = probes[index] = new PathProbe(path, Path.Combine(root, path));
                try
                {
                    if (!RepoPath.TryCreate(path, out _))
                    {
                        throw new InvalidOperationException($"git emitted an invalid repository path: {path}");
                    }

                    if (tracked.TryGetValue(path, out var indexed) && !IsSupportedMode(indexed.Mode))
                    {
                        throw new InvalidOperationException(
                            $"non-regular repository entry {path} has git mode {indexed.Mode}");
                    }

                    FileMapSymlinkPolicy.RequirePlainAncestors(root, path, inspectedDirectories);
                    probe.Included = include is null || include(path);
                    probe.WantsContents = readContents is null || readContents(path) || FileMapDocuments.IsPolicyPath(path);
                    probe.WantsContentDigest = observeContentDigest is not null;
                }
                catch (Exception exception)
                {
                    probe.Failure = ExceptionDispatchInfo.Capture(exception);
                }
            }

            // Independent lstat and body reads run concurrently; results stay indexed.
            if (probes.Length >= ParallelProbeThreshold)
                Parallel.ForEach(probes, static probe => probe.Load());
            else
                foreach (var probe in probes) probe.Load();

            foreach (var probe in probes)
            {
                probe.Failure?.Throw();
                var path = probe.Path;
                var kind = probe.Kind;
                var indexMode = tracked.TryGetValue(path, out var indexedEntry) ? indexedEntry.Mode : null;
                if (release is not null && release.Files.TryGetValue(path, out var member))
                {
                    var regular = kind is ProbeKind.Regular or ProbeKind.Executable;
                    var mode = (kind == ProbeKind.Executable ? "100755" : "100644") == member.Mode;
                    bool? bytes = probe.Body is null ? null : probe.Body.AsSpan().SequenceEqual(member.Bytes.AsSpan());
                    bool? hash = probe.ContentDigest is null ? null : probe.ContentDigest.AsSpan().SequenceEqual(member.Hash);
                    if (IssuedGitInventory.Releases
                        ? !IssuedGitInventory.History<bool>(new { op = "installed", regular, mode, bytes, hash })
                        : !regular || !mode || bytes == false || hash == false)
                        throw new InvalidDataException($"installed file differs from pinned tools release: {path}");
                }
                if (kind == ProbeKind.Link)
                {
                    var linkBytes = ReadLinkBytes(root, probe.FullPath, probe.LinkTarget!);
                    inventory.Add(new(path, indexMode, "symlink", "120000", StrictUtf8.GetString(linkBytes)));
                    if (!probe.Included) continue;
                    links.Add(path);
                    observeContentDigest?.Invoke(path, SHA256.HashData(linkBytes));
                    Retain(new RawRepositoryEntry(path, ImmutableArray.CreateRange(linkBytes)), link: true);
                    continue;
                }

                if (kind == ProbeKind.Directory)
                    throw new InvalidOperationException($"non-regular repository entry {path} is a directory");
                if (kind == ProbeKind.Absent)
                {
                    inventory.Add(new(path, indexMode, "absent", null, null));
                    continue;
                }

                if (kind == ProbeKind.Irregular)
                {
                    throw new InvalidOperationException(
                        $"non-regular repository entry {path} is not a plain file");
                }

                inventory.Add(new(path, indexMode, "regular", kind == ProbeKind.Executable ? "100755" : "100644", null));
                if (!probe.Included) continue;
                probe.BodyFailure?.Throw();
                if (probe.ContentDigest is { } contentDigest) observeContentDigest?.Invoke(path, contentDigest);
                // The fresh read buffer has no mutable alias; the snapshot owns it.
                Retain(new RawRepositoryEntry(path, probe.Body is { } body
                    ? ImmutableCollectionsMarshal.AsImmutableArray(body) : [], ContentWasRead: probe.Body is not null));
            }
        }

        return (entries, inventory, links, paths, inspectedDirectories);
    }

    private static IEnumerable<string[]> UntrackedEnumerationScopes(string root, IReadOnlyList<string>? pathspecs)
    {
        // Git can descend through an entire untracked tree even when a shallow
        // glob admits only its parent's immediate files. Expand only that glob's
        // immediate entries; Git still decides ignore rules and untrackedness.
        // Exclusions and other magic retain their single-invocation semantics.
        if (pathspecs is null || pathspecs.Count == 0 || HasOtherPathspecMagic(pathspecs))
        {
            foreach (var scope in EnumerationScopes(pathspecs)) yield return scope;
            yield break;
        }
        var expanded = new List<string>();
        foreach (var pathspec in pathspecs)
        {
            const string glob = ":(glob)";
            var prefix = pathspec.StartsWith(glob, StringComparison.Ordinal) && pathspec.EndsWith("/*", StringComparison.Ordinal)
                ? pathspec[glob.Length..^2] : null;
            if (prefix is null || prefix.IndexOfAny(['*', '?', '[', ']']) >= 0 || !RepoPath.TryCreate(prefix, out _))
            {
                expanded.Add(pathspec);
                continue;
            }
            var directory = new DirectoryInfo(Path.Combine(root, prefix));
            var linkedAncestor = false;
            for (var ancestor = directory.Parent; ancestor is not null && ancestor.FullName != root; ancestor = ancestor.Parent)
                if (ancestor.LinkTarget is not null)
                {
                    linkedAncestor = true;
                    break;
                }
            if (linkedAncestor || !directory.Exists || directory.LinkTarget is not null)
            {
                expanded.Add(pathspec);
                continue;
            }
            foreach (var entry in directory.EnumerateFileSystemInfos())
                if ((entry.Attributes & FileAttributes.Directory) == 0 || entry.LinkTarget is not null)
                    expanded.Add(":(literal)" + prefix + "/" + entry.Name);
        }
        // An empty shallow glob is an empty selection, not an unscoped query.
        if (expanded.Count > 0)
            foreach (var scope in EnumerationScopes(expanded)) yield return scope;
    }

    private static bool HasOtherPathspecMagic(IReadOnlyList<string> pathspecs) =>
        pathspecs.Any(static path => path.StartsWith(':')
            && !path.StartsWith(":(literal)", StringComparison.Ordinal)
            && !path.StartsWith(":(glob)", StringComparison.Ordinal));

    private static IEnumerable<string[]> EnumerationScopes(IReadOnlyList<string>? pathspecs)
    {
        if (pathspecs is null || pathspecs.Count == 0)
        {
            yield return pathspecs is null ? [] : ["--"];
            yield break;
        }

        // Positive path selections form a union. Other Git magic, including
        // exclusions, retains its native single-invocation semantics.
        if (HasOtherPathspecMagic(pathspecs))
        {
            yield return ["--", .. pathspecs];
            yield break;
        }

        var limit = OperatingSystem.IsWindows() ? 16 * 1024 : 64 * 1024;
        var batch = new List<string>();
        var bytes = 0;
        foreach (var path in pathspecs)
        {
            var size = StrictUtf8.GetByteCount(path) + 1 + IntPtr.Size;
            if (batch.Count > 0 && bytes + size > limit)
            {
                yield return ["--", .. batch];
                batch.Clear();
                bytes = 0;
            }
            batch.Add(path);
            bytes += size;
        }
        if (batch.Count > 0) yield return ["--", .. batch];
    }

    internal static RawRepositorySnapshot ReadRevision(string repositoryRoot, string revision,
        IReadOnlyList<string>? paths = null, bool includeInventory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        var root = Path.GetFullPath(repositoryRoot);
        return ReadRevision(
            revision,
            (arguments, maximumOutputBytes, standardInput) => GitRaw(
                root,
                arguments,
                maximumOutputBytes,
                standardInput),
            (arguments, maximumErrorBytes, standardInput, readStandardOutput) =>
                BoundedProcessRunner.RunStreaming("git", arguments, root, TimeSpan.FromSeconds(120),
                    maximumErrorBytes, readStandardOutput, standardInput),
            paths, root, includeInventory);
    }

    internal static RawRepositorySnapshot ReadRevisionProjection(string revision,
        GitStreamReader<GitRepositoryTreeEntry[]> readTree,
        GitStreamReader<IReadOnlyDictionary<string, GitRepositoryBlob>> runGitStreaming,
        Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null, string? repositoryRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(readContents);
        var tree = GitRepositoryTreeStream.Read(revision, readTree)
            .OrderBy(static entry => entry.Path, StringComparer.Ordinal).ToArray();
        foreach (var entry in tree)
            if (!IsProtectedEntry(entry))
                throw new InvalidOperationException($"protected base has non-regular entry {entry.Path} ({entry.Mode} {entry.ObjectType})");

        var snapshot = IssuedGitInventory.Projects ? Project() : Standalone();
        return repositoryRoot is null ? snapshot : ToolsRelease.AtRevision(repositoryRoot, snapshot,
            static _ => true, readContents, observeContentDigest);

        IReadOnlyDictionary<string, GitRepositoryBlob> ReadBlobs(GitRepositoryTreeEntry[] objects,
            HashSet<string> retainedObjects, string request)
        {
            if (objects.Length == 0) return new Dictionary<string, GitRepositoryBlob>(StringComparer.Ordinal);
            var result = runGitStreaming(["cat-file", "--batch"], MaximumGitOutputBytes, StrictUtf8.GetBytes(request),
                (stream, cancellation) => ParseBatchStream(objects, retainedObjects,
                    observeContentDigest is not null, stream, cancellation));
            EnsureSuccess(new ProcessOutput(result.ExitCode, [], result.StandardError));
            return result.StandardOutput;
        }

        RawRepositorySnapshot Project()
        {
            var plan = IssuedGitInventory.Project(tree, readContents, observeContentDigest is not null);
            var blobs = ReadBlobs(plan.Objects.Select(i => tree[i]).ToArray(),
                plan.Retain.Select(i => tree[i].ObjectId).ToHashSet(StringComparer.Ordinal), plan.Request);
            GitRepositoryBlob Blob(int index) => blobs[tree[index].ObjectId];

            var entries = new RawRepositoryEntry[tree.Length];
            var links = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < tree.Length; i++)
            {
                var row = plan.Rows[i];
                var entry = tree[i];
                entries[i] = new(entry.Path, row.Body is int body ? Blob(body).Bytes : [],
                    (row.Sha1 ? "git-sha1:" : "git-sha256:") + entry.ObjectId, row.Body.HasValue);
                if (row.Target.HasValue) links.Add(entry.Path);
            }
            FileMapSymlinkPolicy.ValidateSnapshot(entries, links, tree.Select(static entry => entry.Path).ToArray());
            for (var i = 0; i < tree.Length; i++)
                if (plan.Rows[i].Digest is int digest)
                    observeContentDigest!(tree[i].Path, Blob(digest).ContentHash);

            var inventory = tree.Select((entry, i) => new RepositoryPathInventoryEntry(entry.Path, entry.Mode,
                plan.Rows[i].Target.HasValue ? "symlink" : "regular", entry.Mode,
                plan.Rows[i].Target is int target ? StrictUtf8.GetString(Blob(target).Bytes.AsSpan()) : null));
            return RawRepositorySnapshot.Create(entries, inventory.ToImmutableArray());
        }

        RawRepositorySnapshot Standalone()
        {
            var retainedPaths = tree.Where(entry => entry.Path == ToolsRelease.PinPath || readContents(entry.Path)
                || entry.Mode == "120000" || FileMapDocuments.IsPolicyPath(entry.Path))
                .Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
            var retainedObjects = tree.Where(entry => retainedPaths.Contains(entry.Path))
                .Select(static entry => entry.ObjectId).ToHashSet(StringComparer.Ordinal);
            var objects = tree.Where(entry => observeContentDigest is not null || retainedObjects.Contains(entry.ObjectId))
                .DistinctBy(static entry => entry.ObjectId, StringComparer.Ordinal).ToArray();
            var blobs = ReadBlobs(objects, retainedObjects, string.Concat(objects.Select(static entry => entry.ObjectId + "\n")));
            var entries = tree.Select(entry =>
            {
                var keep = retainedPaths.Contains(entry.Path);
                return new RawRepositoryEntry(entry.Path, keep ? blobs[entry.ObjectId].Bytes : [],
                    (entry.ObjectId.Length == 40 ? "git-sha1:" : "git-sha256:") + entry.ObjectId, keep);
            }).ToArray();
            var links = tree.Where(static entry => entry.Mode == "120000")
                .Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
            FileMapSymlinkPolicy.ValidateSnapshot(entries, links, tree.Select(static entry => entry.Path).ToArray());
            if (observeContentDigest is not null)
                foreach (var entry in tree) observeContentDigest(entry.Path, blobs[entry.ObjectId].ContentHash);
            var inventory = tree.Select(entry => new RepositoryPathInventoryEntry(entry.Path, entry.Mode,
                links.Contains(entry.Path) ? "symlink" : "regular", entry.Mode,
                links.Contains(entry.Path) ? StrictUtf8.GetString(blobs[entry.ObjectId].Bytes.AsSpan()) : null)).ToImmutableArray();
            return RawRepositorySnapshot.Create(entries, inventory);
        }
    }

    private static async Task<IReadOnlyDictionary<string, GitRepositoryBlob>> ParseBatchStream(
        IReadOnlyList<GitRepositoryTreeEntry> expected, ISet<string> retain, bool computeHashes,
        Stream output, CancellationToken cancellation)
    {
        var blobs = new Dictionary<string, GitRepositoryBlob>(StringComparer.Ordinal);
        using var buffered = new BufferedStream(output, 64 * 1024);
        var single = new byte[1];
        var buffer = new byte[64 * 1024];
        var header = new byte[257];
        foreach (var entry in expected)
        {
            var length = 0;
            while (length < header.Length)
            {
                if (await buffered.ReadAsync(single, cancellation).ConfigureAwait(false) != 1)
                    break;
                header[length++] = single[0];
                if (single[0] == (byte)'\n') break;
            }
            var keep = retain.Contains(entry.ObjectId);
            long size;
            if (IssuedGitBatch.Enabled)
            {
                size = IssuedGitBatch.Frame(header, length, 0, entry, keep, out _);
                if (size < 0) throw InvalidBatchOutput(entry.ObjectId);
            }
            else
            {
                if (length == 0 || header[length - 1] != (byte)'\n') throw InvalidBatchOutput(entry.ObjectId);
                var fields = StrictUtf8.GetString(header, 0, length - 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || fields[0] != entry.ObjectId || fields[1] != "blob"
                    || !long.TryParse(fields[2], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out size) || size != entry.Size)
                    throw InvalidBatchOutput(entry.ObjectId);
            }

            var bytes = ImmutableArray<byte>.Empty;
            byte[] contentHash = [];
            var complete = true;
            try
            {
                if (keep)
                {
                    if (!IssuedGitBatch.Enabled && size > int.MaxValue)
                        throw new InvalidOperationException($"revision file exceeds the supported body size: {entry.Path}");
                    var body = new byte[(int)size];
                    await buffered.ReadExactlyAsync(body, cancellation).ConfigureAwait(false);
                    bytes = ImmutableCollectionsMarshal.AsImmutableArray(body);
                    if (computeHashes) contentHash = SHA256.HashData(body);
                }
                else
                {
                    using var hash = computeHashes ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                    var remaining = size;
                    while (remaining > 0)
                    {
                        var count = (int)Math.Min(remaining, buffer.Length);
                        await buffered.ReadExactlyAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                        hash?.AppendData(buffer, 0, count);
                        remaining -= count;
                    }
                    if (hash is not null) contentHash = hash.GetHashAndReset();
                }
            }
            catch (EndOfStreamException) { complete = false; }
            var next = complete && await buffered.ReadAsync(single, cancellation).ConfigureAwait(false) == 1
                ? single[0] : -1;
            if (IssuedGitBatch.Enabled ? !IssuedGitBatch.Accepts(false, complete, next) : next != '\n')
                throw InvalidBatchOutput(entry.ObjectId);
            blobs.Add(entry.ObjectId, new GitRepositoryBlob(bytes, contentHash));
        }
        var trailing = await buffered.ReadAsync(single, cancellation).ConfigureAwait(false) == 0 ? -1 : single[0];
        if (IssuedGitBatch.Enabled ? !IssuedGitBatch.Accepts(true, true, trailing) : trailing != -1)
            throw new InvalidOperationException("git cat-file --batch emitted trailing data");
        return blobs;
    }

    internal static RawRepositorySnapshot ReadRevision(
        string revision,
        Func<IReadOnlyList<string>, int, ReadOnlyMemory<byte>, ProcessOutput> runGit,
        GitStreamReader<GitRepositoryTreeEntry[]> readTree,
        IReadOnlyList<string>? paths = null, string? repositoryRoot = null, bool includeInventory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(runGit);
        var all = GitRepositoryTreeStream.Read(revision, readTree);
        bool Selected(string path) => paths is null || (IssuedGitInventory.Projects
            ? IssuedGitInventory.Matches(path, paths) : paths.Any(selection => MatchesRevisionSelection(path, selection)));
        var tree = paths is null ? all : IssuedGitInventory.Projects
            ? IssuedGitInventory.Select(all, paths)
            : all.Where(entry => Selected(entry.Path) || entry.Path == ToolsRelease.PinPath).ToArray();
        if (!IssuedGitInventory.Projects && paths is not null && tree.Any(static entry => entry.Mode == "120000"))
            tree = tree.Concat(all.Where(entry => FileMapDocuments.IsPolicyPath(entry.Path)))
                .DistinctBy(static entry => entry.Path, StringComparer.Ordinal).ToArray();
        var blobs = new Dictionary<string, ImmutableArray<byte>>(StringComparer.Ordinal);
        var entries = ReadRevisionEntries(tree, runGit, blobs).ToList();
        if (paths is not null)
        {
            var retained = tree.Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal);
            var links = tree.Where(static entry => entry.Mode == "120000").Select(static entry => entry.Path)
                .ToHashSet(StringComparer.Ordinal);
            // Include complete target directories, even when the selection already
            // retained part of them. Chains are rejected by the same policy below.
            var referents = entries.Where(entry => links.Contains(entry.Path))
                .Select(static entry => FileMapSymlinkPolicy.Referent(entry.Path, entry.Bytes.AsSpan()))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var extra = IssuedGitInventory.Projects
                ? IssuedGitInventory.Expand(all, retained, referents)
                : all.Where(entry => !retained.Contains(entry.Path) && referents.Any(referent =>
                    entry.Path == referent || entry.Path.StartsWith(referent + "/", StringComparison.Ordinal))).ToArray();
            entries.AddRange(ReadRevisionEntries(extra, runGit, blobs));
            tree = [.. tree, .. extra];
        }
        FileMapSymlinkPolicy.ValidateSnapshot(entries,
            tree.Where(static entry => entry.Mode == "120000").Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal),
            all.Select(static entry => entry.Path).ToArray());
        var inventory = includeInventory ? tree.Select(entry => new RepositoryPathInventoryEntry(entry.Path, entry.Mode,
            entry.Mode == "120000" ? "symlink" : "regular", entry.Mode, entry.Mode == "120000"
                ? StrictUtf8.GetString(blobs[entry.ObjectId].AsSpan()) : null)).ToImmutableArray() : default;
        var snapshot = RawRepositorySnapshot.Create(entries, inventory);
        return repositoryRoot is null ? snapshot : ToolsRelease.AtRevision(repositoryRoot, snapshot, Selected, static _ => true);
    }

    private static RawRepositoryEntry[] ReadRevisionEntries(IReadOnlyList<GitRepositoryTreeEntry> tree,
        Func<IReadOnlyList<string>, int, ReadOnlyMemory<byte>, ProcessOutput> runGit,
        IDictionary<string, ImmutableArray<byte>> blobs)
    {
        foreach (var entry in tree)
        {
            if (!IsProtectedEntry(entry))
            {
                throw new InvalidOperationException(
                    $"protected base has non-regular entry {entry.Path} ({entry.Mode} {entry.ObjectType})");
            }
        }

        var objects = IssuedGitInventory.Projects
            ? IssuedGitInventory.Missing(tree, blobs.Keys)
            : tree.Where(entry => !blobs.ContainsKey(entry.ObjectId))
                .DistinctBy(static entry => entry.ObjectId, StringComparer.Ordinal).ToArray();
        if (objects.Length > 0)
        {
            var input = StrictUtf8.GetBytes(
                string.Concat(objects.Select(static entry => entry.ObjectId + "\n")));
            var objectResult = runGit(
                ["cat-file", "--batch"],
                BatchOutputLimit(objects),
                input);
            EnsureSuccess(objectResult);
            foreach (var (id, bytes) in ParseBatchObjects(objects, objectResult.StandardOutput)) blobs.Add(id, bytes);
        }
        return tree.Select(entry => new RawRepositoryEntry(
            entry.Path,
            blobs[entry.ObjectId],
            (entry.ObjectId.Length == 40 ? "git-sha1:" : "git-sha256:") + entry.ObjectId)).ToArray();
    }

    private static bool MatchesRevisionSelection(string path, string selection)
    {
        if (selection.StartsWith(":(glob)", StringComparison.Ordinal))
            return FileMapGlob.CreateForAdmissionPlane(selection[7..]).IsMatch(path);
        if (selection.StartsWith(":(literal)", StringComparison.Ordinal))
            selection = selection[10..];
        if (selection.EndsWith('/'))
            return path.StartsWith(selection, StringComparison.Ordinal);
        return path == selection || path.StartsWith(selection + "/", StringComparison.Ordinal);
    }

    // policy-override (#11124): bounds how many file bodies a visiting reader holds at
    // once; not derived from host capacity. Exit: a measured memory/throughput receipt.
    internal const int ProbeWindowPaths = 4096;

    // Below this a window is read inline; tiny repositories gain nothing from workers.
    internal const int ParallelProbeThreshold = 64;

    private sealed class PathProbe(string path, string fullPath)
    {
        internal string Path { get; } = path;
        internal string FullPath { get; } = fullPath;
        internal bool Included { get; set; }
        internal bool WantsContents { get; set; }
        internal bool WantsContentDigest { get; set; }
        internal ExceptionDispatchInfo? Failure { get; set; }
        internal ExceptionDispatchInfo? BodyFailure { get; private set; }
        internal string? LinkTarget { get; private set; }
        internal bool Directory { get; private set; }
        internal bool Exists { get; private set; }
        internal bool Irregular { get; private set; }
        internal bool Executable { get; private set; }
        internal ProbeKind Kind => IssuedGitInventory.Projects
            ? (ProbeKind)Decide(0, (LinkTarget is null ? 0u : 1u) | (Directory ? 2u : 0u)
                | (Exists ? 4u : 0u) | (Irregular ? 8u : 0u) | (Executable ? 16u : 0u), 5)
            : LinkTarget is not null ? ProbeKind.Link : Directory ? ProbeKind.Directory
            : !Exists ? ProbeKind.Absent : Irregular ? ProbeKind.Irregular
            : Executable ? ProbeKind.Executable : ProbeKind.Regular;
        internal byte[]? Body { get; private set; }
        internal byte[]? ContentDigest { get; private set; }

        // Same lstat-cached FileInfo sequence as the sequential reader; the body read
        // follows its own lstat so each file is observed once, in one place.
        internal void Load()
        {
            if (Failure is not null) return;
            try
            {
                var info = new FileInfo(FullPath);
                var attributes = info.Attributes;
                var present = attributes != (FileAttributes)(-1);
                if (present && (attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is { } target)
                {
                    LinkTarget = target;
                    return;
                }

                if (present && (attributes & FileAttributes.Directory) != 0)
                {
                    Directory = true;
                    return;
                }

                Exists = info.Exists;
                if (!Exists) return;
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    Irregular = true;
                    return;
                }

                Executable = !OperatingSystem.IsWindows() && (info.UnixFileMode
                    & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
                var action = IssuedGitInventory.Projects
                    ? (ReadAction)Decide(1, (Included ? 1u : 0u) | (WantsContents ? 2u : 0u)
                        | (WantsContentDigest ? 4u : 0u), 3)
                    : !Included ? ReadAction.None
                    : (WantsContents ? ReadAction.Body : ReadAction.None)
                        | (WantsContentDigest ? ReadAction.Digest : ReadAction.None);
                if (action == ReadAction.None) return;
                try
                {
                    if ((action & ReadAction.Body) != 0)
                    {
                        Body = File.ReadAllBytes(FullPath);
                        if ((action & ReadAction.Digest) != 0) ContentDigest = SHA256.HashData(Body);
                    }
                    else
                    {
                        using var stream = File.OpenRead(FullPath);
                        ContentDigest = SHA256.HashData(stream);
                    }
                }
                catch (Exception exception) { BodyFailure = ExceptionDispatchInfo.Capture(exception); }
            }
            catch (Exception exception)
            {
                Failure = ExceptionDispatchInfo.Capture(exception);
            }
        }
    }

    private static bool IsSupportedMode(string mode) => IssuedGitInventory.Projects
        ? IssuedGitInventory.Valid(mode, true, true) : mode is "100644" or "100755" or "120000";

    private static bool IsProtectedEntry(GitRepositoryTreeEntry entry) => IssuedGitInventory.Projects
        ? IssuedGitInventory.Valid(entry.Mode, entry.ObjectType == "blob", entry.Size is not null)
        : IsSupportedMode(entry.Mode) && entry.ObjectType == "blob" && entry.Size is not null;

    private static byte[] ReadLinkBytes(string root, string fullPath, string target)
    {
        // Unix link targets are arbitrary bytes. FileInfo.LinkTarget replaces invalid
        // UTF-8 before returning a string, so re-encoding it would fabricate identity.
        // Windows reparse points store UTF-16; strict encoding preserves that contract.
        if (OperatingSystem.IsWindows()) return StrictUtf8.GetBytes(target);
        var result = BoundedProcessRunner.Run("readlink", [fullPath], root,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024);
        EnsureSuccess(result);
        var output = result.StandardOutput;
        if (output.Length == 0 || output[^1] != (byte)'\n')
            throw new InvalidOperationException($"readlink emitted invalid output for {fullPath}");
        var bytes = output[..^1]; // readlink appends one LF after the native target bytes.
        try
        {
            _ = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException($"non-regular repository entry {fullPath}: symlink target must be strict UTF-8", exception);
        }
        return bytes;
    }

    private static byte[] Git(string root, params string[] arguments)
    {
        var result = GitRaw(root, arguments, MaximumGitOutputBytes, default);
        EnsureSuccess(result);
        return result.StandardOutput;
    }

    private static ProcessOutput GitRaw(
        string root,
        IReadOnlyList<string> arguments,
        int maximumOutputBytes,
        ReadOnlyMemory<byte> standardInput) =>
        BoundedProcessRunner.Run(
            "git",
            arguments,
            root,
            TimeSpan.FromSeconds(120),
            maximumOutputBytes,
            standardInput);

    private static void EnsureSuccess(ProcessOutput result)
    {
        if (result.ExitCode == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            StrictUtf8.GetString(result.StandardError).Trim() is { Length: > 0 } error
                ? error
                : "git command failed");
    }

    private static int BatchOutputLimit(IEnumerable<GitRepositoryTreeEntry> entries)
    {
        long maximum = 0;
        foreach (var entry in entries)
        {
            if (IssuedGitBatch.Enabled)
            {
                maximum = IssuedGitBatch.NextLimit((int)maximum, entry);
                if (maximum < 0)
                    throw new InvalidOperationException("revision snapshot exceeds the supported batch size");
                continue;
            }
            var size = entry.Size!.Value;
            var overhead = entry.ObjectId.Length + 64;
            if (size > int.MaxValue || maximum > int.MaxValue - size - overhead)
            {
                throw new InvalidOperationException("revision snapshot exceeds the supported batch size");
            }

            maximum += size + overhead;
        }

        return (int)maximum;
    }

    private static IReadOnlyDictionary<string, ImmutableArray<byte>> ParseBatchObjects(
        IReadOnlyList<GitRepositoryTreeEntry> expected,
        byte[] output)
    {
        var blobs = new Dictionary<string, ImmutableArray<byte>>(StringComparer.Ordinal);
        var offset = 0;
        foreach (var entry in expected)
        {
            if (IssuedGitBatch.Enabled)
            {
                var length = IssuedGitBatch.Frame(output, output.Length, offset, entry, null, out var start);
                if (length < 0) throw InvalidBatchOutput(entry.ObjectId);
                blobs.Add(entry.ObjectId, ImmutableCollectionsMarshal.AsImmutableArray(
                    output.AsSpan(start, (int)length).ToArray()));
                offset = start + (int)length + 1;
                continue;
            }
            var headerEnd = Array.IndexOf(output, (byte)'\n', offset);
            if (headerEnd < offset)
            {
                throw InvalidBatchOutput(entry.ObjectId);
            }

            var header = StrictUtf8.GetString(output.AsSpan(offset, headerEnd - offset));
            var fields = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3
                || !string.Equals(fields[0], entry.ObjectId, StringComparison.Ordinal)
                || !string.Equals(fields[1], "blob", StringComparison.Ordinal)
                || !long.TryParse(
                    fields[2],
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var size)
                || size != entry.Size
                || size > int.MaxValue)
            {
                throw InvalidBatchOutput(entry.ObjectId);
            }

            var contentStart = headerEnd + 1;
            if (size > output.Length - contentStart - 1)
            {
                throw InvalidBatchOutput(entry.ObjectId);
            }

            var contentEnd = contentStart + (int)size;
            if (output[contentEnd] != (byte)'\n')
            {
                throw InvalidBatchOutput(entry.ObjectId);
            }

            blobs.Add(
                entry.ObjectId,
                ImmutableArray.CreateRange(output.AsSpan(contentStart, (int)size).ToArray()));
            offset = contentEnd + 1;
        }

        if (IssuedGitBatch.Enabled
            ? !IssuedGitBatch.Accepts(true, true, offset == output.Length ? -1 : output[offset])
            : offset != output.Length)
        {
            throw new InvalidOperationException("git cat-file --batch emitted trailing data");
        }

        return blobs;
    }

    private static InvalidOperationException InvalidBatchOutput(string objectId) =>
        new($"git cat-file --batch emitted invalid data for object {objectId}");

    private static IEnumerable<string> ParseNulStrings(byte[] bytes) =>
        SplitNul(bytes).Select(static item => StrictUtf8.GetString(item));

    private static IEnumerable<byte[]> SplitNul(byte[] bytes)
    {
        var start = 0;
        for (var index = 0; index <= bytes.Length; index++)
        {
            if (index != bytes.Length && bytes[index] != 0)
            {
                continue;
            }

            if (index > start)
            {
                yield return bytes[start..index];
            }

            start = index + 1;
        }
    }

}

internal sealed record GitRepositoryTreeEntry(
    string Mode,
    string ObjectType,
    string ObjectId,
    string Path,
    long? Size);

internal sealed record GitRepositoryBlob(ImmutableArray<byte> Bytes, ReadOnlyMemory<byte> ContentHash);

internal delegate StreamedProcessOutput<T> GitStreamReader<T>(IReadOnlyList<string> arguments,
    int maximumErrorBytes, ReadOnlyMemory<byte> standardInput,
    Func<Stream, CancellationToken, Task<T>> readStandardOutput);
