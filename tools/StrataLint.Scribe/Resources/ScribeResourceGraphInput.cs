using System.Collections.Immutable;
using System.Text.Json;
using Trureturing.Truth;

namespace StrataLint.Scribe;

internal sealed record PublishedDescribe(string Id, DescribeKind? Kind, string? Handle, DescribeRole? Role, bool LeanDerived);
internal sealed record PublishedGraphInput(JsonElement ExplicitEdges, string[] References, PublishedDescribe[] Describes);

public static partial class ScribeResourceCodec
{
    // Extract only source-owned fields. Imports, declaration kinds and cross-document joins use the current release.
    internal static PublishedGraphInput ReadPublishedGraphInput(ScribeResourcePack pack, string gid)
    {
        using var resource = JsonDocument.Parse(pack.EncodedBytes(gid), JsonParseOptions);
        var root = resource.RootElement;
        var document = root.GetProperty("document");
        if (ReadString(root, "schema") != SchemaName || ReadInt(root, "version") != SemanticVersion
            || ReadString(root, "sourcePath") != $"Blueprint/{gid}.scribe.cs"
            || ReadString(document.GetProperty("header"), "gid") != gid)
            throw Invalid($"Unexpected published resource identity for {gid}.");
        var references = new List<string>();
        var describes = new List<PublishedDescribe>();
        Visit(document.GetProperty("content"));
        return new PublishedGraphInput(document.GetProperty("edges").Clone(), [.. references], [.. describes]);

        void Visit(JsonElement blocks)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                switch (ReadString(block, "type"))
                {
                    case "Paragraph":
                        foreach (var inline in block.GetProperty("content").EnumerateArray())
                            if (ReadString(inline, "type") == "GidReference") references.Add(ReadString(inline, "value"));
                        break;
                    case "Describe":
                        describes.Add(ReadDescribeInput(block));
                        goto case "Section";
                    case "Section":
                        Visit(block.GetProperty("content"));
                        break;
                    case "DisplayFormula": break;
                    default: throw Invalid("Unknown published document block.");
                }
            }
        }
    }

    private static PublishedDescribe ReadDescribeInput(JsonElement block)
    {
        var id = ReadString(block, "id");
        var construction = block.GetProperty("construction");
        var type = ReadString(construction, "type");
        if (type == "AuthoredFormula")
            return new PublishedDescribe(id, Enum.Parse<DescribeKind>(ReadString(construction, "kind")), null, null, false);
        var handle = ReadString(construction, "handle");
        if (type == "DeclarationRemark")
            return new PublishedDescribe(id, null, handle, DescribeRole.Remark, false);
        if (type != "ReportDerived") throw Invalid($"Unknown Describe construction: {type}.");
        DescribeRole? role = construction.GetProperty("role").GetString() is { } named ? Enum.Parse<DescribeRole>(named) : null;
        var leanDerived = ReadString(construction.GetProperty("statementSource"), "type") == "LeanDerived";
        return new PublishedDescribe(id, null, handle, role, leanDerived);
    }

    internal static GraphDocumentInput ResolvePublishedGraphInput(PublishedGraphInput input, string gid,
        DeclarationCatalog catalog, IReadOnlyDictionary<string, string> documentsByLeanModule)
    {
        var path = DocumentHeader.BlueprintMirror(GidRef.Create(gid)).Path.Value;
        var edges = input.ExplicitEdges.EnumerateArray().Select(ReadEdge).ToList();
        foreach (var reference in input.References)
        {
            var target = GidRef.Create(reference);
            if (target.IsFormalDeclaration)
                edges.Add(DocumentEdge.TruthAnchor.Create(LeanDeclarationRef.Create(target.Value)));
            else if (target.IsFormalModule)
                edges.Add(DocumentEdge.NarrativeReference.ToDocument(target));
        }
        var describes = ImmutableArray.CreateBuilder<DescribeGraphNode>();
        foreach (var describe in input.Describes)
        {
            DescribeKindSource kind;
            if (describe.Handle is { } handle)
            {
                kind = new DescribeKindSource.ReportDerived(DeclarationHandle.Create(handle), describe.Role);
                edges.Add(DocumentEdge.TruthAnchor.FromDescribe(LeanDeclarationRef.Create(handle), DescribeId.Create(describe.Id)));
            }
            else kind = new DescribeKindSource.Authored(describe.Kind!.Value);
            describes.Add(DocumentGraphExportProjectionExtensions.ProjectDescribe(path, gid, describe.Id, kind,
                describe.Handle, describe.LeanDerived, catalog));
        }
        edges.AddRange(DocumentGraphAssembler.ProjectLeanImports(gid, catalog, documentsByLeanModule, null));
        return new GraphDocumentInput(path, gid, "receipt-free",
            [.. edges.Where(edge => edge is not DocumentEdge.NarrativeReference { Target: NarrativeTarget.Document target }
                    || target.DocumentGid.Value != gid).DistinctBy(DocumentGraphAssembler.CanonicalKey, StringComparer.Ordinal)],
            describes.ToImmutable());
    }
}
