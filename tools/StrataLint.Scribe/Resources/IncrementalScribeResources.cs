using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace StrataLint.Scribe;

internal static class IncrementalScribeResources
{
    private sealed record Inputs(string Environment, string Pack, Dictionary<string, string> Scripts);

    internal static ScribeResourceScriptPackResult Write(
        string root, string output, ImmutableArray<string> paths,
        string cacheDirectory, string environment, string receipt)
    {
        // The compiled host includes the effective MSBuild script constants and allowlist implementation.
        environment = $"{environment}/{typeof(ScribeResourceScriptPacker).Assembly.ManifestModule.ModuleVersionId}/{Environment.Version}";
        var scripts = new Dictionary<string, string>(paths.Length, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            using var source = File.OpenRead(Path.Combine(root, path));
            scripts.Add(path, Convert.ToHexStringLower(SHA256.HashData(source)));
        }

        Directory.CreateDirectory(cacheDirectory);
        var packPath = Path.Combine(cacheDirectory, "pack.zip");
        var inputsPath = Path.Combine(cacheDirectory, "inputs.json");
        var (previous, inputs) = ReadPrevious(packPath, inputsPath, environment);
        var changed = paths.Where(path => inputs is null
            || !inputs.Scripts.TryGetValue(path, out var hash) || hash != scripts[path]).ToImmutableArray();

        var counts = $"Scribe resources reused={paths.Length - changed.Length} built={changed.Length}\n";
        if (previous is not null && changed.IsEmpty && inputs!.Scripts.Count == paths.Length)
        {
            File.Copy(packPath, output, overwrite: true);
            File.WriteAllText(receipt, counts);
            return new ScribeResourceScriptPackResult(previous.Manifest, []);
        }

        ScribeResourcePackManifest Merge(IEnumerable<DocumentDefinition> definitions)
        {
            var updated = definitions.ToDictionary(definition => definition.Document.Header.Gid.Value, StringComparer.Ordinal);
            return ScribeResourcePack.WriteEntries(output, paths.Select(path => path["Blueprint/".Length..^".scribe.cs".Length]),
                gid => gid, gid => updated.TryGetValue(gid, out var definition)
                    ? ScribeResourceCodec.Encode(definition)
                    : previous!.EncodedBytes(gid));
        }
        var result = changed.IsEmpty
            ? new ScribeResourceScriptPackResult(Merge([]), [])
            : ScribeResourceScriptPacker.Execute(root, changed, Merge);
        if (result.Manifest is null) return result;

        var next = new Inputs(environment, result.Manifest.TotalSha256, scripts);
        var temp = Path.Combine(cacheDirectory, Path.GetRandomFileName());
        try
        {
            File.Copy(output, temp);
            File.Move(temp, packPath, overwrite: true);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temp, inputsPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
        File.WriteAllText(receipt, counts);
        return result;
    }

    private static (ScribeResourcePack?, Inputs?) ReadPrevious(string pack, string inputs, string environment)
    {
        if (!File.Exists(inputs) || !File.Exists(pack)) return (null, null);
        try
        {
            var value = JsonSerializer.Deserialize<Inputs>(File.ReadAllBytes(inputs));
            if (value?.Environment != environment || value.Scripts is null) return (null, null);
            var previous = ScribeResourcePack.Open(pack);
            if (previous.Manifest.TotalSha256 != value.Pack || previous.Manifest.EntryCount != value.Scripts.Count
                || previous.Manifest.Entries.Any(entry => !value.Scripts.ContainsKey("Blueprint/" + entry.Gid + ".scribe.cs")))
                return (null, null);
            return (previous, value);
        }
        catch (Exception error) when (error is JsonException or ScribeResourcePackException or IOException)
        {
            Console.Error.WriteLine($"Rebuilding unreadable Scribe cache: {error.Message}");
            return (null, null);
        }
    }
}
