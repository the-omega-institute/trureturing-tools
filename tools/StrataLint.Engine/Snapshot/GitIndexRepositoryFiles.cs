using StrataLint.Runtime;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace StrataLint.Engine;

internal static class GitIndexRepositoryFiles
{
    private const int MaximumDiagnosticBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static IReadOnlyList<(string RelativePath, string FullPath)> Enumerate(
        string repositoryRoot) => EnumerateTracked(repositoryRoot)
        .Select(entry => (
            RelativePath: entry.RelativePath,
            FullPath: Path.Combine(
                repositoryRoot,
                entry.RelativePath.Replace('/', Path.DirectorySeparatorChar))))
        .Where(static file => File.Exists(file.FullPath))
        .ToArray();

    internal static IReadOnlyList<(string RelativePath, string Mode)> EnumerateTracked(
        string repositoryRoot) => Read(repositoryRoot)
        .Select(static pair => (RelativePath: pair.Key, Mode: pair.Value.Mode))
        .Concat(ToolsRelease.Current(repositoryRoot)?.Files.Select(static pair => (RelativePath: pair.Key, Mode: pair.Value.Mode)) ?? [])
        .OrderBy(static pair => pair.RelativePath, StringComparer.Ordinal)
        .ToArray();

    internal static Dictionary<string, GitIndexEntry> Read(string repositoryRoot,
        IReadOnlyList<string>? pathspecs = null) => Read(pathspecs ?? [],
        (arguments, maximumErrorBytes, input, readOutput) => BoundedProcessRunner.RunStreaming(
            "git", arguments, repositoryRoot, TimeSpan.FromSeconds(120), maximumErrorBytes,
            readOutput, input));

    internal static Dictionary<string, GitIndexEntry> Read(IReadOnlyList<string> pathspecs,
        GitStreamReader<Dictionary<string, GitIndexEntry>> runGit)
    {
        // Stream the complete inventory; only stderr retains the process output bound.
        var result = runGit(["ls-files", "--stage", "-z", .. pathspecs],
            MaximumDiagnosticBytes, default, Parse);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                StrictUtf8.GetString(result.StandardError).Trim() is { Length: > 0 } error
                    ? error
                    : "git ls-files --stage failed");
        }

        return result.StandardOutput;
    }

    internal static async Task<Dictionary<string, GitIndexEntry>> Parse(Stream output,
        CancellationToken cancellation)
    {
        var paths = new Dictionary<string, GitIndexEntry>(StringComparer.Ordinal);
        if (IssuedGitRecords.Enabled)
        {
            await IssuedGitRecords.ReadAsync(output, cancellation, tree: false, (mode, _, oid, path, _) =>
            {
                if (!paths.TryAdd(path, new GitIndexEntry(mode, oid)))
                    throw new InvalidOperationException($"unmerged or duplicate repository entry: {path}");
            }).ConfigureAwait(false);
            return paths;
        }
        var record = new ArrayBufferWriter<byte>();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await output.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
        {
            var start = 0;
            for (var index = 0; index < count; index++)
            {
                if (buffer[index] != 0) continue;
                record.Write(buffer.AsSpan(start, index - start));
                AddEntry(paths, record.WrittenSpan);
                record.Clear();
                start = index + 1;
            }
            record.Write(buffer.AsSpan(start, count - start));
        }
        if (record.WrittenCount != 0)
            throw new InvalidOperationException("git index emitted an unterminated entry");
        return paths;
    }

    private static void AddEntry(Dictionary<string, GitIndexEntry> paths, ReadOnlySpan<byte> entry)
    {
        var tab = entry.IndexOf((byte)'\t');
        if (tab <= 0)
            throw new InvalidOperationException("git index emitted invalid metadata");
        var metadata = StrictUtf8.GetString(entry[..tab]).Split(' ');
        var path = StrictUtf8.GetString(entry[(tab + 1)..]);
        if (metadata.Length != 3 || metadata[2] != "0"
            || !paths.TryAdd(path, new GitIndexEntry(metadata[0], metadata[1])))
            throw new InvalidOperationException($"unmerged or duplicate repository entry: {path}");
    }
}

internal sealed record GitIndexEntry(string Mode, string ObjectId);

