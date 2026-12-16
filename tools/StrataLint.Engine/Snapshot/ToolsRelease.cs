using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace StrataLint.Engine;

// Repository revisions own the release pin. Historical sources always come from the
// archive authenticated by that revision; the working directory may hold another release.
internal sealed class ToolsRelease
{
    internal const string PinPath = "Meta/tools-release.json";
    internal sealed record Member(string Mode, ImmutableArray<byte> Bytes, byte[] Hash);
    internal IReadOnlyDictionary<string, Member> Files { get; }
    private ToolsRelease(Dictionary<string, Member> files) => Files = files;

    // One invocation may compare a base and a candidate repeatedly. Cache the most
    // recent pair of parsed releases, keyed by the SHA-256 of their compressed bytes.
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, ToolsRelease> Cache = new(StringComparer.Ordinal);

    internal static ToolsRelease? Current(string root)
    {
        var path = Path.Combine(root, PinPath);
        return Source(File.Exists(path), false) == 1 ? Read(root, File.ReadAllBytes(path)) : null;
    }

    internal static int Source(bool pin, bool tools) => IssuedGitInventory.Releases
        ? IssuedGitInventory.History<int>(new { op = "source", pin, tools })
        : !pin ? 0 : tools ? 2 : 1;

    internal static bool IsTool(string path) => path.StartsWith("tools/", StringComparison.Ordinal);

    internal static string ReadDigest(ReadOnlyMemory<byte> pin)
    {
        using var document = JsonDocument.Parse(pin);
        var digest = document.RootElement.GetProperty("sha256").GetString();
        if (IssuedGitInventory.Releases
            ? !IssuedGitInventory.History<bool>(new { op = "hex", text = digest, digest = true })
            : digest is not { Length: 64 } || digest.Any(ch => !char.IsAsciiHexDigitLower(ch)))
            throw new InvalidDataException($"invalid SHA-256 in {PinPath}");
        return digest!;
    }

