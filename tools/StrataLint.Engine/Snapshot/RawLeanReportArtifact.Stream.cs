using System.Security.Cryptography;
using System.Text.Json;

namespace StrataLint.Engine;

internal static partial class RawLeanReportArtifact
{
    internal static LeanAxiomReport ReadForPublication(Stream stream, RepositorySnapshot snapshot, out string digest)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(snapshot);
        Reading.Value?.Invoke();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var reader = new PublicationReader(stream, hash);
        var report = ReadModules(reader.Modules(), snapshot, materialPath: null, validateMaterials: false,
            scope: null, protectedRows: null, verifiedPaths: []);
        digest = "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        return report;
    }

    private sealed class PublicationReader(Stream stream, IncrementalHash hash)
    {
        private byte[] buffer = new byte[256 * 1024];
        private int offset;
        private int end;
        private bool eof;

        internal IEnumerable<JsonElement> Modules()
        {
            Require("{\"modules\": ["u8);
            if (NextByte() != ']')
            {
                while (true)
                {
                    using var module = ReadModule();
                    yield return module.RootElement;
                    if (NextByte() == ']')
                        break;
                    Require(", "u8);
                }
            }

            Require("], \"schema\": \"stratalint-raw-lean-report-v4\"}\n"u8);
            if (Ensure(1))
                throw InvalidFraming();
        }

        private JsonDocument ReadModule()
        {
            if (NextByte() != '{')
                throw InvalidFraming();
            try
            {
                while (true)
                {
                    var reader = new Utf8JsonReader(buffer.AsSpan(offset, end - offset), eof, default);
                    if (JsonDocument.TryParseValue(ref reader, out var document))
                    {
                        var length = checked((int)reader.BytesConsumed);
                        var bytes = buffer.AsMemory(offset, length);
                        try
                        {
                            _ = StrictUtf8.GetCharCount(bytes.Span);
                            RequireCanonicalBytes(document.RootElement, bytes, appendLineFeed: false);
                        }
                        catch
                        {
                            document.Dispose();
                            throw;
                        }
                        offset += length;
                        return document;
                    }

                    if (!Ensure(end - offset + 1))
                        throw InvalidFraming();
                }
            }
            catch (JsonException error)
            {
                throw new FormatException("Raw Lean report is not valid JSON.", error);
            }
        }

        private byte NextByte() => Ensure(1) ? buffer[offset] : throw InvalidFraming();

        private void Require(ReadOnlySpan<byte> expected)
        {
            if (!Ensure(expected.Length) || !buffer.AsSpan(offset, expected.Length).SequenceEqual(expected))
                throw InvalidFraming();
            offset += expected.Length;
        }

        private bool Ensure(int length)
        {
            if (end - offset >= length)
                return true;
            if (eof)
                return false;

            buffer.AsSpan(offset, end - offset).CopyTo(buffer);
            end -= offset;
            offset = 0;
            if (length > buffer.Length)
                Array.Resize(ref buffer, checked(buffer.Length * 2));

            while (end < length)
            {
                var count = stream.Read(buffer.AsSpan(end));
                if (count == 0)
                {
                    eof = true;
                    return false;
                }
                hash.AppendData(buffer.AsSpan(end, count));
                end += count;
            }
            return true;
        }

        private static FormatException InvalidFraming() =>
            new("Raw Lean report does not have canonical module array and schema framing.");
    }
}
