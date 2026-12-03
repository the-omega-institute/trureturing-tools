using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;

namespace StrataLint.FileMap;

internal static class FileMapConformCommand
{
    internal const string Usage =
        "USAGE: StrataLint filemap-conform [--producer-write-set PRODUCER | --scope PATH]";

    internal static FileMapCommandResult Run(
        IReadOnlyList<string> arguments,
        string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var writeSetQuery = arguments.Count == 2
            && arguments[0] == "--producer-write-set"
            && !string.IsNullOrWhiteSpace(arguments[1]);
        var scoped = arguments.Count == 2 && arguments[0] == "--scope" && !string.IsNullOrWhiteSpace(arguments[1]);
        if (arguments.Count != 0 && !writeSetQuery && !scoped)
        {
            return new FileMapCommandResult(2, string.Empty, Usage + "\n");
        }

        try
        {
            if (writeSetQuery)
            {
                var entries = FileMapLoader.LoadRepository(repositoryRoot).Entries;
                var selector = Environment.GetEnvironmentVariable("TRURETURING_FILEMAP_PRODUCER_SELECTOR");
                if (!string.IsNullOrEmpty(selector))
                {
                    return QueryProducer(selector, arguments[1], entries);
                }
                var patterns = entries
                    .Where(entry => string.Equals(
                        entry.ProducedBy,
                        arguments[1],
                        StringComparison.Ordinal))
                    .Where(static entry => entry.RuntimeDisposition.StartsWith(
                        "committed-",
                        StringComparison.Ordinal))
                    .Select(static entry => entry.Pattern)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                return patterns.Length == 0
                    ? new FileMapCommandResult(
                        2,
                        string.Empty,
                        $"INFRASTRUCTURE_FAILURE filemap-conform: producer {arguments[1]} has no committed write set\n")
                    : new FileMapCommandResult(
                        0,
                        string.Concat(patterns.Select(static pattern => pattern + "\n")),
                        string.Empty);
            }

            var scope = scoped ? FileMapInspectionScope.Read(Path.GetFullPath(arguments[1], repositoryRoot)) : null;
            var result = Render(FileMapPolicy.InspectRepository(repositoryRoot, scope: scope));
            return scope is null ? result : result with { Output = DescribeScope(scope) + result.Output };
        }
        catch (Exception exception)
        {
            return new FileMapCommandResult(
                2,
                string.Empty,
                $"INFRASTRUCTURE_FAILURE filemap-conform: {exception.Message}\n");
        }
    }

    private static FileMapCommandResult QueryProducer(string selector, string producer, IEnumerable<FileMapEntry> entries)
    {
        var start = new ProcessStartInfo(selector)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("filemap-producer-write-set");
        start.ArgumentList.Add(producer);
        using var process = Process.Start(start) ?? throw new IOException("cannot start FILEMAP producer selector");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using (var input = process.StandardInput.BaseStream)
        {
            JsonSerializer.Serialize(input, entries.Select(entry => new
            {
                pattern = entry.Pattern,
                produced_by = entry.ProducedBy,
                runtime_disposition = entry.RuntimeDisposition,
            }));
        }
        process.WaitForExit();
        return new FileMapCommandResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    internal static string DescribeScope(FileMapInspectionScope scope) => "FILEMAP_SCOPE "
        + System.Text.Json.JsonSerializer.Serialize(new { scope = scope.Paths is null ? "whole-tree" : "delta",
            paths = scope.Paths?.Length, actors = scope.Actors, inventory = scope.Paths is null || scope.Inventory }) + "\n";

    internal static FileMapCommandResult Render(IReadOnlyList<FileMapFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return new FileMapCommandResult(0, string.Empty, string.Empty);
        }

        var output = new StringBuilder();
        foreach (var finding in findings
            .OrderBy(static item => item.Path, StringComparer.Ordinal)
            .ThenBy(static item => item.Code, StringComparer.Ordinal))
        {
            output.Append(finding.Code);
            output.Append(' ');
            output.Append(finding.Path);
            output.Append(": ");
            output.Append(finding.Message);
            output.Append('\n');
        }

        return new FileMapCommandResult(1, output.ToString(), string.Empty);
    }
}
