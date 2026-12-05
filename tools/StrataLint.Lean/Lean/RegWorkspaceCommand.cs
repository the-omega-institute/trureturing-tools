using System.ComponentModel;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.EngineeringScope;

internal static class RegWorkspaceCommand
{
    private const string Program = "trureturing-reg-workspace";
    private const string Tool = "http:" + Program;
    private const string WorkspacePin = "reg-workspace.toml";
    private const string InterfaceInventory = "trureturing-interface-inventory";
    internal const string InterfacePackage = "leanInspectorInterface";

    internal static string ConfigDirectory(string root) =>
        Environment.GetEnvironmentVariable("TRURETURING_REG_CONFIG_DIR") is { Length: > 0 } controller
            ? controller : Path.Combine(root, ".config/mise/conf.d");

    // The host installer can replace the tools archive and its Reg workspace files.
    // Source-only workspaces have neither a release pin nor a configured owner.
    internal static bool RequiresInstallGuard(string root, string config) =>
        File.Exists(Path.Combine(root, "Meta/tools-release.json"))
        || DeclaresWorkspace(root)
        || File.Exists(Path.Combine(config, WorkspacePin));

    // Match install-tools: only a source with Lean inputs requires its declared owner.
    private static bool DeclaresWorkspace(string root) =>
        File.Exists(Path.Combine(root, "lake-manifest.json"))
        && File.Exists(Path.Combine(root, ".config/mise/conf.d", WorkspacePin));

    internal static string? Check(string root, string configDirectory, IWorktreeProcessRunner runner,
        out Dictionary<string, string>? pins)
    {
        pins = null;
        try
        {
            var config = Path.GetFullPath(configDirectory);
            var pin = Path.Combine(config, WorkspacePin);
            if (!File.Exists(pin))
                return DeclaresWorkspace(root)
                    ? $"Missing declared Reg workspace pin: {pin}. Run make install-tools"
                    : null;

            var args = new[] { $"MISE_OVERRIDE_CONFIG_FILENAMES={WorkspacePin}",
                $"MISE_CEILING_PATHS={Path.GetDirectoryName(config)}",
                "mise", "-C", config, "which", Program, "--tool", Tool };
            var path = Encoding.UTF8.GetString(Run(runner, "env", args, root)).Trim();
            using var response = JsonDocument.Parse(Run(runner, path, ["check", root], root));
            var selected = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in response.RootElement.EnumerateObject())
            {
                if (entry.Name is not (RegManifestAgreement.OmegaPackageName or InterfacePackage)
                    || entry.Value.ValueKind != JsonValueKind.String
                    || !LeanPinSet.ValidRevision(entry.Value.GetString())
                    || !selected.TryAdd(entry.Name, entry.Value.GetString()!))
                    throw new InvalidOperationException($"invalid {Program} check response");
            }
            pins = selected;
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or TimeoutException or JsonException or InvalidOperationException or ArgumentException)
        {
            return $"Reg workspace check failed: {error.Message}. Run make install-tools";
        }
    }

    internal static string? CheckInterface(string root, IWorktreeProcessRunner runner, string revision, bool prebuilt)
    {
        var executable = Environment.GetEnvironmentVariable("TRURETURING_INTERFACE_INVENTORY") is { Length: > 0 } path
            ? path : InterfaceInventory;
        try
        {
            // Alpha.4 checks Git identity and exact source/configuration bytes before resolving Lake paths.
            var output = prebuilt
                ? Run(runner, "python3", ["-B", Path.Combine(root, "tools/lean-inspector/native.py"), "prebuilt-interface-inventory",
                    executable, root], root)
                : Run(runner, executable, [root], root);
            using var response = JsonDocument.Parse(output);
            if (response.RootElement.GetProperty("revision").GetString() != revision)
                return $"Reg interface inventory selected a different revision than the workspace owner ({revision})";
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or TimeoutException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return $"Reg interface inventory failed: {error.Message}";
        }
    }

    private static byte[] Run(IWorktreeProcessRunner runner, string program, string[] args, string root)
    {
        var result = runner.Run(program, args, root, BoundedProcessRunner.HangDetectionBudget);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"{program} exited {result.ExitCode}: {Encoding.UTF8.GetString(result.StandardError).Trim()}");
        return result.StandardOutput;
    }
}
