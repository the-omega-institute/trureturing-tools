using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static class IssuedGitBatch
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate long Decode(byte[] bytes, int length, int start, string oid, int units,
        long size, int mode, out int body);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Limit(int used, long size, int units);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Boundary(int terminal, int complete, int next);

    private static readonly Decode? Parse;
    private static readonly Limit? Accumulate;
    private static readonly Boundary? Check;
    internal static bool Enabled => Parse is not null;

    static IssuedGitBatch()
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_GIT_BATCH") != "1") return;
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        Parse = Marshal.GetDelegateForFunctionPointer<Decode>(
            NativeLibrary.GetExport(library, "trureturing_git_batch_v1"));
        Accumulate = Marshal.GetDelegateForFunctionPointer<Limit>(
            NativeLibrary.GetExport(library, "trureturing_git_batch_limit_v1"));
        Check = Marshal.GetDelegateForFunctionPointer<Boundary>(
            NativeLibrary.GetExport(library, "trureturing_git_batch_boundary_v1"));
    }

    internal static int NextLimit(int used, GitRepositoryTreeEntry entry) =>
        Accumulate!(used, entry.Size!.Value, entry.ObjectId.Length);

    internal static long Frame(byte[] data, int length, int start, GitRepositoryTreeEntry entry,
        bool? retained, out int body)
    {
        var size = Parse!(data, length, start, entry.ObjectId, entry.ObjectId.Length,
            entry.Size!.Value, retained is null ? 0 : retained.Value ? 1 : 2, out body);
        if (size == -2) throw new DecoderFallbackException("invalid UTF-8 in Git batch header");
        if (size == -3)
            throw new InvalidOperationException($"revision file exceeds the supported body size: {entry.Path}");
        return size;
    }

    internal static bool Accepts(bool terminal, bool complete, int next) =>
        Check!(terminal ? 1 : 0, complete ? 1 : 0, next) == 1;
}

internal static class GitRepositoryTreeStream
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static GitRepositoryTreeEntry[] Read(string revision,
        GitStreamReader<GitRepositoryTreeEntry[]> runGit)
    {
        ArgumentNullException.ThrowIfNull(runGit);
        // Bound diagnostics independently of the complete repository inventory.
        var result = runGit(["ls-tree", "-r", "-l", "-z", revision], 64 * 1024 * 1024,
            default, Parse);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(StrictUtf8.GetString(result.StandardError).Trim() is { Length: > 0 } error
                ? error : "git command failed");
        return result.StandardOutput;
    }

    internal static async Task<GitRepositoryTreeEntry[]> Parse(Stream output, CancellationToken cancellation)
    {
        var entries = new List<GitRepositoryTreeEntry>();
        if (IssuedGitRecords.Enabled)
        {
            await IssuedGitRecords.ReadAsync(output, cancellation, tree: true, (mode, kind, oid, path, size) =>
                entries.Add(new GitRepositoryTreeEntry(mode, kind, oid, path, size))).ConfigureAwait(false);
            return entries.ToArray();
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
                entries.Add(ParseEntry(record.WrittenSpan));
                record.Clear();
                start = index + 1;
            }
            record.Write(buffer.AsSpan(start, count - start));
        }
        if (record.WrittenCount != 0)
            throw new InvalidOperationException("git tree emitted an unterminated entry");
        return entries.ToArray();
    }

    private static GitRepositoryTreeEntry ParseEntry(ReadOnlySpan<byte> entry)
    {
        var tab = entry.IndexOf((byte)'\t');
        if (tab <= 0) throw new InvalidOperationException("git tree emitted invalid metadata");
        var metadata = StrictUtf8.GetString(entry[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var path = StrictUtf8.GetString(entry[(tab + 1)..]);
        if (metadata.Length is not (3 or 4) || !RepoPath.TryCreate(path, out _))
            throw new InvalidOperationException($"git tree emitted invalid entry: {path}");
        long? size = null;
        if (metadata.Length == 4 && metadata[3] != "-")
        {
            if (!long.TryParse(metadata[3], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedSize))
                throw new InvalidOperationException($"git tree emitted invalid entry: {path}");
            size = parsedSize;
        }
        return new GitRepositoryTreeEntry(metadata[0], metadata[1], metadata[2], path, size);
    }
}
