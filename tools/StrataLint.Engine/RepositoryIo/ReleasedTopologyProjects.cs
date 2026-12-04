using System.Text;
using System.Text.Json;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static class ReleasedTopologyProjects
{
    private const string Binding = "Meta/ReportProducers/engineering-project-inventory.json";

    internal static IReadOnlyDictionary<string, string> Read(RepositorySnapshot snapshot, RepositorySnapshot other)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRURETURING_ENGINEERING_PROJECT_FILES"))
            || snapshot.TryGetFile(ToolsRelease.PinPath, out _) || !snapshot.TryGetFile(Binding, out var binding))
            return new Dictionary<string, string>();
        var entry = snapshot.PathInventory.FirstOrDefault(item => item.Path == Binding);
        if (entry is not { State: "regular", IndexMode: "100644" } || !binding.ContentWasRead
            || snapshot.PathInventory.Any(item => item.Path == ToolsRelease.PinPath))
            throw new InvalidDataException($"invalid tracked engineering project binding: {Binding}");
        var observed = snapshot.Files.Keys.Select(path => path.Value).Concat(snapshot.PathInventory.Select(item => item.Path))
            .Where(path => path.EndsWith(".csproj", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        // Only Git-owned paths in the opposite snapshot protect an actual addition or deletion.
        var tracked = other.PathInventory.Where(item => item.IndexMode is not null && item.Path.EndsWith(".csproj", StringComparison.Ordinal))
            .Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { binding = binding.Text, observed, other_tracked = tracked });
        var selector = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        var result = BoundedProcessRunner.Run(selector, ["topology-projects"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 4 * 1024 * 1024, request);
        if (result.ExitCode != 0)
            throw new InvalidDataException("topology project inventory: " + Encoding.UTF8.GetString(result.StandardError).TrimEnd());
        var projects = JsonSerializer.Deserialize<Dictionary<string, string>>(result.StandardOutput)
            ?? throw new InvalidDataException("missing topology project identities");
        if (projects.Keys.Any(path => observed.Contains(path) || tracked.Contains(path)))
            throw new InvalidDataException("published project overlaps a tracked topology endpoint");
        return projects;
    }
}
