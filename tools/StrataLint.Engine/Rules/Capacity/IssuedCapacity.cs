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
