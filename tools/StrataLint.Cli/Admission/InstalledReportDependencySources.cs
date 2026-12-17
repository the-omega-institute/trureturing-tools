using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal static class InstalledReportDependencySources
{
    private const string Binding = "Meta/ReportProducers/inspector-planning-sources.json";
    private const string RuntimeProfile = ".config/mise/conf.d/compiled-judge-runtime.toml";
    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false };

    internal static (IReadOnlySet<string> Paths, RepositorySnapshot Sources)? UnchangedModules(string root,
        RepositorySnapshot snapshot, RawChangeSet changes, PreparedRepository? prepared)
    {
        if (prepared is not { RetiredArchive: { } archive, GitChangesBeforeReleaseExpansion: { } git }
            || Environment.GetEnvironmentVariable("TRURETURING_NATIVE_INSPECTOR_HANDOFF") != "1"
            || !git.ContainsPath(ToolsRelease.PinPath) || git.Paths.Any(path => ToolsRelease.IsTool(path.Value))
            || snapshot.PathInventory.IsDefaultOrEmpty || snapshot.PathInventory.Any(entry =>
                entry.Path is "tools" or ToolsRelease.PinPath || ToolsRelease.IsTool(entry.Path)))
            return null;

        var registration = new Dictionary<string, int[]>();
        foreach (var path in new[] { RuntimeProfile, "Meta/ReportProducers/lean-managed-project.json",
            Binding, ReportProducerScope.InputManifest })
        {
            if (changes.ContainsPath(path) || !snapshot.TryGetFile(path, out var file) || !file.ContentWasRead
                || !snapshot.PathInventory.Any(entry => entry.Path == path && entry.IndexMode == "100644"
                    && entry.EffectiveMode == "100644" && entry.State == "regular"))
                return null;
            registration.Add(path, file.RawBytes.Select(static b => (int)b).ToArray());
        }

        // The installed Scribe reader validates the manifest plus file modes and bytes.
        var sources = Read(root, snapshot, git);
        var hashes = new Dictionary<string, string>();
        foreach (var (path, file) in sources.Files)
        {
            if (snapshot.Files.ContainsKey(path)) continue;
            if (!changes.ContainsPath(path.Value) || !file.ContentWasRead) return null;
            hashes.Add(path.Value, Convert.ToHexStringLower(SHA256.HashData(file.RawBytes.AsSpan())));
        }
        if (hashes.Count == 0) return null;
        var selector = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        var request = JsonSerializer.SerializeToUtf8Bytes(new { archive, registration, hashes });
        var result = BoundedProcessRunner.Run(selector, ["retired-inspector"], root,
            BoundedProcessRunner.HangDetectionBudget, 1024, request);
        if (result.ExitCode != 0 || result.StandardError.Length != 0)
            throw new InvalidDataException("retired Inspector: " + Encoding.UTF8.GetString(result.StandardError).TrimEnd());
        return JsonSerializer.Deserialize<bool>(result.StandardOutput)
            ? (hashes.Keys.ToHashSet(StringComparer.Ordinal), sources) : null;
    }

    internal static RepositorySnapshot Read(string root, RepositorySnapshot snapshot, RawChangeSet changes)
    {
        var executable = Environment.GetEnvironmentVariable("TRURETURING_SCRIBE_CONTENT");
        if (string.IsNullOrEmpty(executable) || snapshot.TryGetFile(ToolsRelease.PinPath, out _)
            || !snapshot.TryGetFile(Binding, out var binding))
            return snapshot;

        var files = new Dictionary<string, byte[]>();
        foreach (var path in new[] { ReportProducerScope.InputManifest, Binding, RuntimeProfile })
        {
            if (snapshot.PathInventory.IsDefaultOrEmpty || !snapshot.PathInventory.Any(entry =>
                    entry.Path == path && entry.IndexMode == "100644" && entry.State == "regular")
                || !snapshot.TryGetFile(path, out var file) || !file.ContentWasRead)
                throw new InvalidDataException("missing tracked report source registration: " + path);
            files.Add(path, file.RawBytes.ToArray());
        }

        var inventory = snapshot.PathInventory.Where(entry => entry.IndexMode is not null && entry.Path.EndsWith(".lean", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var physical = snapshot.Files.Values.Where(file => file.Path.Value.EndsWith(".lean", StringComparison.Ordinal)).ToArray();
        using var bindingJson = JsonDocument.Parse(binding.RawBytes.ToArray());
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            files,
            manifest_sha256 = bindingJson.RootElement.GetProperty("manifest_sha256").GetString(),
            readable = physical.Where(file => file.ContentWasRead
                && (!inventory.TryGetValue(file.Path.Value, out var entry) || entry.State == "regular")).Select(file => file.Path.Value),
            observed = physical.Select(file => file.Path.Value).Concat(inventory.Keys),
            changed = changes.Paths.Select(path => path.Value),
        });
        var selector = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        var result = BoundedProcessRunner.Run(selector, ["report-dependency-sources"],
            root, BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
        if (result.ExitCode != 0)
            throw new InvalidDataException("report dependency source reader: " + Encoding.UTF8.GetString(result.StandardError).TrimEnd());
        var sources = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(result.StandardOutput, Strict)
            ?? throw new InvalidDataException("missing installed report dependency sources");
        var missing = new List<RawRepositoryEntry>();
        foreach (var (path, bytes) in sources)
        {
            if (bytes is null || snapshot.TryGetFile(path, out _) || inventory.ContainsKey(path) || changes.ContainsPath(path))
                throw new InvalidDataException("invalid supplement to report snapshot: " + path);
            missing.Add(new(path, [.. bytes]));
        }
        if (missing.Count == 0) return snapshot;
        return SnapshotDecoder.Decode(RawRepositorySnapshot.Create(missing)) switch
        {
            SnapshotDecodeOutcome.Decoded decoded =>
                RepositorySnapshot.Create(snapshot.Files.AddRange(decoded.Snapshot.Files), snapshot.PathInventory),
            SnapshotDecodeOutcome.InfrastructureFailure failure => throw new InvalidDataException(failure.Message),
        };
    }
}
