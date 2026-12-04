using System.Text;
using System.Text.Json;
using StrataLint.Engineering;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static class ProtectedSourceRuleBuildInputs
{
    private const string BindingPath = "Meta/ReportProducers/source-rule-build-inputs.json";
    private const string AdmissionProfile = "Meta/current-admission/mise.toml";

    internal static IReadOnlySet<string> Read(RepositorySnapshot snapshot) => Read(snapshot, RunSelector);

    internal static IReadOnlySet<string> Read(RepositorySnapshot snapshot, Func<byte[], ProcessOutput> select)
    {
        if (snapshot.TryGetFile(ToolsRelease.PinPath, out _) || snapshot.PathInventory.IsDefaultOrEmpty)
            return EngineeringProjectRegistry.ReadRuleBuildInputs(snapshot);

        var bindingEntry = snapshot.PathInventory.SingleOrDefault(entry => entry.Path == BindingPath);
        if (bindingEntry is null)
            return EngineeringProjectRegistry.ReadRuleBuildInputs(snapshot);
        if (bindingEntry.State != "regular" || !snapshot.TryGetFile(BindingPath, out var binding)
            || !binding.ContentWasRead)
            throw new InvalidDataException($"invalid protected rule build input binding: {BindingPath}");
        if (!snapshot.TryGetFile(EngineeringProjectSchema.ManifestPath, out var manifest) || !manifest.ContentWasRead)
            throw new InvalidDataException($"missing engineering project registration: {EngineeringProjectSchema.ManifestPath}");

        var inputs = EngineeringProjectRegistry.ValidateManifest(manifest.Text).RuleBuildInputs;
        var inventory = snapshot.PathInventory.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        if (!inventory.TryGetValue(AdmissionProfile, out var profile)
            || profile.IndexMode != "100644" || profile.State != "regular"
            || !snapshot.TryGetFile(AdmissionProfile, out var profileFile) || !profileFile.ContentWasRead)
            throw new InvalidDataException($"registered admission profile is absent or not a tracked regular file: {AdmissionProfile}");

        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            inputs,
            paths = snapshot.Files.Values.Where(file => file.ContentWasRead
                && (!inventory.TryGetValue(file.Path.Value, out var entry) || entry.State == "regular"))
                .Select(file => file.Path.Value),
            retirement = new
            {
                binding = binding.Text,
                inventoried = inventory.Keys.Concat(snapshot.Files.Keys.Select(path => path.Value)),
            },
        });

        var result = select(request);
        if (result.ExitCode != 0)
        {
            var error = Encoding.UTF8.GetString(result.StandardError).TrimEnd('\r', '\n');
            if (result.ExitCode == 1 && error.Length > 0)
                throw new InvalidDataException(error);
            throw new InvalidOperationException($"rule build input selector failed ({result.ExitCode}): {error}");
        }

        var selected = JsonSerializer.Deserialize<string[]>(result.StandardOutput)
            ?? throw new InvalidDataException("rule build input selector returned a null selection");
        var set = selected.ToHashSet(StringComparer.Ordinal);
        if (set.Count != selected.Length || !set.SetEquals(inputs
                .Append(EngineeringProjectSchema.ManifestPath).Append(BindingPath).Append(AdmissionProfile)))
            throw new InvalidDataException("rule build input selector returned an invalid selection");
        return set;
    }

    private static ProcessOutput RunSelector(byte[] request)
    {
        // The installed admission archive owns both the driver and the managed rules.
        var selector = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "trureturing-admission"));
        return BoundedProcessRunner.Run(selector, ["rule-build-inputs"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
    }
}
