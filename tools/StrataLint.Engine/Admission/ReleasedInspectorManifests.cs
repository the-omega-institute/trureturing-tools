using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StrataLint.Runtime;
using Tomlyn;
using Tomlyn.Model;

namespace StrataLint.Engine;

internal static partial class ReleasedInspectorManifests
{
    internal const string Profile = "Meta/inspector-manifests/mise.toml";
    private const string Tool = "http:trureturing-compiled-judge-runtime";

    internal static IReadOnlyDictionary<string, string>? Read(string profile, out string? error)
    {
        error = null;
        try
        {
            var pin = TomlSerializer.Deserialize<TomlTable>(profile);
            if (pin is null || !pin.TryGetValue("tools", out var tools) || tools is not TomlTable catalog
                || !catalog.TryGetValue(Tool, out var entry) || entry is not TomlTable release
                || !release.TryGetValue("version", out var value) || value is not string version
                || !ReleaseVersion().IsMatch(version)
                || !pin.TryGetValue("vars", out var vars) || vars is not TomlTable inputs
                || !inputs.TryGetValue("inspector_inputs_sha256", out var digest) || digest is not string expected
                || !FrozenHashSyntax.IsSha256(expected))
                throw new FormatException("expected the released tool version and inspector_inputs_sha256");

            var where = BoundedProcessRunner.Run("mise", ["--no-config", "where", Tool + "@" + version],
                AppContext.BaseDirectory, BoundedProcessRunner.HangDetectionBudget, 64 * 1024);
            if (where.ExitCode != 0)
                throw new IOException(Encoding.UTF8.GetString(where.StandardError).Trim());
            var directory = Encoding.UTF8.GetString(where.StandardOutput).TrimEnd('\r', '\n');
            if (!Path.IsPathFullyQualified(directory))
                throw new IOException("mise returned an invalid installation directory");

            return ReadInstalled(directory, expected);
        }
        catch (Exception ex) when (ex is FormatException or TomlException or IOException or Win32Exception
            or UnauthorizedAccessException or InvalidOperationException or TimeoutException or ArgumentException)
        {
            error = "REG-MANIFEST-INVALID: cannot read the released inspector inputs: " + ex.Message;
            return null;
        }
    }

    private static Dictionary<string, string> ReadInstalled(string directory, string expected)
    {
        var manifests = new Dictionary<string, string>(StringComparer.Ordinal);
        var records = new StringBuilder();
        var paths = RegManifestAgreement.InspectorWorkspaces.SelectMany(workspace => new[]
            { workspace + "/lake-manifest.json", RegManifestAgreement.InspectorLakefile(workspace) });
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var content = File.ReadAllBytes(Path.Combine(directory, path));
            records.Append(path).Append('\0').Append(Convert.ToHexStringLower(SHA256.HashData(content))).Append('\n');
            if (path.EndsWith("/lake-manifest.json", StringComparison.Ordinal))
                manifests.Add(path, new UTF8Encoding(false, true).GetString(content));
        }
        if ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(records.ToString()))) != expected)
            throw new FormatException("installed inspector inputs differ from inspector_inputs_sha256");
        return manifests;
    }

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z",
        RegexOptions.CultureInvariant)]
    internal static partial Regex ReleaseVersion();
}
