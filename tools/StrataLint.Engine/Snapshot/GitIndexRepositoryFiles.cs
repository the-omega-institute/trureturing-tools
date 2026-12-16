using StrataLint.Runtime;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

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
