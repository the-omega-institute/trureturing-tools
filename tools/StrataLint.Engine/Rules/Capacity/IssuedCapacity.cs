using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static class IssuedPaths
{
    // Pin each path separately. A streamed inventory can exceed the length of a single string.
    internal static int WithPointers(IReadOnlyList<string> names, Func<nint[], int> invoke)
    {
        var pins = new GCHandle[names.Count];
        var pointers = new nint[names.Count];
        try
        {
            for (var i = 0; i < names.Count; i++)
            {
                pins[i] = GCHandle.Alloc(names[i], GCHandleType.Pinned);
                pointers[i] = pins[i].AddrOfPinnedObject();
            }
            return invoke(pointers);
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated) pin.Free();
        }
    }
}

internal static class IssuedCapacity
{
    // Only the installed sibling uses this private ABI. External evaluators
    // keep the managed projection, even when other native features are enabled.
    internal static bool Paired(string evaluator) => IssuedCoordinates.Enabled &&
        evaluator == Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CountBody(int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Receive(nint bytes, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BuildRequest(int mode, [In] int[] limits, [In] nint[] inventory,
        [In] int[] sizes, int total, int candidate, [In] nint[] entries, [In] int[] lengths,
        int count, [In] int[] kinds, CountBody countBody, Receive receive);

    private static readonly Lazy<BuildRequest> Request = new(() =>
        Marshal.GetDelegateForFunctionPointer<BuildRequest>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_capacity_request_v1")));

    internal static byte[] CurrentRequest(RepositorySnapshot current, RepositoryFile[] materials)
    {
        var names = current.Files.Keys.Select(path => path.Value).ToArray();
        return Encode(0, [RepositoryRules.ArtifactSoftLineLimit, RepositoryRules.ArtifactHardLineLimit,
            RepositoryRules.DirectoryToleranceLimit], names, names.Length,
            materials.Select(file => file.Path.Value).ToArray(), [], index => materials[index].Text);
    }

    internal static byte[] DeltaRequest(RepositorySnapshot current, RepositorySnapshot baseline, RawChangeSet changes)
    {
        var keys = current.Files.Keys.ToArray();
        var names = keys.Select(path => path.Value).ToList();
        if (keys.Length != 0) names.AddRange(baseline.Files.Keys.Select(path => path.Value));
        return Encode(1, [RepositoryRules.LibraryDocumentLineLimit, RepositoryRules.DirectoryFileLimit,
            RepositoryRules.DirectoryToleranceLimit], names, keys.Length,
            changes.Entries.Select(change => change.Path.Value).ToArray(),
            changes.Entries.Select(change => (int)change.Kind).ToArray(), index => current.Files[keys[index]].Text);
    }

    private static byte[] Encode(int mode, int[] limits, IReadOnlyList<string> inventory, int candidate,
        string[] entries, int[] kinds, Func<int, string> body)
    {
        var sizes = inventory.Select(path => path.Length).ToArray();
        var lengths = entries.Select(path => path.Length).ToArray();
        ExceptionDispatchInfo? failure = null;
        byte[]? request = null;
        var status = IssuedPaths.WithPointers(inventory, paths =>
            IssuedPaths.WithPointers(entries, rows => Request.Value(mode, limits, paths, sizes,
                sizes.Length, candidate, rows, lengths, rows.Length, kinds, Count, Copy)));
        failure?.Throw();
        return status == 0 && request is not null ? request
            : throw new InvalidDataException("invalid native capacity request");

        // Keep the text pinned only inside the existing native LF counter.
        // Propagate lazy decoding failures after the native frame returns.
        int Count(int index)
        {
            try { return Lines(body(index)); }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
                return -1;
            }
        }

        int Copy(nint bytes, int length)
        {
            if (request is not null || bytes == 0 || length <= 0) return -1;
            try
            {
                request = new byte[length];
                Marshal.Copy(bytes, request, 0, length);
                return 0;
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
                return -1;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int Fact(uint operation, string value, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int Group(uint mode, [In] nint[] paths, [In] int[] sizes,
        int total, int current, [Out] int[] output, int capacity);

    private static readonly Lazy<(Fact Scalar, Group Directories)> Library = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return (Marshal.GetDelegateForFunctionPointer<Fact>(
            NativeLibrary.GetExport(library, "trureturing_capacity_fact_v1")),
            Marshal.GetDelegateForFunctionPointer<Group>(
                NativeLibrary.GetExport(library, "trureturing_capacity_directories_v2")));
    });

    internal static int Exclusions(string path)
    {
        var mask = Library.Value.Scalar(0, path, path.Length);
        return mask is >= 0 and <= 3 ? mask : throw new InvalidDataException("invalid native capacity exclusions");
    }

    internal static int Lines(string text)
    {
        var count = Library.Value.Scalar(1, text, text.Length);
        return count > 0 ? count : throw new InvalidDataException("invalid native capacity line count");
    }

    internal sealed record DirectoryRow(string Path, int Count, bool[] Present);

    internal static IEnumerable<DirectoryRow> Directories(IEnumerable<string> paths,
        IEnumerable<string>? baseline = null, bool audit = false)
    {
        var names = paths.ToList();
        var current = names.Count;
        if (current == 0) yield break;
        if (baseline is not null) names.AddRange(baseline);
        var sizes = names.Select(path => path.Length).ToArray();
        // One three-integer header per group plus at most one flag per current path.
        var output = new int[checked(4 * current)];
        var used = IssuedPaths.WithPointers(names, pointers =>
            Library.Value.Directories(audit ? 2u : baseline is null ? 0u : 1u,
                pointers, sizes, sizes.Length, current, output, output.Length));
        if (used < 0 || used > output.Length) throw Invalid();
        var remaining = current;
        for (var i = 0; i < used;)
        {
            if (used - i < 3) throw Invalid();
            var first = output[i++];
            var end = output[i++];
            var count = output[i++];
            if (first < 0 || first >= current || end < -1 || end >= sizes[first]
                || count <= 0 || count > remaining) throw Invalid();
            remaining -= count;
            var path = end == -1 ? "." : names[first][..end];
            bool[] present = [];
            if (baseline is not null)
            {
                if (count > used - i) throw Invalid();
                present = new bool[count];
                for (var j = 0; j < count; j++)
                    present[j] = output[i++] switch { 0 => false, 1 => true, _ => throw Invalid() };
            }
            yield return new(path, count, present);
        }

        static InvalidDataException Invalid() => new("invalid native capacity directories");
    }
}
