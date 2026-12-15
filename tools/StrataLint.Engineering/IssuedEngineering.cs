using System.Runtime.InteropServices;
using System.Text.Json;

namespace StrataLint.Engineering;

internal static class IssuedEngineering
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate ulong Evaluate(uint operation, string value, int length);

    private static readonly Evaluate? Invoke = Load();

    private static Evaluate? Load()
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_ENGINEERING") != "1") return null;
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<Evaluate>(
            NativeLibrary.GetExport(library, "trureturing_engineering_v1"));
    }

    internal static bool Enabled => Invoke is not null;

    internal static bool ValidPath(string path) => Valid(0, path);
    internal static bool ValidInputs(string[] paths) => Valid(1, JsonSerializer.Serialize(paths));

    private static bool Valid(uint operation, string input) => Invoke!(operation, input, input.Length) switch
    {
        0 => true,
        1 => false,
        _ => throw new InvalidDataException("invalid engineering decision"),
    };

    // Project current and historical declarations to the same consumed fields.
    internal static void Validate(EngineeringProjectDeclaration[] rows)
    {
        var request = JsonSerializer.Serialize(rows);
        var result = Invoke!(2, request, request.Length);
        if (result == 0) return;
        var index = result >> 8;
        if (index >= (ulong)rows.Length)
            throw new InvalidDataException("invalid engineering declaration decision");
        var path = rows[index]?.Path;
        var reason = (result & 255) switch
        {
            1 => "invalid or duplicate engineering project registration",
            2 => "invalid engineering identity or role",
            3 => "invalid registered owned test identity",
            4 => "invalid registered production owner",
            5 => "invalid registered test partition",
            6 => "invalid or duplicate registered project reference",
            _ => throw new InvalidDataException("unknown engineering declaration decision"),
        };
        throw new InvalidDataException($"{reason}: {path}");
    }
}
