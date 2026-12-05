using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal static class CurrentRegInterface
{
    private const string Profile = ".config/mise/conf.d/reg-interface.toml";
    private const string SourceRoot = "tools/lean-inspector-interface/";

    internal static RepositorySnapshot Read(string root, RepositorySnapshot current)
    {
        if (!current.TryGetFile(Profile, out _) || !current.TryGetFile("Reg/lakefile.toml", out _)
            || current.TryGetFile(ToolsRelease.PinPath, out _)
            || current.Files.Keys.Any(path => IsSource(path.Value))
            || !current.PathInventory.IsDefault && current.PathInventory.Any(entry => IsSource(entry.Path)))
            return current;

        var config = Path.GetDirectoryName(Path.Combine(root, Profile))!;
        var output = BoundedProcessRunner.Run("/usr/bin/env",
            ["MISE_OVERRIDE_CONFIG_FILENAMES=" + Path.GetFileName(Profile),
                "MISE_CEILING_PATHS=" + Path.GetDirectoryName(config), "mise", "-q", "-C", config,
                "exec", "http:trureturing-interface-inventory", "--", "trureturing-interface-inventory",
                "--ledger-sources", root],
            root, BoundedProcessRunner.HangDetectionBudget, 16 * 1024 * 1024);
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

    private static bool IsSource(string path) =>
        path.StartsWith(SourceRoot, StringComparison.Ordinal) && path.EndsWith(".lean", StringComparison.Ordinal);
}
