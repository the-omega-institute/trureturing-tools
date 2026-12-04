using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

internal static class InstalledScribeProjection
{
    internal static bool Read(string executable, string root, RepositorySnapshot snapshot, RawChangeSet changes) =>
        Read(snapshot, changes, (arguments, input) => BoundedProcessRunner.Run(executable, arguments,
            root, BoundedProcessRunner.HangDetectionBudget, 1024 * 1024, input));

    internal static bool Read(RepositorySnapshot snapshot, RawChangeSet changes,
        Func<string[], byte[], ProcessOutput> run)
    {
        var files = snapshot.Files.Values.ToDictionary(file => file.Path.Value, file =>
        {
            var path = file.Path.Value;
            if (path != ReportProducerScope.InputManifest && path != ReportProducerScope.EngineeringManifest
                && !path.StartsWith("Meta/ReportProducers/", StringComparison.Ordinal))
                return null;
            if (!file.ContentWasRead)
                throw new InvalidDataException("Missing projection snapshot contents: " + path);
            return file.RawBytes.ToArray();
        }, StringComparer.Ordinal);
        var input = JsonSerializer.SerializeToUtf8Bytes(new { files, changes = changes.Paths.Select(path => path.Value) });
        var result = run(["lean-inputs", "--projection-affected", "--snapshot-from", "-"], input);
        if (result.ExitCode != 0)
        {
            var message = Encoding.UTF8.GetString(result.StandardError).TrimEnd();
            throw new InvalidDataException(message.Length != 0 ? message : $"Scribe projection exited {result.ExitCode}.");
        }
        return Encoding.UTF8.GetString(result.StandardOutput).TrimEnd('\r', '\n') switch
        {
            "true" => true,
            "false" => false,
            _ => throw new InvalidDataException("Invalid Scribe projection response."),
        };
    }
}
