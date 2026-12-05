using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace StrataLint.Engine;

internal sealed record FileMapDocument(string Path, ImmutableArray<byte> Bytes, TomlTable Table);

// Includes are explicit sibling files, never filesystem discovery. Callers supply bytes
// from the same working tree or immutable snapshot as the root manifest.
internal static class FileMapDocuments
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex FragmentName = new(
        @"\AFILEMAP(?:\.[a-z][a-z0-9]*)+\.toml\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IsPolicyPath(string path) =>
        path == AdmissionPlanePolicy.FileMapPath
        || path.StartsWith("Meta/", StringComparison.Ordinal) && FragmentName.IsMatch(path[5..]);

    internal static ImmutableArray<FileMapDocument> Resolve(
        ReadOnlySpan<byte> bytes,
        string location,
        Func<string, byte[]>? readInclude = null)
    {
        var root = Decode(bytes, location);
        var documents = ImmutableArray.CreateBuilder<FileMapDocument>();
        documents.Add(root);
        if (!root.Table.TryGetValue("schema_version", out var version) || version is not (2L or 3L or 4L or 5L or 6L))
            throw new FileMapParseException(location, "root schema_version must be 2, 3, 4, 5 or 6");
        if (!root.Table.TryGetValue("include", out var rawInclude)) return documents.ToImmutable();
        if (rawInclude is not TomlArray includes || includes.Count == 0
            || includes.Any(item => item is not string name || !FragmentName.IsMatch(name)))
            throw new FileMapParseException(location,
                "include must be a nonempty array of FILEMAP.<scope>.toml names; scope segments use lowercase letters and digits, separated by dots");

        var names = includes.Cast<string>().ToArray();
        if (!names.SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new FileMapParseException(location, "include names must be unique and ordinally sorted");
        if (readInclude is null)
            throw new FileMapParseException(location, "include requires a reader for the same repository snapshot");

        foreach (var name in names)
        {
            var path = "Meta/" + name;
            byte[] includedBytes;
            try
            {
                includedBytes = readInclude(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or KeyNotFoundException)
            {
                throw new FileMapParseException(path, "included file is unavailable in this snapshot", exception);
            }

            RequireCanonicalBytes(includedBytes, path);
            var document = Decode(includedBytes, path);
            if (document.Table.Keys.Order(StringComparer.Ordinal).SequenceEqual(["files", "schema_version"])
                && document.Table["schema_version"] is long fragmentVersion
                && fragmentVersion == (long)version)
            {
                _ = FileMapTomlTables.Parse(document.Table["files"], path, allowEmpty: false);
                documents.Add(document);
            }
            else
                throw new FileMapParseException(path,
                    $"included files require exactly schema_version = {version} and nonempty files tables; nested include, resources, and residence_policy are not allowed");
        }

        return documents.ToImmutable();
    }

    internal static void RequireCanonicalBytes(ReadOnlySpan<byte> bytes, string location)
    {
        if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            throw new FileMapParseException(location, "bytes contain a UTF-8 BOM");
        if (bytes.IsEmpty || bytes[^1] != (byte)'\n' || bytes.Contains((byte)'\r'))
            throw new FileMapParseException(location, "bytes must be strict UTF-8 without BOM/CR and end in LF");
    }

    internal static bool RemovesOnlyRegistration(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, string path)
    {
        try
        {
            var text = StrictUtf8.GetString(previous);
            var syntax = SyntaxParser.ParseStrict(text, validate: true);
            var files = syntax.KeyValues.FirstOrDefault(pair => pair.Key?.ToString().Trim() == "files")?.Value
                as Tomlyn.Syntax.ArraySyntax;
            var table = TomlSerializer.Deserialize<TomlTable>(text);
            if (files is null || table?["files"] is not TomlArray rows || rows.Count != files.Items.ChildrenCount)
                return false;
            var match = -1;
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index] is not TomlTable row || !row.TryGetValue("pattern", out var pattern)
                    || pattern is not string literal || literal != path) continue;
                if (match >= 0) return false;
                match = index;
            }
            if (match < 0) return false;
            var item = files.Items.GetChild(match);
            var start = item.Span.Offset;
            while (start > 0 && text[start - 1] is ' ' or '\t') start--;
            var end = item.Span.Offset + item.Span.Length;
            while (end < text.Length && text[end] is ' ' or '\t') end++;
            // Remove the actual array member on its own line. Comments, include directives,
            // surrounding formatting, and every other registration retain their exact bytes.
            return (start == 0 || text[start - 1] == '\n') && end < text.Length && text[end] == '\n'
                && text.Remove(start, end - start + 1) == StrictUtf8.GetString(current);
        }
        catch (Exception error) when (error is TomlException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static FileMapDocument Decode(ReadOnlySpan<byte> bytes, string location)
    {
        try
        {
            var text = StrictUtf8.GetString(bytes);
            _ = Tomlyn.Parsing.SyntaxParser.ParseStrict(text, sourceName: location, validate: true);
            var table = TomlSerializer.Deserialize<TomlTable>(text)
                ?? throw new FileMapParseException(location, "TOML decoded to null");
            return new(location, ImmutableArray.Create(bytes.ToArray()), table);
        }
        catch (DecoderFallbackException exception)
        {
            throw new FileMapParseException(location, "bytes are not strict UTF-8", exception);
        }
        catch (TomlException exception)
        {
            throw new FileMapParseException(location, $"invalid TOML: {exception.Message}", exception);
        }
    }
}
