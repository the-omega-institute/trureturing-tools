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
        IReadOnlyDictionary<string, string>? released = null;
        if (!context.Current.TryGetFile(ToolsRelease.PinPath, out _)
            && context.Current.TryGetFile(ReleasedInspectorManifests.Profile, out var profile)
            && RegManifestAgreement.InspectorWorkspaces.Any(workspace =>
                !context.Current.TryGetFile(workspace + "/lake-manifest.json", out _)
                && !context.Current.TryGetFile(RegManifestAgreement.InspectorLakefile(workspace), out _)))
        {
            released = ReleasedInspectorManifests.Read(profile.Text, out var releaseError);
            if (releaseError is not null) findings.Add(new(ReleasedInspectorManifests.Profile, releaseError));
        }

        foreach (var workspace in RegManifestAgreement.InspectorWorkspaces)
        {
            var path = workspace + "/lake-manifest.json";
            context.Current.TryGetFile(path, out var host);
            var hasLakefile = context.Current.TryGetFile(RegManifestAgreement.InspectorLakefile(workspace), out _);
            var manifest = host?.Text;
            // A partially tracked inspector must be checked as the caller supplied it.
            if (host is null && !hasLakefile && released is not null)
            {
                manifest = released[path];
                hasLakefile = true;
            }
            var hostError = RegManifestAgreement.ValidateHost(root?.Text, manifest, hasLakefile, workspace);
            if (hostError is not null) findings.Add(new(path, hostError));
        }
        return findings.ToImmutable();
    }
}