    private static ToolsRelease Read(string root, ReadOnlyMemory<byte> pin)
    {
        var digest = ReadDigest(pin);
        var path = Path.Combine(root, "build", "tools-releases", digest + ".tar.gz");
        // Authenticate the archive in this checkout on every read, including cache hits.
        using var archive = File.OpenRead(path);
        var actual = Convert.ToHexStringLower(SHA256.HashData(archive));
        if (IssuedGitInventory.Releases
            ? !IssuedGitInventory.History<bool>(new { op = "archive", expected = digest, actual })
            : actual != digest)
            throw new InvalidDataException($"tools release digest mismatch: {path}");

        lock (CacheLock)
        {
            if (Cache.TryGetValue(digest, out var cached)) return cached;
            archive.Position = 0;
            using var gzip = new GZipStream(archive, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            var files = new Dictionary<string, Member>(StringComparer.Ordinal);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType == TarEntryType.Directory) continue;
                var regular = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
                var executable = (entry.Mode & UnixFileMode.UserExecute) != 0;
                var mode = IssuedGitInventory.Releases
                    ? IssuedGitInventory.History<int>(new { op = "member", path = entry.Name, regular, executable })
                    : !regular || !IsTool(entry.Name) || !RepoPath.TryCreate(entry.Name, out _) ? 0 : executable ? 2 : 1;
                if (mode is not (1 or 2)) throw new InvalidDataException($"invalid tools release member: {entry.Name}");
                var bytes = new byte[checked((int)entry.Length)];
                entry.DataStream?.ReadExactly(bytes);
                files.Add(entry.Name, new(mode == 2 ? "100755" : "100644",
                    ImmutableCollectionsMarshal.AsImmutableArray(bytes), SHA256.HashData(bytes)));
            }
            if (files.Count == 0) throw new InvalidDataException("empty tools release");
            if (Cache.Count >= 2) Cache.Remove(Cache.Keys.First());
            return Cache[digest] = new ToolsRelease(files);
        }
    }

    internal static IEnumerable<(string Path, RawChangeKind Kind)> Changes(string root, string revision)
    {
        if (IssuedGitInventory.Releases
            ? !IssuedGitInventory.History<bool>(new { op = "hex", text = revision, digest = false })
            : revision.Length != 40 || !revision.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("a tools release change requires the full base commit SHA");
        var previous = GitRepositorySnapshotReader.ReadRevision(root, revision, ["tools"], includeInventory: true);
        var current = GitRepositorySnapshotReader.ReadCurrent(root, pathspecs: ["tools"]);
        return Changes(previous, current);
    }

    internal static IEnumerable<(string Path, RawChangeKind Kind)> Changes(
        RawRepositorySnapshot previous, RawRepositorySnapshot current)
    {
        const string prefix = "tools/";
        var oldFiles = previous.Entries.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var newFiles = current.Entries.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var oldModes = previous.PathInventory.ToDictionary(entry => entry.Path, entry => entry.EffectiveMode, StringComparer.Ordinal);
        var newModes = current.PathInventory.ToDictionary(entry => entry.Path, entry => entry.EffectiveMode, StringComparer.Ordinal);
        foreach (var path in oldFiles.Keys.Union(newFiles.Keys, StringComparer.Ordinal))
        {
            var before = oldFiles.TryGetValue(path, out var oldFile);
            var after = newFiles.TryGetValue(path, out var newFile);
            if (IssuedGitInventory.Releases)
            {
                var mode = before && after && oldModes[path] == newModes[path];
                var body = mode && oldFile!.Bytes.AsSpan().SequenceEqual(newFile!.Bytes.AsSpan());
                var kind = IssuedGitInventory.History<RawChangeKind?>(new { op = "change", before, after, mode, body });
                if (kind is { } changed) yield return (path, changed);
            }
            else if (!before)
                yield return (path, RawChangeKind.Added);
            else if (!after)
                yield return (path, RawChangeKind.Deleted);
            else if (oldModes[path] != newModes[path] || !oldFile!.Bytes.AsSpan().SequenceEqual(newFile!.Bytes.AsSpan()))
                yield return (path, RawChangeKind.Modified);
        }
    }

    internal static RawRepositorySnapshot AtRevision(string root, RawRepositorySnapshot snapshot,
        Func<string, bool> select, Func<string, bool> readContents,
        Action<string, ReadOnlyMemory<byte>>? observeContentDigest = null)
    {
        var pin = snapshot.Entries.FirstOrDefault(entry => entry.Path == PinPath);
        var source = Source(pin is not null, pin is not null && snapshot.Entries.Any(entry => IsTool(entry.Path)));
        if (source == 0) return snapshot;
        if (source != 1)
            throw new InvalidDataException("revision contains both tracked tools and a tools release pin");
        var release = Read(root, pin!.Bytes.AsMemory());
        var entries = snapshot.Entries.Where(entry => entry.Path != PinPath || select(entry.Path))
            .Select(entry => entry.Path == PinPath && !readContents(PinPath)
                ? entry with { Bytes = [], ContentWasRead = false } : entry).ToList();
        var inventory = snapshot.PathInventory.IsDefault ? null : snapshot.PathInventory
            .Where(entry => entry.Path != PinPath || select(entry.Path)).ToList();
        foreach (var (path, file) in release.Files.Where(pair => select(pair.Key)))
        {
            var read = readContents(path);
            entries.Add(new(path, read ? file.Bytes : [], ContentWasRead: read));
            inventory?.Add(new(path, null, "regular", file.Mode, null));
            observeContentDigest?.Invoke(path, file.Hash);
        }
        return RawRepositorySnapshot.Create(entries.OrderBy(entry => entry.Path, StringComparer.Ordinal),
            inventory is null ? default : [.. inventory.OrderBy(entry => entry.Path, StringComparer.Ordinal)]);
    }
}
