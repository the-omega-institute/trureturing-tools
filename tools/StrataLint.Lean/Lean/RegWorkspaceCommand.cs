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
    internal const string InterfacePackage = "leanInspectorInterface";

    internal static string? Check(string root, string? controller, IWorktreeProcessRunner runner,
        out Dictionary<string, string>? pins)
    {
        pins = null;
        try
        {
            var config = Path.GetFullPath(string.IsNullOrEmpty(controller)
                ? Path.Combine(root, ".config/mise/conf.d")
                : controller);
            if (!File.Exists(Path.Combine(config, "reg-interface.toml"))) return null;

            string[] mise = ["MISE_OVERRIDE_CONFIG_FILENAMES=reg-interface.toml",
                $"MISE_CEILING_PATHS={Path.GetDirectoryName(config)}", "mise", "-C", config];
            var requests = Run(runner, "env", [.. mise, "ls", "--current", "--project", "--json", Tool], root);
            using var configured = JsonDocument.Parse(requests);
            if (configured.RootElement.GetArrayLength() == 0) return null;

            var path = Encoding.UTF8.GetString(
                Run(runner, "env", [.. mise, "which", Program, "--tool", Tool], root)).Trim();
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

    private static byte[] Run(IWorktreeProcessRunner runner, string program, string[] args, string root)
    {
        var result = runner.Run(program, args, root, BoundedProcessRunner.HangDetectionBudget);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"{program} exited {result.ExitCode}: {Encoding.UTF8.GetString(result.StandardError).Trim()}");
        return result.StandardOutput;
    }
}