internal static class IssuedGitInventory
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Evaluate(int operation, byte[] data, int length, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Release(IntPtr result, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int EntryMode(string mode, int length, int blob, int sized);

    private static readonly Evaluate? Invoke;
    private static readonly Release? Free;
    private static readonly EntryMode? Mode;
    internal static bool Enabled => Invoke is not null;
    internal static bool Projects => Mode is not null;
    internal static bool Releases { get; } =
        Environment.GetEnvironmentVariable("TRURETURING_NATIVE_GIT_RELEASE") == "1";

    static IssuedGitInventory()
    {
        if (!Releases && Environment.GetEnvironmentVariable("TRURETURING_NATIVE_GIT_INVENTORY") != "1") return;
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        Invoke = Marshal.GetDelegateForFunctionPointer<Evaluate>(
            NativeLibrary.GetExport(library, "trureturing_git_inventory_v1"));
        Free = Marshal.GetDelegateForFunctionPointer<Release>(
            NativeLibrary.GetExport(library, "trureturing_git_inventory_free_v1"));
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_GIT_PROJECTION") == "1")
            Mode = Marshal.GetDelegateForFunctionPointer<EntryMode>(
                NativeLibrary.GetExport(library, "trureturing_git_projection_mode_v1"));
    }

    private static T Read<T>(int operation, byte[] input)
    {
        var length = Invoke!(operation, input, input.Length, out var pointer);
        if (length == -2) throw new DecoderFallbackException("git inventory contains invalid UTF-8");
        if (length == -3) throw new InvalidDataException("candidate contains both tracked tools and a tools release pin");
        if (length == -4) throw new IOException("cannot read untracked Git scope");
        if (length == -5) throw new InvalidOperationException("git diff emitted invalid name-status metadata");
        if (length <= 0 || pointer == IntPtr.Zero) throw new InvalidDataException("invalid native Git inventory");
        try
        {
            var output = new byte[length];
            Marshal.Copy(pointer, output, 0, length);
            return JsonSerializer.Deserialize<T>(output)!;
        }
        finally { Free!(pointer, length); }
    }

    internal static Dictionary<string, RawChangeKind> Status(byte[] data) =>
        Read<Dictionary<string, RawChangeKind>>(8, data);

    internal static T History<T>(object facts) => Read<T>(9, JsonSerializer.SerializeToUtf8Bytes(facts));

    internal static T Topology<T>(object facts) => Read<T>(10, JsonSerializer.SerializeToUtf8Bytes(facts));

    internal static string[][] Scopes(string? root, IReadOnlyList<string>? paths) =>
        Read<string[][]>(0, JsonSerializer.SerializeToUtf8Bytes(new { root, paths }));

    internal static string[] Untracked(byte[] bytes) => Read<string[]>(1, bytes);

    internal static void RequireStableModes(Dictionary<string, GitIndexEntry> tracked,
        Dictionary<string, GitIndexEntry> additional)
    {
        var modes = additional.Select(pair => new[] { tracked.GetValueOrDefault(pair.Key)?.Mode, pair.Value.Mode });
        if (Read<int?>(2, JsonSerializer.SerializeToUtf8Bytes(modes)) is int index)
            throw new InvalidOperationException($"git index mode changed during enumeration: {additional.Keys.ElementAt(index)}");
    }

    internal static string[] Merge(ICollection<string> indexed, string[] release, List<string> untracked)
    {
        string[] paths = [.. indexed, .. release, .. untracked];
        var ordinals = Read<int[]>(3, JsonSerializer.SerializeToUtf8Bytes(new
        {
            paths, tracked = indexed.Count, pinned = release.Length,
        }));
        return ordinals.Select(index => paths[index]).ToArray();
    }

    internal static bool Valid(string mode, bool blob, bool sized) =>
        Mode!(mode, mode.Length, blob ? 1 : 0, sized ? 1 : 0) == 1;

    // All references are indices into the same ordered tree. No managed
    // object, callback or content buffer crosses the native boundary.
    internal readonly record struct Delivery(int? Body, bool Sha1, int? Digest, int? Target);
    internal sealed record Projection(int[] Objects, int[] Retain, string Request, Delivery[] Rows);

    internal static Projection Project(GitRepositoryTreeEntry[] tree, Func<string, bool> readContents, bool hashing)
    {
        var rows = tree.Select(entry => new
        {
            path = entry.Path,
            oid = entry.ObjectId,
            requested = entry.Path != ToolsRelease.PinPath && readContents(entry.Path),
            link = entry.Mode == "120000",
        });
        var plan = Read<Projection>(11, JsonSerializer.SerializeToUtf8Bytes(new { rows, hashing }));
        if (plan is not { Objects: not null, Retain: not null, Request: not null, Rows: not null }
            || plan.Rows.Length != tree.Length || (plan.Objects.Length == 0) != (plan.Request.Length == 0))
            throw new InvalidDataException("invalid native Git projection");

        var request = plan.Request.AsSpan();
        var previous = -1;
        var retained = 0;
        foreach (var index in plan.Objects)
        {
            if ((uint)index >= (uint)tree.Length || index <= previous)
                throw new InvalidDataException("invalid native Git object order");
            var oid = tree[index].ObjectId;
            if (request.Length <= oid.Length || request[oid.Length] != '\n'
                || !request.StartsWith(oid, StringComparison.Ordinal))
                throw new InvalidDataException("invalid native Git projection request");
            request = request[(oid.Length + 1)..];
            if (retained < plan.Retain.Length && plan.Retain[retained] == index) retained++;
            previous = index;
        }
        if (!request.IsEmpty || retained != plan.Retain.Length)
            throw new InvalidDataException("invalid native Git projection");
        for (var i = 0; i < tree.Length; i++)
        {
            var row = plan.Rows[i];
            bool Matches(int? index) => index is null || (uint)index.Value <= (uint)i
                && tree[index.Value].ObjectId == tree[i].ObjectId;
            if (!Matches(row.Body) || !Matches(row.Digest) || !Matches(row.Target)
                || row.Digest.HasValue != hashing || row.Target.HasValue != (tree[i].Mode == "120000"))
                throw new InvalidDataException("invalid native Git projection row");
        }
        return plan;
    }

    private static int[] Selection(IEnumerable<string> paths, IReadOnlyList<string> specs, IEnumerable<int>? links)
    {
        var indices = Read<int[]>(5, JsonSerializer.SerializeToUtf8Bytes(new { paths, specs, links }));
        if (indices is [< 0]) throw new FileMapPatternException(specs[-1 - indices[0]][7..]);
        return indices;
    }

    internal static GitRepositoryTreeEntry[] Select(GitRepositoryTreeEntry[] tree, IReadOnlyList<string> specs)
    {
        var links = Enumerable.Range(0, tree.Length).Where(i => tree[i].Mode == "120000");
        return Selection(tree.Select(entry => entry.Path), specs, links).Select(i => tree[i]).ToArray();
    }

    internal static bool Matches(string path, IReadOnlyList<string> specs) =>
        Selection([path], specs, null).Length != 0;

    internal static GitRepositoryTreeEntry[] Expand(GitRepositoryTreeEntry[] tree, HashSet<string> retained,
        string[] targets)
    {
        if (targets.Length == 0) return [];
        var paths = tree.Select(entry => entry.Path);
        return Read<int[]>(6, JsonSerializer.SerializeToUtf8Bytes(new { paths, retained, targets }))
            .Select(i => tree[i]).ToArray();
    }

    internal static GitRepositoryTreeEntry[] Missing(IReadOnlyList<GitRepositoryTreeEntry> tree,
        ICollection<string> loaded)
    {
        var ids = tree.Select(entry => entry.ObjectId);
        return Read<int[]>(7, JsonSerializer.SerializeToUtf8Bytes(new { ids, loaded }))
            .Select(i => tree[i]).ToArray();
    }
}

internal static class IssuedGitRecords
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Record
    {
        internal int Mode, ModeLength, Kind, KindLength, Oid, OidLength, Path, PathLength;
        internal long Size;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ParseRecord(int tree, byte[] data, int length, int start, int scanned, out Record row);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ParseRecord? Parse = Load();
    internal static bool Enabled => Parse is not null;

    private static ParseRecord? Load()
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_GIT_RECORDS") != "1") return null;
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<ParseRecord>(
            NativeLibrary.GetExport(library, "trureturing_git_record_v1"));
    }

    internal static async Task ReadAsync(Stream output, CancellationToken cancellation, bool tree,
        Action<string, string, string, string, long?> accept)
    {
        var source = tree ? "tree" : "index";
        var buffer = new byte[64 * 1024];
        var pending = 0;
        while (true)
        {
            if (pending == buffer.Length)
                Array.Resize(ref buffer, checked(buffer.Length * 2));
            var read = await output.ReadAsync(buffer.AsMemory(pending), cancellation).ConfigureAwait(false);
            if (read == 0) break;

            var filled = pending + read;
            var start = 0;
            while (start < filled)
            {
                var count = Parse!(tree ? 1 : 0, buffer, filled, start, start == 0 ? pending : 0, out var row);
                if (count == 0) break;
                if (count == -1) throw new InvalidOperationException($"git {source} emitted invalid metadata");
                if (count == -2) throw new DecoderFallbackException($"git {source} emitted invalid UTF-8");
                if (count < -3 || count > filled - start)
                    throw new InvalidDataException("invalid native Git record result");
                var path = StrictUtf8.GetString(buffer, start + row.Path, row.PathLength);
                if (count == -3)
                    throw new InvalidOperationException(tree ? $"git tree emitted invalid entry: {path}"
                        : $"unmerged or duplicate repository entry: {path}");
                accept(StrictUtf8.GetString(buffer, start + row.Mode, row.ModeLength),
                    StrictUtf8.GetString(buffer, start + row.Kind, row.KindLength),
                    StrictUtf8.GetString(buffer, start + row.Oid, row.OidLength),
                    path, row.Size == -1 ? null : row.Size);
                start += count;
            }
            // Only the unfinished row survives a read. Its prefix was already scanned for NUL.
            pending = filled - start;
            if (pending > 0 && start > 0) Buffer.BlockCopy(buffer, start, buffer, 0, pending);
        }
        if (pending != 0)
            throw new InvalidOperationException($"git {source} emitted an unterminated entry");
    }
}
