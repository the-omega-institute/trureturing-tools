using System.Collections.Immutable;
using System.Text.Json;
using Trureturing.Truth;

namespace StrataLint.Scribe;

public static partial class ScribeResourceCodec
{
    // The protected publisher already admitted these scripts. Only these fields enter the graph.
    internal static GraphDocumentInput ReadPublishedGraphInput(ScribeResourcePack pack, string gid,
        DeclarationCatalog catalog, IReadOnlyDictionary<string, string> documentsByLeanModule)
    {
        using var resource = JsonDocument.Parse(pack.EncodedBytes(gid), JsonParseOptions);
        var root = resource.RootElement;
        var document = root.GetProperty("document");
        if (ReadString(root, "schema") != SchemaName || ReadInt(root, "version") != SemanticVersion
            || ReadString(root, "sourcePath") != $"Blueprint/{gid}.scribe.cs"
            || ReadString(document.GetProperty("header"), "gid") != gid)
            throw Invalid($"Unexpected published resource identity for {gid}.");

        var path = DocumentHeader.BlueprintMirror(GidRef.Create(gid)).Path.Value;
        var describes = ImmutableArray.CreateBuilder<DescribeGraphNode>();
        var edges = document.GetProperty("edges").EnumerateArray().Select(ReadEdge).ToList();
        Visit(document.GetProperty("content"));
        edges.AddRange(DocumentGraphAssembler.ProjectLeanImports(gid, catalog, documentsByLeanModule, null));
        return new GraphDocumentInput(path, gid, "receipt-free",
            [.. edges.Where(edge => edge is not DocumentEdge.NarrativeReference { Target: NarrativeTarget.Document target }
                    || target.DocumentGid.Value != gid).DistinctBy(DocumentGraphAssembler.CanonicalKey, StringComparer.Ordinal)],
            describes.ToImmutable());

        void Visit(JsonElement blocks)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                switch (ReadString(block, "type"))
                {
                    case "Paragraph":
                        foreach (var inline in block.GetProperty("content").EnumerateArray())
                        {
                            if (ReadString(inline, "type") != "GidReference") continue;
                            var target = GidRef.Create(ReadString(inline, "value"));
                            if (target.IsFormalDeclaration)
                                edges.Add(DocumentEdge.TruthAnchor.Create(LeanDeclarationRef.Create(target.Value)));
                            else if (target.IsFormalModule)
                                edges.Add(DocumentEdge.NarrativeReference.ToDocument(target));
                        }
                        break;
                    case "Section":
                        Visit(block.GetProperty("content"));
                        break;
                    case "Describe":
                        ReadDescribeInput(block);
                        Visit(block.GetProperty("content"));
                        break;
                    case "DisplayFormula": break;
                    default: throw Invalid("Unknown published document block.");
                }
            }
        }

        void ReadDescribeInput(JsonElement block)
        {
            var id = ReadString(block, "id");
            var construction = block.GetProperty("construction");
            var type = ReadString(construction, "type");
            string? handle = null;
            DescribeKindSource kind;
            var leanDerived = false;
            if (type == "AuthoredFormula")
                kind = new DescribeKindSource.Authored(Enum.Parse<DescribeKind>(ReadString(construction, "kind")));
            else if (type is "DeclarationRemark" or "ReportDerived")
            {
                handle = ReadString(construction, "handle");
                DescribeRole? role = DescribeRole.Remark;
                if (type == "ReportDerived")
                    role = construction.GetProperty("role").GetString() is { } named ? Enum.Parse<DescribeRole>(named) : null;
                kind = new DescribeKindSource.ReportDerived(DeclarationHandle.Create(handle), role);
                leanDerived = type == "ReportDerived" && ReadString(construction.GetProperty("statementSource"), "type") == "LeanDerived";
                edges.Add(DocumentEdge.TruthAnchor.FromDescribe(LeanDeclarationRef.Create(handle), DescribeId.Create(id)));
            }
            else throw Invalid($"Unknown Describe construction: {type}.");
            describes.Add(DocumentGraphExportProjectionExtensions.ProjectDescribe(path, gid, id, kind, handle, leanDerived, catalog));
        }
    }
}
