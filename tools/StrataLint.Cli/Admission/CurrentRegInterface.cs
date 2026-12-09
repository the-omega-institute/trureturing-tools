using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal static class CurrentRegInterface
{
    private const string Profile = ".config/mise/conf.d/reg-interface.toml";
    private const string SourceRoot = "tools/lean-inspector-interface/";

    internal static RepositorySnapshot ReadProtected(RepositorySnapshot baseline) => Read(null, baseline);

    internal static RepositorySnapshot Read(string? root, RepositorySnapshot current)
    {
        if (!current.TryGetFile(Profile, out var profile) || !current.TryGetFile("Reg/lakefile.toml", out var lakefile)
            || current.TryGetFile(ToolsRelease.PinPath, out _)
            || current.Files.Keys.Any(path => IsSource(path.Value))
            || !current.PathInventory.IsDefault && current.PathInventory.Any(entry => IsSource(entry.Path) || entry.Path == ToolsRelease.PinPath))
            return current;

        ProcessOutput output;
        // A protected Git dependency resolves from its recorded declarations without a working checkout.
        if (current.TryGetFile("Reg/lake-manifest.json", out var manifest)
            && SnapshotPackageKind(manifest.Text, protectedTree: root is null) is { } kind
            && current.TryGetFile("lake-manifest.json", out var rootManifest)
            && current.TryGetFile(ReleasedInspectorManifests.Profile, out var inspector))
        {
            var command = SnapshotExecutable(profile.Text, kind);
            var request = JsonSerializer.SerializeToUtf8Bytes(new {
                reg_lakefile = lakefile.Text, reg_manifest = manifest.Text,
                root_manifest = rootManifest.Text, inspector_profile = inspector.Text
            });
            output = BoundedProcessRunner.Run(command, ["--protected-ledger-sources"], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, 16 * 1024 * 1024, request);
        }
        else
        {
            if (root is null) return current;
            var config = Path.GetDirectoryName(Path.Combine(root, Profile))!;
            output = BoundedProcessRunner.Run("/usr/bin/env",
                ["MISE_OVERRIDE_CONFIG_FILENAMES=" + Path.GetFileName(Profile),
                    "MISE_CEILING_PATHS=" + Path.GetDirectoryName(config), "mise", "-q", "-C", config,
                    "exec", "http:trureturing-interface-inventory", "--", "trureturing-interface-inventory",
                    "--ledger-sources", root],
                root, BoundedProcessRunner.HangDetectionBudget, 16 * 1024 * 1024);
        }
        if (output.ExitCode != 0)
            throw new InvalidDataException("Reg interface inventory failed: " + Encoding.UTF8.GetString(output.StandardError).TrimEnd());

        using var json = JsonDocument.Parse(output.StandardOutput);
        var files = new List<RawRepositoryEntry>();
        foreach (var row in json.RootElement.EnumerateArray())
        {
            var path = row.GetProperty("path").GetString();
            if (path is null || !IsSource(path))
                throw new InvalidDataException("invalid Reg interface source path: " + path);
            files.Add(new(path, [.. row.GetProperty("bytes").EnumerateArray().Select(value => value.GetByte())]));
        }
        if (files.Count == 0)
            throw new InvalidDataException("Reg interface inventory returned no sources");
        return SnapshotDecoder.Decode(RawRepositorySnapshot.Create(files)) switch
        {
            SnapshotDecodeOutcome.Decoded decoded =>
                RepositorySnapshot.Create(current.Files.AddRange(decoded.Snapshot.Files), current.PathInventory),
            SnapshotDecodeOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
        };
    }

    private static string? SnapshotPackageKind(string text, bool protectedTree)
    {
        using var manifest = JsonDocument.Parse(text);
        if (!manifest.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var package in packages.EnumerateArray())
        {
            if (package.TryGetProperty("name", out var name) && name.GetString() == "leanInspectorInterface"
                && package.TryGetProperty("type", out var kind))
            {
                var value = kind.GetString();
                if (value == "path" || protectedTree && value == "git") return value;
            }
        }
        return null;
    }

    private static string SnapshotExecutable(string text, string kind)
    {
        const string tool = "http:trureturing-interface-inventory";
        var profile = TomlSerializer.Deserialize<TomlTable>(text);
        if (profile is null || !profile.TryGetValue("tools", out var catalog) || catalog is not TomlTable tools
            || !tools.TryGetValue(tool, out var entry) || entry is not TomlTable release
            || !release.TryGetValue("version", out var value) || value is not string version
            || !ReleasedInspectorManifests.ReleaseVersion().IsMatch(version))
            throw new InvalidDataException("expected an exact Reg interface inventory version");
        var historicalGit = kind == "git" && version == HistoricalRegGitInventory.Predecessor;
        if (historicalGit) version = HistoricalRegGitInventory.Reader;
        var output = BoundedProcessRunner.Run("mise", ["--no-config", "where", tool + "@" + version],
            AppContext.BaseDirectory, BoundedProcessRunner.HangDetectionBudget, 64 * 1024);
        var directory = Encoding.UTF8.GetString(output.StandardOutput).TrimEnd('\r', '\n');
        if (output.ExitCode != 0 || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("cannot locate the installed Reg interface inventory: " + version);
        var binary = Path.Combine(directory, "tools", "lean-inspector", "trureturing-interface-inventory");
        if (historicalGit) HistoricalRegGitInventory.Verify(binary);
        return binary;
    }

    private static bool IsSource(string path) =>
        path.StartsWith(SourceRoot, StringComparison.Ordinal) && path.EndsWith(".lean", StringComparison.Ordinal);
}
