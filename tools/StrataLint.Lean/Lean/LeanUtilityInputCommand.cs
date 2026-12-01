using System.Text.Json;
using System.Security.Cryptography;
using StrataLint.Engine;
using Trureturing.Truth;

namespace StrataLint.EngineeringScope;

// The inspector consumes this structured contract; utility header syntax has one parser.
internal static class LeanUtilityInputCommand
{
    // Managed Lean plus FILEMAP policy documents: enumeration follows the inputs, not the repository.
    private static readonly string[] Scope = ["D5", "Trureturing.lean", ":(glob)Meta/*"];
    private static readonly string[] ScopedInputs = ["D5", "Reg", "Trureturing.lean", ":(glob)Meta/*"];

    internal static ExplicitCommandResult Run(string repositoryRoot, IReadOnlyList<string> arguments) =>
        Run(() => GitRepositorySnapshotReader.ReadCurrent(repositoryRoot,
            readContents: arguments.Contains("--targets") ? LeanClosureValidator.IsReportLean : LeanClosureValidator.IsManagedLean,
            pathspecs: arguments.Contains("--targets") ? ScopedInputs : Scope), arguments);

    internal static ExplicitCommandResult Run(Func<RawRepositorySnapshot> readCurrent, IReadOnlyList<string> arguments)
    {
        var mode = arguments.FirstOrDefault();
        var remaining = mode is "--scope" or "--with-scope" or "--modules" ? arguments.Skip(1).ToArray() : arguments.ToArray();
        if (remaining.Length == 0 ? mode is "--modules" or "--with-scope" : remaining is not ["--targets", _])
            return new(2, string.Empty, "USAGE: StrataLint lean-utility-input [--scope] [--targets MODULES] | --modules --targets MODULES\n");
        try
        {
            var snapshot = SnapshotDecoder.Decode(readCurrent()) switch
            {
                SnapshotDecodeOutcome.Decoded decoded => decoded.Snapshot,
                SnapshotDecodeOutcome.InfrastructureFailure failure => throw new FormatException(failure.Message),
            };
            var selected = remaining.Length == 0 ? null : LeanReportScope.Create(snapshot,
                remaining[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(static module => RepoPath.CreateKnown(module.Replace('.', '/') + ".lean")));
            if (mode == "--modules" && selected is not null)
                return new(0, JsonSerializer.Serialize(selected.Paths.Select(LeanImportClosure.ModuleName)
                    .Order(StringComparer.Ordinal)), string.Empty);
            var obligations = new List<object>();
            var scope = new List<object>();
            foreach (var (path, file) in snapshot.Files.OrderBy(static item => item.Key.Value, StringComparer.Ordinal))
            {
                if (selected is not null && !selected.Paths.Contains(path)) continue;
                if (!LeanClosureValidator.IsManagedLean(path.Value)
                    || !RepositoryRules.TryHeader(file.Text, out var header)
                    || !UtilitySyntax.TryParse(header.Utility, out var declaration, out _)
                    || declaration is null)
                    continue;
                if (mode is "--scope" or "--with-scope")
                {
                    var inputModules = UtilityDeclarationValidator.DeclarationReferences(declaration)
                        .Select(static gid => LeanImportClosure.ModuleName(gid.Path))
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                    if (inputModules.Length > 0) scope.Add(new { modulePath = path.Value, inputModules });
                    if (mode == "--scope") continue;
                }
                if (declaration is not { BasisKind: UtilityBasisKind.Refutes, Claim: { } claim, Result: { } result })
                    continue;
                var claimTarget = (Target.Formal)claim.ToTarget();
                var resultTarget = (Target.Formal)result.ToTarget();
                if (!snapshot.Files.TryGetValue(claimTarget.Path, out var claimSource))
                    throw new FormatException($"Refutation claim source is absent: {claimTarget.Path.Value}.");
                obligations.Add(new
                {
                    modulePath = path.Value,
                    claimGid = claim.Value,
                    claimModule = LeanImportClosure.ModuleName(claimTarget.Path),
                    claimSelector = claimTarget.Declaration,
                    claimSourcePath = claimTarget.Path.Value,
                    claimSourceSha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(claimSource.RawBytes.AsSpan())),
                    resultGid = result.Value,
                    resultModule = LeanImportClosure.ModuleName(resultTarget.Path),
                    resultSelector = resultTarget.Declaration,
                });
            }

            static string Document(List<object> rows) => System.Text.Encoding.UTF8.GetString(
                StructuredCanonicalWriter.WriteJson(JsonSerializer.SerializeToElement(rows)).AsSpan());
            var output = mode switch
            {
                "--scope" => Document(scope),
                "--with-scope" => Document(obligations) + Document(scope),
                _ => Document(obligations),
            };
            return new(0, output, string.Empty);
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or IOException)
        {
            return new(2, string.Empty, $"LEAN_UTILITY_INPUT_INVALID {exception.Message}\n");
        }
    }
}
