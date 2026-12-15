using System.ComponentModel;
using System.Text;
using System.Text.Json;
using StrataLint.Runtime;

namespace StrataLint.Engine;

// Data-only validation shared by current-tree admission and cache writer admission.
// Lake materializes the workspace manifest into the shared packages directory;
// a different pin must be rejected before Lake can change that checkout.
internal static class RegManifestAgreement
{
    internal const string LakefilePath = "Reg/lakefile.toml";
    internal const string ManifestPath = "Reg/lake-manifest.json";
    internal const string ComponentPin = ".config/mise/conf.d/reg-interface.toml";

    internal const string OmegaPackageName = "omegamath";
    internal const string OverridePath = ".lake/package-overrides.json";
    internal const string Inspector = "tools/lean-inspector";
    internal const string RegInspector = "tools/lean-inspector-reg";
    internal const string InspectorInterface = "tools/lean-inspector-interface";
    internal const string HostManifestPath = RegInspector + "/lake-manifest.json";
    internal static IReadOnlyList<string> InspectorWorkspaces { get; } =
        [RegInspector, Inspector, InspectorInterface];

    internal static string InspectorLakefile(string workspace) =>
        workspace + (workspace == Inspector ? "/lakefile.lean" : "/lakefile.toml");

    internal static string? ValidateHost(string? rootManifest, string? hostManifest, bool hasLakefile,
        string workspace = RegInspector)
    {
        if (Environment.GetEnvironmentVariable("TRURETURING_INSPECTOR_AGREEMENT") is { } command)
        {
            var input = JsonSerializer.SerializeToUtf8Bytes(new
            {
                workspace, root = rootManifest, manifest = hostManifest, lakefile = hasLakefile,
            });
            try
            {
                if (!Path.IsPathFullyQualified(command))
                    return "REG-MANIFEST-INVALID: missing installed Inspector agreement command";
                var result = BoundedProcessRunner.Run(command, ["inspector-manifest"], AppContext.BaseDirectory,
                    BoundedProcessRunner.HangDetectionBudget, 64 * 1024, input);
                if (result.ExitCode == 0 && result.StandardOutput.Length == 0 && result.StandardError.Length == 0)
                    return null;
                var message = Encoding.UTF8.GetString(result.StandardError).Trim();
                return result.ExitCode == 1 && message.StartsWith("REG-MANIFEST-", StringComparison.Ordinal)
                    ? message : "REG-MANIFEST-INVALID: invalid Inspector agreement result";
            }
            catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException
                or UnauthorizedAccessException or TimeoutException)
            {
                return "REG-MANIFEST-INVALID: cannot run the installed Inspector agreement command: " + error.Message;
            }
        }
        return ValidatePackage(rootManifest, hostManifest, hasLakefile, "../../.lake/packages",
            workspace switch
            {
                RegInspector => [("reg", "../../Reg", "lakefile.toml", false),
                    ("leanInspector", "../lean-inspector", "lakefile.lean", false),
                    ("trureturing", "../..", "lakefile.toml", true),
                    ("leanInspectorInterface", "../lean-inspector-interface", "lakefile.toml", true)],
                Inspector => [("trureturing", "../..", "lakefile.toml", false),
                    ("leanInspectorInterface", "../lean-inspector-interface", "lakefile.toml", false)],
                InspectorInterface => [("trureturing", "../..", "lakefile.toml", false)],
                _ => throw new ArgumentOutOfRangeException(nameof(workspace)),
            }, inspectorWorkspace: workspace);
    }

    // A path package listed by the root manifest may reach Reg through `trureturing`;
    // Lake then records it once as an inherited Reg entry relative to the Reg directory.
    internal static string? Validate(string? rootManifest, string? regManifest, bool hasLakefile) =>
        ValidatePackage(rootManifest, regManifest, hasLakefile, "../.lake/packages",
            [("trureturing", "..", "lakefile.toml", false),
             ("leanInspectorInterface", "../tools/lean-inspector-interface", "lakefile.toml", false)],
            inheritedRootPathPrefix: "../");

    internal static string? ValidateSnapshot(string? rootManifest, string? regManifest, string? lakefile,
        bool componentPinned)
    {
        if (!componentPinned || rootManifest is null || regManifest is null || lakefile is null)
            return Validate(rootManifest, regManifest, lakefile is not null);

        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            root_manifest = rootManifest,
            reg_manifest = regManifest,
            reg_lakefile = lakefile,
        });
        try
        {
            var verifier = Environment.GetEnvironmentVariable("TRURETURING_REG_MANIFEST");
            if (string.IsNullOrEmpty(verifier)) verifier = "trureturing-reg-manifest";
            var result = BoundedProcessRunner.Run(verifier, [], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, 64 * 1024, snapshot);
            if (result.ExitCode == 0) return null;
            var message = Encoding.UTF8.GetString(result.StandardError).Trim();
            return message.StartsWith("REG-MANIFEST-", StringComparison.Ordinal)
                ? message : $"REG-MANIFEST-INVALID: {message}";
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException
            or UnauthorizedAccessException or TimeoutException)
        {
            return "REG-MANIFEST-INVALID: cannot run the installed Reg manifest verifier: " + error.Message;
        }
    }

    private static string? ValidatePackage(string? rootManifest, string? regManifest, bool hasLakefile, string packagesDir,
        (string Name, string Directory, string Config, bool Inherited)[] expectedPaths,
        string? inheritedRootPathPrefix = null, string? inspectorWorkspace = null)
    {
        var workspace = inspectorWorkspace ?? "Reg";
        var requiresOmega = inspectorWorkspace is Inspector or InspectorInterface;
        if (!requiresOmega && regManifest is null)
            return $"REG-MANIFEST-MISSING: {workspace} requires its lakefile and lake-manifest.json";
        if (rootManifest is null)
            return requiresOmega ? null : "REG-MANIFEST-INVALID: missing root lake-manifest.json";
        try
        {
            using var root = JsonDocument.Parse(rootManifest);
            var rootPackages = Packages(root.RootElement);
            // Omega is locked by the consumer. Its effective inspector entry is
            // generated separately from the authenticated tools release.
            var omega = inspectorWorkspace is not null ? OmegaPackage(root.RootElement) : null;
            if (omega is null && requiresOmega)
                return null;
            if (regManifest is null)
                return $"REG-MANIFEST-MISSING: {workspace} requires its lakefile and lake-manifest.json";
            if (!hasLakefile)
                return $"REG-MANIFEST-INVALID: {workspace} requires its lakefile";

            using var reg = JsonDocument.Parse(regManifest);
            if (String(reg.RootElement, "packagesDir") != packagesDir)
                return $"REG-MANIFEST-PACKAGES-DIR: expected {packagesDir}";
            var regPackages = Packages(reg.RootElement);
            var rootGit = GitEntries(omega is null ? rootPackages
                : rootPackages.Where(item => String(item, "name") != OmegaPackageName));
            var regGit = GitEntries(regPackages);
            if (rootGit.Count != regGit.Count || rootGit.Any(item =>
                    !regGit.TryGetValue(item.Key, out var count) || count != item.Value))
                return "REG-MANIFEST-GIT-AGREEMENT: git package multisets differ from lake-manifest.json";
            if (regPackages.Where(item => String(item, "type") == "git")
                .Any(item => !item.TryGetProperty("inherited", out var inherited)
                    || inherited.ValueKind != JsonValueKind.True))
                return "REG-MANIFEST-INHERITED: every Reg git package must be inherited";
            var paths = regPackages.Where(item => String(item, "type") == "path").ToArray();
            var inheritedRootPaths = inheritedRootPathPrefix is null ? [] : rootPackages
                .Where(item => String(item, "type") == "path"
                    && !expectedPaths.Any(own => own.Name == String(item, "name")))
                .Select(item => (Name: String(item, "name"), Directory: inheritedRootPathPrefix + String(item, "dir"),
                    Config: String(item, "configFile"), Inherited: true))
                .Where(inherited => PathEntry(paths, inherited.Name, inherited.Directory, inherited.Config, true))
                .ToArray();
            if (paths.Length != expectedPaths.Length + inheritedRootPaths.Length || expectedPaths.Any(expected =>
                    !PathEntry(paths, expected.Name, expected.Directory, expected.Config, expected.Inherited)))
                return "REG-MANIFEST-PATH-AGREEMENT: path requires differ from package ownership";
            return null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return "REG-MANIFEST-INVALID: " + error.Message;
        }
    }

    internal static JsonElement? OmegaPackage(JsonElement manifest)
    {
        var entries = Packages(manifest).Where(item => String(item, "name") == OmegaPackageName).ToArray();
        if (entries.Length == 0) return null;
        var package = entries[0];
        if (entries.Length != 1 || String(manifest, "packagesDir") != ".lake/packages"
            || String(package, "type") != "git" || NullableString(package, "subDir") is not null
            || String(package, "rev") is not { Length: 40 } revision
            || !revision.All(char.IsAsciiHexDigitLower)
            || string.IsNullOrWhiteSpace(NullableString(package, "inputRev")))
            throw new FormatException($"root {OmegaPackageName} requires one release-tagged Git pin with a resolved OID in .lake/packages");
        return package;
    }

    internal static string? ValidateOmegaOverride(JsonElement omega, string contents)
    {
        try
        {
            using var document = JsonDocument.Parse(contents);
            var manifest = document.RootElement;
            var version = manifest.TryGetProperty("version", out _) ? String(manifest, "version")
                : String(manifest, "schemaVersion");
            if (!Version.TryParse(version, out var schema) || schema.Major != 1 || schema.Build < 0
                || schema.ToString(3) != version)
                return "unsupported Lake package override schema";
            var packages = Packages(manifest);
            if (packages.Length != 1 || String(packages[0], "type") != "git"
                || GitEntryKey(packages[0]) != GitEntryKey(omega) || Scope(packages[0]) != Scope(omega)
                || !packages[0].TryGetProperty("inherited", out var inherited) || inherited.ValueKind != JsonValueKind.True)
                return $"expected a single Git entry matching the root {OmegaPackageName} pin with inherited: true";
            return null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return error.Message;
        }
    }

    private static string Scope(JsonElement package) =>
        package.TryGetProperty("scope", out var scope) ? scope.GetString()
            ?? throw new FormatException("scope must be a string") : "";

    private static JsonElement[] Packages(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
            throw new FormatException("packages must be an array");
        var result = packages.EnumerateArray().ToArray();
        foreach (var package in result)
        {
            if (String(package, "type") is not ("git" or "path"))
                throw new FormatException("unknown package type");
        }
        return result;
    }

    private static Dictionary<string, int> GitEntries(IEnumerable<JsonElement> packages) => packages
        .Where(item => String(item, "type") == "git")
        .Select(GitEntryKey)
        .GroupBy(key => key, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static string GitEntryKey(JsonElement item) => JsonSerializer.Serialize(new[]
        {
            String(item, "name"), String(item, "url"), String(item, "rev"),
            NullableString(item, "inputRev"), NullableString(item, "subDir"),
            String(item, "configFile"), NullableString(item, "manifestFile"),
        });

    private static bool PathEntry(JsonElement[] paths, string name, string directory, string config, bool isInherited) =>
        paths.Count(item => String(item, "name") == name
            && String(item, "dir") == directory && String(item, "configFile") == config
            && String(item, "manifestFile") == "lake-manifest.json"
            && item.TryGetProperty("inherited", out var inherited)
            && inherited.ValueKind == (isInherited ? JsonValueKind.True : JsonValueKind.False)) == 1;

    private static string String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text
            : throw new FormatException($"{name} must be a nonempty string");

    private static string? NullableString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.Null ? null : String(element, name)
            : throw new FormatException($"missing {name}");
}
