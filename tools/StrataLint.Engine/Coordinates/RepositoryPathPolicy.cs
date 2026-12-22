using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace StrataLint.Engine;

internal sealed record RepositoryPathIssue(RuleId RuleId, string Path, string Message);

internal static class IssuedCoordinates
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint Evaluate(uint operation, string value, int length, int count, uint flags);

    private static readonly Evaluate? Invoke = Load();

    private static Evaluate? Load()
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_NATIVE_COORDINATES") != "1") return null;
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<Evaluate>(
            NativeLibrary.GetExport(library, "trureturing_coordinates_v1"));
    }

    internal static bool Enabled => Invoke is not null;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint HistoricalPath(string value, int length);

    private static readonly Lazy<HistoricalPath> History = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<HistoricalPath>(
            NativeLibrary.GetExport(library, "trureturing_historical_path_v1"));
    });

    internal static uint HistoricalKind(string path)
    {
        var kind = History.Value(path, path.Length);
        return kind <= 3 ? kind : throw new InvalidDataException("invalid native historical path result");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint SnapshotBody([In] byte[] bytes, int length, uint opaque, string? oid, int oidLength);

    private static readonly Lazy<SnapshotBody> Body = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<SnapshotBody>(
            NativeLibrary.GetExport(library, "trureturing_snapshot_body_v1"));
    });

    internal static uint CheckBody(RawRepositoryEntry entry, bool opaque)
    {
        var bytes = ImmutableCollectionsMarshal.AsArray(entry.Bytes) ?? [];
        return Body.Value(bytes, bytes.Length, opaque ? 1u : 0u, entry.GitBlobOid, entry.GitBlobOid?.Length ?? -1);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate uint BlueprintFile(string value, int length);

    private static readonly Lazy<BlueprintFile> Blueprint = new(() =>
        Marshal.GetDelegateForFunctionPointer<BlueprintFile>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_blueprint_file_v1")));

    internal static uint BlueprintKind(string path)
    {
        var kind = Blueprint.Value(path, path.Length);
        return kind <= 3 ? kind : throw new InvalidDataException("invalid native Blueprint file classification");
    }

    internal enum Pass : uint { Scalar, Local, Composition, Both }
    private enum Event { Shape = 0, Scope, Match, Letters, Domain, Artifact, PathSelector, Policy = 15 }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Exchange(Event operation, int index, nint x, int xLength, nint y, int yLength,
        ref int first, ref int second);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PathRule(Pass mode, [In] nint[] names, [In] int[] lengths, int count,
        int severity, int effect, Exchange exchange);

    private static readonly Lazy<PathRule> Rule = new(() =>
        Marshal.GetDelegateForFunctionPointer<PathRule>(NativeLibrary.GetExport(
            NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
            "trureturing_path_rule_v1")));

    internal static RepositoryPathIssue? Validate(RepoPath path, ValidatedPolicy policy) =>
        Run(Pass.Scalar, [path.Value], policy, null, null, null);

    internal static ImmutableArray<Diagnostic> Findings(Pass pass, RepositorySnapshot snapshot,
        ValidatedPolicy? policy, RuleDescriptor descriptor, Func<string, bool>? scope)
    {
        var result = ImmutableArray.CreateBuilder<Diagnostic>();
        Run(pass, snapshot.Files.Keys.Select(path => path.Value).ToArray(), policy, scope, descriptor, result);
        return result.ToImmutable();
    }

    // Rust drives both passes. Keep the original strings, policy and callback alive
    // for this call only. No exception may unwind across a reverse P/Invoke.
    private static RepositoryPathIssue? Run(Pass pass, string[] names, ValidatedPolicy? policy,
        Func<string, bool>? scope, RuleDescriptor? descriptor, ImmutableArray<Diagnostic>.Builder? findings)
    {
        RepositoryPathIssue? issue = null;
        ExceptionDispatchInfo? failure = null;
        var lengths = names.Select(name => name.Length).ToArray();
        var status = IssuedPaths.WithPointers(names, pointers =>
            Rule.Value(pass, pointers, lengths, names.Length, (int)(descriptor?.DisplaySeverity ?? 0),
                (int)(descriptor?.AdmissionEffect ?? 0), Respond));
        failure?.Throw();
        if (status != 0) throw new InvalidDataException("invalid native repository entry decision");
        return issue;

        int Respond(Event operation, int index, nint x, int xLength, nint y, int yLength,
            ref int first, ref int second)
        {
            if (failure is not null) return -1;
            try
            {
                var name = names[index];
                string X() => Marshal.PtrToStringUTF8(x, xLength)!;
                string Y() => Marshal.PtrToStringUTF8(y, yLength)!;
                switch (operation)
                {
                    case Event.Scope:
                        return scope is null || scope(name) ? 1 : 0;
                    case Event.Match:
                        var path = xLength == 0 ? name : RepoPath.CreateKnown(X()).Value;
                        var rows = policy!.Manifest.Match(path);
                        first = rows.Length;
                        return rows is [var entry]
                            ? (entry.Pattern == path ? 1 : 0)
                                | (entry.Kind == FileMapKind.Truth ? 2 : 0)
                                | (entry.AdmissionPlane == FileMapAdmissionPlane.Content ? 4 : 0)
                                | (entry.ConsumedBy.Contains("Lean") ? 8 : 0)
                                | (entry.VerifiedBy.Contains("lean-build") ? 16 : 0)
                                | (entry.RuntimeDisposition == "committed-source" ? 32 : 0)
                            : 0;
                    case Event.Letters:
                        foreach (var unit in X())
                            if (!char.IsAscii(unit) && !char.IsLetter(unit)) return 0;
                        return 1;
                    case Event.Domain:
                        var stratum = Enum.TryParse<Stratum>(X(), false, out var parsed);
                        var registered = default(Stratum);
                        var found = (stratum || xLength == 0) && DomainId.TryCreate(Y(), out var domain)
                            && policy!.Domains.TryGetValue(domain, out registered);
                        first = (int)parsed;
                        second = (int)registered;
                        return (stratum ? 1 : 0) | (found ? 2 : 0);
                    case Event.Artifact:
                    case Event.PathSelector:
                        if (!ArtifactKindId.TryCreate(X(), out var kind)
                            || !policy!.ArtifactKinds.TryGetValue(kind, out var artifact)) return 0;
                        return operation == Event.Artifact
                            ? 1 | (artifact.Selectors.Contains(Y()) ? 2 : 0)
                            : artifact.PathSelectors.Contains(Y()) ? 1 : 0;
                    case Event.Shape:
                    case Event.Policy:
                        // The rule supplies the message and both numeric fields.
                        // SL-015 uses the original descriptor's ID and title verbatim.
                        if (pass == Pass.Scalar)
                            issue = new(RuleId.CreateKnown((int)operation), name, X());
                        else
                            findings!.Add(new Diagnostic(
                                operation == Event.Policy ? descriptor!.Id : RuleId.CreateKnown((int)operation),
                                operation == Event.Policy ? descriptor!.Title : Y(),
                                (DisplaySeverity)first, (AdmissionEffect)second, name, X()));
                        return 0;
                    default:
                        return -1;
                }
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                return -1;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint TargetPolicy(uint operation, int depth, uint flags, int parsed, int registered);

    private static readonly Lazy<TargetPolicy> Decide = new(() =>
    {
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering"));
        return Marshal.GetDelegateForFunctionPointer<TargetPolicy>(
            NativeLibrary.GetExport(library, "trureturing_target_policy_v1"));
    });

    private static bool Decision(uint operation, int depth, uint flags, int parsed = 0, int registered = 0) =>
        Decide.Value(operation, depth, flags, parsed, registered) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native target permission"),
        };

    internal static bool Controlled(int depth, string zone, string bucket, ValidatedPolicy policy)
    {
        var stratum = Enum.TryParse<Stratum>(zone, false, out var parsed);
        var registered = default(Stratum);
        var found = stratum && DomainId.TryCreate(bucket, out var domain)
            && policy.Domains.TryGetValue(domain, out registered);
        return Decision(0, depth, (stratum ? 1u : 0) | (found ? 2u : 0), (int)parsed, (int)registered);
    }
}

[FindingEdgeProvider(15)]
internal static partial class RepositoryPathPolicy
{
    internal const string AgentFilesRootPath = "agents/";
    // FILEMAP registers spec documents and the retained reports entrypoint/licenses.
    internal const string SpecRootPath = "docs/develop/spec/";
    internal const string ReportsRootPath = "docs/reports/";
    internal const string AssumptionRegistryPath = "D5/X_Assumptions/REGISTRY.md";
    // Cache control artifacts have explicit paths under the .github allowlist.
    internal const string CacheProductionActionPath =
        ".github/actions/lean-cache-produce/action.yml";
    internal const string CachePublicationWorkflowPath =
        ".github/workflows/lean-cache-publish.yml";
    // Persistent truth-release publisher. `.github` remains an explicit allowlist.
    internal const string TruthReleasePublicationWorkflowPath =
        ".github/workflows/truth-release-publish.yml";
    internal const string PublicationVerificationWorkflowPath =
        ".github/workflows/ci-publication-verify.yml";
    internal const string AnalysisFixturesWorkflowPath =
        ".github/workflows/lean-analysis-fixtures.yml";
    internal const string RepositoryCoordinate = "the-omega-institute/trureturing";

    internal static bool ContainsRepositorySourceMaterializationIndicator(string value) =>
        value.StartsWith("./", StringComparison.Ordinal)
        || value.StartsWith("actions/checkout@", StringComparison.OrdinalIgnoreCase)
        || IsSelfRepositorySourceMaterializationIndicator(value)
        || RepositorySourceMaterializationIndicator().IsMatch(value);

    internal static bool ContainsRepositorySourceExecutionIndicator(string value) =>
        RepositorySourceExecutionIndicator().IsMatch(value);

    private static bool IsSelfRepositorySourceMaterializationIndicator(string value) =>
        value.StartsWith($"{RepositoryCoordinate}/", StringComparison.OrdinalIgnoreCase)
        && RepositorySelfSourceMaterializationIndicator().IsMatch(value[RepositoryCoordinate.Length..]);

    [GeneratedRegex(
        @"^/[^@\s]+@[^@\s]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySelfSourceMaterializationIndicator();

    [GeneratedRegex(
        @"(?:^|[\s;&|])(?:git\s+(?:clone|fetch|checkout|switch|worktree)\b|gh\s+repo\s+clone\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySourceMaterializationIndicator();

    [GeneratedRegex(
        @"(?:^|[\s;&|])(?:dotnet\s+(?:build|run|test)\b|lake(?:\s|$)|make\s+|run\s+--project\b|(?:\./)?(?:tools|scripts)/|(?:bash|sh|source|python\d*|node)\s+\./)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySourceExecutionIndicator();

    [GeneratedRegex(@"^\.github/workflows/ci-[a-z0-9-]+\.yml$", RegexOptions.CultureInvariant)]
    private static partial Regex CiWorkflowFamilyPath();

    internal static ImmutableArray<Diagnostic> Evaluate(
        RepositorySnapshot snapshot,
        ValidatedPolicy policy,
        RuleDescriptor sl015,
        Func<string, bool>? shouldEvaluatePath = null)
        => IssuedCoordinates.Enabled
            ? IssuedCoordinates.Findings(IssuedCoordinates.Pass.Both, snapshot, policy, sl015, shouldEvaluatePath)
            : EvaluatePathFindings(snapshot, policy, sl015, shouldEvaluatePath)
                .AddRange(EvaluateCompositionFindings(snapshot, sl015, shouldEvaluatePath));

    [FindingEdge(FindingEdgeKind.Local)]
    internal static ImmutableArray<Diagnostic> EvaluatePathFindings(
        RepositorySnapshot snapshot,
        ValidatedPolicy policy,
        RuleDescriptor sl015,
        Func<string, bool>? shouldEvaluatePath = null)
    {
        if (IssuedCoordinates.Enabled)
            return IssuedCoordinates.Findings(IssuedCoordinates.Pass.Local, snapshot, policy, sl015, shouldEvaluatePath);
        var paths = snapshot.Files.Keys.OrderBy(static path => path.Value, StringComparer.Ordinal);
        var diagnostics = paths
            .Select(path => shouldEvaluatePath is null || shouldEvaluatePath(path.Value)
                ? Validate(path, policy)
                : null)
            .OfType<RepositoryPathIssue>()
            .Select(issue => issue is { RuleId.Value: "SL-000" }
                ? new Diagnostic(
                    issue.RuleId,
                    "Repository entry shape",
                    DisplaySeverity.Error,
                    AdmissionEffect.Block,
                    issue.Path,
                    issue.Message)
                : new Diagnostic(
                    sl015.Id,
                    sl015.Title,
                    sl015.DisplaySeverity,
                    sl015.AdmissionEffect,
                    issue.Path,
                    issue.Message))
            .ToImmutableArray();

        return diagnostics;
    }

    [FindingEdge(FindingEdgeKind.Interaction)]
    internal static ImmutableArray<Diagnostic> EvaluateCompositionFindings(
        RepositorySnapshot snapshot,
        RuleDescriptor sl015,
        Func<string, bool>? shouldEvaluatePath = null)
    {
        if (IssuedCoordinates.Enabled)
            return IssuedCoordinates.Findings(IssuedCoordinates.Pass.Composition, snapshot, null, sl015, shouldEvaluatePath);
        var compositionProjects = snapshot.Files.Keys
            .Where(static path => IsBlueprintContentCompositionBuildFile(path.Value)
                && path.Value.EndsWith(".csproj", StringComparison.Ordinal))
            .OrderBy(static path => path.Value, StringComparer.Ordinal)
            .ToArray();
        if (compositionProjects.Length > 1 && compositionProjects.Any(path =>
            shouldEvaluatePath is null || shouldEvaluatePath(path.Value)))
        {
            return compositionProjects.Skip(1).Select(path => new Diagnostic(
                    sl015.Id,
                    sl015.Title,
                    sl015.DisplaySeverity,
                    sl015.AdmissionEffect,
                    path.Value,
                    "Blueprint composition root allows at most one direct .csproj"))
                .ToImmutableArray();
        }

        return [];
    }

    internal static RepositoryPathIssue? Validate(RepoPath path, ValidatedPolicy policy)
    {
        if (IssuedCoordinates.Enabled) return IssuedCoordinates.Validate(path, policy);
        var value = path.Value;
        if (IsExperimentalMaterialPath(value))
            return Sl000(value, ExperimentalMaterialsMessage);
        var matches = policy.Manifest.Match(value);
        if (matches is not [var entry])
            return Sl000(value, $"path must match exactly one FILEMAP entry; matches={matches.Length}");
        if ((!value.Contains('/') || value.StartsWith(AgentFilesRootPath, StringComparison.Ordinal))
            && entry.Pattern != value)
            return Sl000(value, "root files and agent charters require an exact FILEMAP entry");

        if (value.StartsWith("strict/", StringComparison.Ordinal))
        {
            return value.EndsWith(".lean", StringComparison.Ordinal)
                && entry.Kind == FileMapKind.Truth && entry.AdmissionPlane == FileMapAdmissionPlane.Content
                && entry.ConsumedBy.Contains("Lean") && entry.VerifiedBy.Contains("lean-build")
                && entry.RuntimeDisposition == "committed-source"
                ? null : Sl000(value, "strict sources must be Lean-verified mathematical source files");
        }

        // Non-coordinate files derive membership solely from FILEMAP. Coordinate
        // planes still pass their canonical path, GID and domain checks below.
        if (entry.Pattern == value
            && !value.StartsWith("D5/", StringComparison.Ordinal)
            && (!value.StartsWith("Reg/", StringComparison.Ordinal)
                || value is RegManifestAgreement.LakefilePath or RegManifestAgreement.ManifestPath)
            && !value.StartsWith("Blueprint/", StringComparison.Ordinal)
            && !value.StartsWith("Evidence/", StringComparison.Ordinal)
            && !value.StartsWith("Library/", StringComparison.Ordinal)
            && !value.StartsWith("Papers/", StringComparison.Ordinal)
            && !value.StartsWith("Chronicle/", StringComparison.Ordinal)
            && !value.StartsWith("Meta/Digestion/", StringComparison.Ordinal)
            && !value.StartsWith("Golden/", StringComparison.Ordinal))
            return null;

        return ValidateSemanticPath(path, policy);
    }

    private static RepositoryPathIssue? ValidateSemanticPath(RepoPath path, ValidatedPolicy policy)
    {
        var value = path.Value;
        if (value.StartsWith("Reg/", StringComparison.Ordinal))
        {
            return IsDeclarationSourcePath(value, policy)
                ? null : Sl000(value, "noncanonical Reg declaration artifact");
        }

        if (IsSemanticExemption(path))
        {
            return null;
        }

        return ValidateCoordinate(path, policy);
    }

    private static bool IsSemanticExemption(RepoPath path)
    {
        var value = path.Value;
        return value is "Meta/domains.yaml" or "Meta/BACKFILL.yaml" or "Meta/FILEMAP.toml"
            or "Library/queries.yaml" or AssumptionRegistryPath
            or "D5/X_Frontier/HeartsAuthorizations.md"
            or "Golden/gate-authority-roots.toml"
            or CacheProductionActionPath
            or CachePublicationWorkflowPath
            or TruthReleasePublicationWorkflowPath
            or PublicationVerificationWorkflowPath
            or AnalysisFixturesWorkflowPath
            or ".github/CODEOWNERS"
            || value.StartsWith("src/", StringComparison.Ordinal)
            || value.StartsWith("tools/", StringComparison.Ordinal)
            || FileMapDocuments.IsPolicyPath(value)
            || ProblemPoolPaths.IsCanonicalPath(value)
            || FrozenStatePath.TryToModulePath(value, out _)
            || value.StartsWith("skills/", StringComparison.Ordinal)
            || value.StartsWith(".codex/skills/", StringComparison.Ordinal)
            || value.StartsWith(ReportsRootPath, StringComparison.Ordinal)
            // Retained report licenses and the entrypoint still require FILEMAP coverage.
            || HistoricalTheoryPaths.IsOpaque(path)
            || value.StartsWith("Meta/Digestion/backfill/", StringComparison.Ordinal)
            || value.StartsWith("docs/develop/archive/theory/", StringComparison.Ordinal)
                && value.EndsWith(".md", StringComparison.Ordinal)
            || value.StartsWith(SpecRootPath, StringComparison.Ordinal)
            || IsGoldenProjectionData(value)
            || IsCanonicalFutureCoordinate(value)
            || CiWorkflowFamilyPath().IsMatch(value);
    }

    private static RepositoryPathIssue? ValidateCoordinate(RepoPath path, ValidatedPolicy policy)
    {
        var value = path.Value;
        if (IsCanonicalBlueprintDefinitionSource(value))
        {
            return null;
        }

        if (IsBlueprintContentCompositionBuildFile(value))
        {
            return null;
        }

        if (TryDescribeSemanticPath(value, out var gidText, out var label, out var reason))
        {
            if (reason is not null
                || !Gid.TryParse(gidText, out var gid)
                || gid.Path != path)
            {
                return Sl000(
                    value,
                    $"noncanonical {label} artifact: {reason ?? InferParseFailure(value, label)}");
            }

            return AllowsTarget(gid.ToTarget(), policy)
                ? null
                : new RepositoryPathIssue(
                    RuleId.CreateKnown(15),
                    value,
                    "path is outside the FILEMAP Evidence policy or controlled domain vocabulary");
        }

        var top = value.Split('/', 2)[0];
        return top switch
        {
            ".github" => Sl000(value, "unknown GitHub control artifact"),
            "Meta" => Sl000(value, "unknown Meta artifact"),
            "tools" => Sl000(value, "unknown tools artifact"),
            _ => Sl000(value, "unknown top-level artifact"),
        };
    }

    internal static bool TryResolve(RepoPath path, ValidatedPolicy policy, out Gid? gid)
    {
        gid = null;
        return Validate(path, policy) is null
            && TryResolve(path, out gid);
    }

    internal static bool TryGetValidationProfile(
        RepoPath path,
        ValidatedPolicy policy,
        out string? profile)
    {
        profile = null;
        if (!TryResolve(path, policy, out var gid)
            || gid?.ToTarget() is not Target.Evidence evidence
            || !policy.ArtifactKinds.TryGetValue(evidence.ArtifactKind, out var artifact))
        {
            return false;
        }

        profile = artifact.Profile switch
        {
            ValidationProfile.StructuredJson => "structured-json",
            ValidationProfile.StructuredYaml => "structured-yaml",
            ValidationProfile.LeanModule => "lean-module",
            ValidationProfile.OpaqueText => "opaque-text",
        };
        return true;
    }

    internal static ImmutableArray<string> RegistrationSources(
        RepoPath path,
        ValidatedPolicy policy)
    {
        var sources = ImmutableArray.CreateBuilder<string>();
        if (Validate(path, policy) is null) sources.Add("path-policy");
        if (policy.Manifest.Match(path.Value) is [var entry]) sources.Add("filemap:files:" + entry.Pattern);

        if (TryResolve(path, policy, out var gid) && gid is not null)
        {
            if (gid.ToTarget() is Target.Evidence evidence
                && policy.ArtifactKinds.ContainsKey(evidence.ArtifactKind))
            {
                sources.Add("filemap:artifact-kinds");
            }

            if (HasControlledDomain(path, policy)) sources.Add("domains");
        }

        return sources.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();
    }

    internal static bool TryResolve(RepoPath path, out Gid? gid)
    {
        gid = null;
        return TryDescribeSemanticPath(path.Value, out var gidText, out _, out var reason)
            && reason is null
            && Gid.TryParse(gidText, out gid)
            && gid.Path == path;
    }

    private static bool AllowsTarget(Target target, ValidatedPolicy policy)
    {
        if (target is Target.Library library)
        {
            var libraryCoordinates = library.Coordinates.Values;
            return libraryCoordinates.Length == 1
                || libraryCoordinates is [var bucket, _]
                && DomainId.TryCreate(bucket, out var domain)
                && policy.Domains.ContainsKey(domain);
        }

        if (target is not Target.Evidence evidence)
        {
            var targetPath = target switch
            {
                Target.Formal formal => formal.Path,
                Target.Blueprint blueprint => blueprint.Path,
                _ => null,
            };
            if (targetPath is null) return true;
            var path = targetPath.Value;
            var parts = path.Split('/');
            var offset = parts[0] == "Blueprint" ? 1 : 0;
            return parts.Length <= offset + 1 || parts[offset] != "D5"
                || !Enum.TryParse<Stratum>(parts[offset + 1], false, out _)
                || HasControlledDomain(targetPath, policy);
        }

        if (!policy.ArtifactKinds.TryGetValue(evidence.ArtifactKind, out var artifact)
            || !artifact.Selectors.Contains(evidence.Selector))
        {
            return false;
        }

        var coordinates = evidence.Coordinates.Values;
        var controlled = coordinates.Length >= 3
            && Enum.TryParse<Stratum>(coordinates[0], ignoreCase: false, out var parsedStratum)
            && DomainId.TryCreate(coordinates[1], out var domainId)
            && policy.Domains.TryGetValue(domainId, out var registeredStratum)
            && registeredStratum == parsedStratum;
        string scope;
        if (coordinates is ["experiments", _])
        {
            scope = "experiments";
        }
        else if (coordinates is ["kernels", _])
        {
            scope = "kernels";
        }
        else if (coordinates is [var special, _]
            && special is "X_Assumptions" or "X_Certificates" or "X_Frontier")
        {
            scope = "special";
        }
        else if (controlled)
        {
            scope = "formal";
        }
        else
        {
            return false;
        }

        return artifact.PathSelectors.Contains(scope);
    }

    private static bool HasControlledDomain(RepoPath path, ValidatedPolicy policy)
    {
        var parts = path.Value.Split('/');
        var offset = parts[0] is "Blueprint" or "Evidence" ? 1 : 0;
        if (IssuedCoordinates.Enabled)
            return parts.Length > offset + 2 && parts[offset] == "D5"
                && IssuedCoordinates.Controlled(parts.Length - offset, parts[offset + 1], parts[offset + 2], policy);
        if (parts.Length <= offset + 2
            || parts[offset] != "D5"
            || !Enum.TryParse<Stratum>(parts[offset + 1], ignoreCase: false, out var stratum)
            || !DomainId.TryCreate(parts[offset + 2], out var domain))
        {
            return false;
        }

        return policy.Domains.TryGetValue(domain, out var registered) && registered == stratum;
    }

    private static bool IsGoldenProjectionData(string path)
    {
        const string prefix = "Golden/Projection/";
        const string suffix = ".json";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)
            || !path.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var stem = path[prefix.Length..^suffix.Length];
        return stem.Length > 0 && stem.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    }

    private static RepositoryPathIssue Sl000(string path, string message) =>
        new(RuleId.CreateKnown(0), path, message);
}
