using StrataLint.Engineering;
using StrataLint.Runtime;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.EngineeringScope;

namespace StrataLint.RepositoryTopology.Tests;

public sealed class EngineeringProjectRegistrationTests
{
    [Xunit.Fact]
    public void CurrentRepositoryCompileInputsExpandOnlyExplicitExistingMaterials()
    {
        var root = TopologyCheckout.Root;
        var tracked = StrataLint.Engine.GitIndexRepositoryFiles.EnumerateTracked(root)
            .ToDictionary(entry => entry.RelativePath, entry => entry.Mode, StringComparer.Ordinal);
        var untracked = BoundedProcessRunner.Run("git", ["ls-files", "--others", "--exclude-standard", "-z"],
            root, TimeSpan.FromSeconds(120), 64 * 1024 * 1024);
        var utf8 = new UTF8Encoding(false, true);
        Assert.True(untracked.ExitCode == 0, utf8.GetString(untracked.StandardError));
        var inspectedDirectories = new HashSet<string>(StringComparer.Ordinal);
        var paths = tracked.Keys.Concat(utf8.GetString(untracked.StandardOutput).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(path =>
            {
                Assert.True(RepoPath.TryCreate(path, out _), $"invalid repository path: {path}");
                if (tracked.TryGetValue(path, out var mode))
                    Assert.True(mode is "100644" or "100755" or "120000", $"non-regular repository entry: {path} ({mode})");
                FileMapSymlinkPolicy.RequirePlainAncestors(root, path, inspectedDirectories);
                var info = new FileInfo(Path.Combine(root, path));
                if (info.LinkTarget is not null) return true;
                if (!info.Exists) return false;
                Assert.False((info.Attributes & FileAttributes.ReparsePoint) != 0, $"non-regular repository entry: {path}");
                return true;
            }).ToArray();
        if (TopologyCheckout.Admission is { } admission && !TopologyCheckout.UsesArchive)
        {
            // The selected selftest inventory identifies the producer-owned projects and compile inputs.
            // Entries tracked by the host still use its actual local presence, including deletions.
            using var selection = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Meta/admission-selftest/source.json")));
            var revision = selection.RootElement.GetProperty("source").GetString()!;
            Assert.Matches("^[0-9a-f]{40}$", revision);
            var inventory = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(admission)!, "selftest-sources", revision, "inventory.json"));
            Assert.Equal(selection.RootElement.GetProperty("inventory_sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(inventory)));
            using var parsed = JsonDocument.Parse(inventory);
            Assert.Equal(revision, parsed.RootElement.GetProperty("source").GetString());
            var issued = parsed.RootElement.GetProperty("projects").EnumerateArray().Select(p => p.GetString()!)
                .Concat(parsed.RootElement.GetProperty("sources").EnumerateObject().Select(s => s.Name));
            paths = paths.Union(issued.Where(path => !tracked.ContainsKey(path)), StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
        }
        // Read consumes only the manifest body and the complete existing path set.
        // Empty Content is deliberately unused; snapshot decoding and declared-link
        // validation remain the responsibility of the snapshot reader's own tests.
        var sources = paths.Select(path => new EngineeringSource(path,
            path == EngineeringProjectSchema.ManifestPath
                ? utf8.GetString(File.ReadAllBytes(Path.Combine(root, path))) : string.Empty)).ToArray();
        var registry = EngineeringProjectRegistry.Read(sources);
        foreach (var project in registry.Projects)
            Assert.NotEmpty(registry.ProjectInputs([project.Path], paths, []));
    }
}
