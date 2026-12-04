using System.Collections.Immutable;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    [FindingEdge(FindingEdgeKind.Interaction)]
    internal static ImmutableArray<RuleFinding> DeclarationManifestAgreement(CurrentRuleContext context)
    {
        context.Current.TryGetFile("lake-manifest.json", out var root);
        context.Current.TryGetFile(RegManifestAgreement.ManifestPath, out var reg);
        context.Current.TryGetFile(RegManifestAgreement.LakefilePath, out var lakefile);
        var error = RegManifestAgreement.ValidateSnapshot(root?.Text, reg?.Text, lakefile?.Text,
            context.Current.TryGetFile(RegManifestAgreement.ComponentPin, out _));
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        if (error is not null) findings.Add(new(RegManifestAgreement.ManifestPath, error));
        foreach (var workspace in RegManifestAgreement.InspectorWorkspaces)
        {
            var path = workspace + "/lake-manifest.json";
            context.Current.TryGetFile(path, out var host);
            var hostError = RegManifestAgreement.ValidateHost(root?.Text, host?.Text,
                context.Current.TryGetFile(RegManifestAgreement.InspectorLakefile(workspace), out _), workspace);
            if (hostError is not null) findings.Add(new(path, hostError));
        }
        return findings.ToImmutable();
    }
}
