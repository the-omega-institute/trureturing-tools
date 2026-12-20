using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Trureturing.Truth;

public static class TruthExportJsonWriter
{
    public static ImmutableArray<byte> Write(TruthExportModel model)
    {
        TruthExportValidation.RequireValidModel(model);
        return StructuredCanonicalWriter.WriteJson(Projection(model));
    }

    internal static JsonElement Projection(TruthExportModel model) =>
        JsonSerializer.SerializeToElement(new
        {
            schema = model.Schema,
            schema_version = model.SchemaVersion,
            dialect = model.Dialect,
            source_commit = model.SourceCommit,
            source_tree = model.SourceTree,
            producer = model.Producer,
            nodes = model.Nodes.Select(static node => new
            {
                repo_path = node.RepoPath,
                freeze_status = node.FreezeStatus,
                frozen_node_id = node.FrozenNodeId,
                node_axiom_closure = node.NodeAxiomClosure,
                declarations = node.Declarations,
                prerequisite_frozen_node_ids = node.PrerequisiteFrozenNodeIds,
            }),
        });
}

/// <summary>
/// Fail-closed V2 reader for the release artifact <c>truth-export.v1.json</c>. It enforces the exact field set, the schema /
/// version / dialect / producer identity, source and content-address syntax, strict ascending order,
/// globally unique node identities, and a closed acyclic prerequisite graph. It ends by re-serialising
/// the parsed model and requiring the bytes to match the input exactly, so only canonical bytes are accepted.
/// </summary>
public static class TruthExportJsonReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static TruthExportModel Read(ReadOnlySpan<byte> bytes)
        => ReadOwned(bytes.ToArray());

    public static TruthExportModel ReadOwned(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(bytes.Span);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            RequireProperties(
                root,
                ["dialect", "nodes", "producer", "schema", "schema_version", "source_commit", "source_tree"],
                "truth export");
            var schema = String(root, "schema");
            var version = Integer(root, "schema_version");
            var dialect = String(root, "dialect");
            if (schema != TruthExportModel.SchemaName
                || version != 2
                || dialect != TruthExportModel.CanonicalDialect
                || dialect != $"{schema}.v{version}")
            {
                throw new FormatException("Truth export schema, version, or dialect is unsupported.");
            }

            var producer = String(root, "producer");
            if (producer != TruthExportModel.ProducerName)
            {
                throw new FormatException("Truth export producer identity is unsupported.");
            }

            var nodes = Array(root, "nodes").EnumerateArray().Select(ReadNode).ToImmutableArray();
            var model = new TruthExportModel(
                schema,
                version,
                dialect,
                String(root, "source_commit"),
                String(root, "source_tree"),
                producer,
                nodes);
            TruthExportValidation.RequireValidModel(model);
            StructuredCanonicalWriter.VerifyJson(TruthExportJsonWriter.Projection(model), bytes,
                "Truth export JSON bytes are not canonical.");

            return model;
        }
        catch (Exception exception) when (
            exception is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new FormatException("Truth export JSON is invalid.", exception);
        }
    }

    private static TruthExportNode ReadNode(JsonElement element)
    {
        RequireProperties(
            element,
            ["declarations", "freeze_status", "frozen_node_id", "node_axiom_closure", "prerequisite_frozen_node_ids", "repo_path"],
            "truth export node");
        var axioms = ReadStringArray(element, "node_axiom_closure");
        var declarations = Array(element, "declarations")
            .EnumerateArray()
            .Select(ReadDeclaration)
            .ToImmutableArray();
        return new TruthExportNode(
            String(element, "repo_path"),
            String(element, "frozen_node_id"),
            axioms,
            declarations,
            ReadStringArray(element, "prerequisite_frozen_node_ids"),
            String(element, "freeze_status"));
    }

    internal static TruthExportDeclaration ReadDeclaration(JsonElement element)
    {
        RequireProperties(
            element,
            ["declaration_name_key", "kind", "statement_id"],
            "truth export declaration",
            ["libraries", "axioms", "omega_only_axiom_free", "strict_omega"]);
        var hasMarker = element.TryGetProperty("omega_only_axiom_free", out var marker);
        if (hasMarker && marker.ValueKind != JsonValueKind.True)
            throw new FormatException("Truth export omega_only_axiom_free must be true when present.");
        return new TruthExportDeclaration(
            String(element, "declaration_name_key"),
            String(element, "kind"),
            String(element, "statement_id"))
        {
            Libraries = OptionalStringArray(element, "libraries"),
            Axioms = OptionalStringArray(element, "axioms"),
            OmegaOnlyAxiomFree = hasMarker ? true : null,
            StrictOmega = element.TryGetProperty("strict_omega", out var strict) ? StrictOmegaMeasurement.Read(strict) : null,
        };
    }

    private static ImmutableArray<string>? OptionalStringArray(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out _) ? ReadStringArray(parent, name) : null;

    private static ImmutableArray<string> ReadStringArray(JsonElement parent, string name) =>
        Array(parent, name)
            .EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString() ?? throw new FormatException($"Truth export {name} entry is null.")
                : throw new FormatException($"Truth export {name} entry must be a string."))
            .ToImmutableArray();

    private static JsonElement Array(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value
            : throw new FormatException($"Truth export {name} must be an array.");

    private static string String(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? throw new FormatException($"Truth export {name} is null.")
            : throw new FormatException($"Truth export {name} must be a string.");

    private static int Integer(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) && result >= 0
            ? result
            : throw new FormatException($"Truth export {name} must be a non-negative integer.");

    private static void RequireProperties(JsonElement element, IReadOnlyCollection<string> expected, string context,
        IReadOnlyCollection<string>? optional = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"Truth export {context} must be an object.");
        }

        var actual = new HashSet<string>(StringComparer.Ordinal);
        if (element.EnumerateObject().Any(property => !actual.Add(property.Name))
            || !actual.IsSupersetOf(expected)
            || !actual.IsSubsetOf(expected.Concat(optional ?? [])))
        {
            throw new FormatException($"Truth export {context} has unexpected fields.");
        }
    }
}
