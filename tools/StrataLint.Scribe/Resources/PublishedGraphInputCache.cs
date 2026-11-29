using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace StrataLint.Scribe;

internal static class PublishedGraphInputCache
{
    private static readonly byte[] Producer = typeof(PublishedGraphInputCache).Module.ModuleVersionId.ToByteArray();
    private sealed record Entry(string ResourceDigest, PublishedGraphInput Input);

    internal static ImmutableArray<GraphDocumentInput> Resolve(ScribeResourcePack pack, DeclarationCatalog catalog,
        string? directory, out int parsed)
    {
        var path = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "published-graph-v1");
        var previous = Read(path);
        var current = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var byModule = pack.Manifest.Entries.ToDictionary(entry => entry.Gid.Replace('/', '.'), entry => entry.Gid, StringComparer.Ordinal);
        var documents = ImmutableArray.CreateBuilder<GraphDocumentInput>();
        parsed = 0;
        foreach (var entry in pack.Manifest.Entries)
        {
            if (!previous.TryGetValue(entry.Gid, out var cached) || cached.ResourceDigest != entry.Sha256)
            {
                cached = new Entry(entry.Sha256, ScribeResourceCodec.ReadPublishedGraphInput(pack, entry.Gid));
                parsed++;
            }
            current.Add(entry.Gid, cached);
            documents.Add(ScribeResourceCodec.ResolvePublishedGraphInput(cached.Input, entry.Gid, catalog, byModule));
        }
        if (path is not null && (parsed > 0 || current.Count != previous.Count))
        {
            Directory.CreateDirectory(directory!);
            var temp = Path.Combine(directory!, Path.GetRandomFileName());
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(current);
                using (var file = File.Create(temp))
                {
                    file.Write(Producer);
                    file.Write(SHA256.HashData(bytes));
                    file.Write(bytes);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        return documents.ToImmutable();
    }

    private static Dictionary<string, Entry> Read(string? path)
    {
        if (path is null || !File.Exists(path)) return [];
        try
        {
            var bytes = File.ReadAllBytes(path);
            var headerLength = Producer.Length + SHA256.HashSizeInBytes;
            if (bytes.Length > headerLength && bytes.AsSpan(0, Producer.Length).SequenceEqual(Producer))
            {
                var body = bytes.AsSpan(headerLength);
                if (bytes.AsSpan(Producer.Length, SHA256.HashSizeInBytes).SequenceEqual(SHA256.HashData(body)))
                    return JsonSerializer.Deserialize<Dictionary<string, Entry>>(body) ?? [];
            }
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            Console.Error.WriteLine($"Rebuilding unreadable published graph cache: {error.Message}");
        }
        return [];
    }
}
