using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace StrataLint.Engine;

public static partial class LeanClosureValidator
{
    public static AcceptedLeanClosure ValidatePublication(
        string program, RepositorySnapshot snapshot, LeanAxiomReport report)
    {
        if (report.IsScoped)
            throw new InvalidOperationException("Publication requires the complete Lean report.");
        var count = 0;
        var result = InvokePublicationReader(program, "check-publication-closure", input =>
        {
            foreach (var (path, file) in snapshot.Files)
            {
                if (!IsReportLean(path.Value))
                    continue;
                report.Files.TryGetValue(path, out var row);
                JsonSerializer.Serialize(input, new
                {
                    path = path.Value,
                    present = true,
                    read = !file.RawBytes.IsDefault,
                    report = row is null ? null : new
                    {
                        imports = row.Imports,
                        declarations = row.Declarations.Select(d => new
                        {
                            name = d.Name,
                            name_key = d.NameKey,
                            kind = d.Kind,
                            type_sha256 = d.StatementTypeAddress,
                            statement_id = d.PrecomputedStatementId,
                            axioms = d.Axioms,
                        }),
                    },
                });
                input.WriteByte((byte)'\n');
                count++;
            }
        });
        if (result != FormattableString.Invariant($"accepted {count}\n"))
            throw new InvalidOperationException("Incomplete publication closure acknowledgement.");
        return AcceptedLeanClosure.Create(report);
    }

    public static ImmutableDictionary<RepoPath, TruthState> PublicationStates(
        string program, RepositorySnapshot snapshot, AcceptedLeanClosure closure)
    {
        var paths = snapshot.Files.Keys.Where(path => IsManagedLean(path.Value)).ToArray();
        var result = InvokePublicationReader(program, "project-frozen", input =>
        {
            foreach (var path in paths)
            {
                JsonSerializer.Serialize(input, new
                {
                    path = path.Value,
                    source = snapshot.Files[path].Text,
                    declarations = closure.Report.Files[path].Declarations.Select(d => new
                    {
                        name_key = d.NameKey,
                        kind = d.Kind,
                        statement_id = d.PrecomputedStatementId ?? string.Empty,
                        // State uses every declaration. Statement projection belongs to the exporter.
                        include_in_statement = false,
                        axioms = d.Axioms,
                    }),
                });
                input.WriteByte((byte)'\n');
            }
        });
        return ReadPublicationStates(paths, result);
    }

    internal static ImmutableDictionary<RepoPath, TruthState> ReadPublicationStates(
        IReadOnlyList<RepoPath> paths, string result)
    {
        using var document = JsonDocument.Parse(result);
        var rows = document.RootElement;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != paths.Count)
            throw new InvalidOperationException("Incomplete publication state projection.");
        var states = ImmutableDictionary.CreateBuilder<RepoPath, TruthState>();
        var index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var path = paths[index++];
            if (!row.TryGetProperty("path", out var reported) || !reported.ValueEquals(path.Value)
                || !row.TryGetProperty("state", out var state))
                throw new InvalidOperationException("Unexpected publication state path.");
            states.Add(path, state.GetString() switch
            {
                "Closed" => TruthState.Closed,
                "Open" => TruthState.Open,
                "Tail" => TruthState.Tail,
                _ => throw new InvalidOperationException("Invalid publication state."),
            });
        }
        return states.ToImmutable();
    }

    private static string InvokePublicationReader(string program, string operation, Action<Stream> write)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(program))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(operation);
        using var child = new Process { StartInfo = start };
        try
        {
            if (!child.Start())
                throw new InvalidOperationException($"Could not start the publication closure checker ({operation}).");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException($"Could not start the publication closure checker ({operation}).", error);
        }

        var receipt = child.StandardOutput.ReadToEndAsync();
        var diagnostic = child.StandardError.ReadToEndAsync();
        IOException? writeFailure = null;
        try
        {
            using var input = child.StandardInput.BaseStream;
            write(input);
        }
        catch (IOException error)
        {
            // A rejected early row may close the pipe before later rows are written.
            writeFailure = error;
        }
        finally
        {
            child.WaitForExit();
        }
        var errorText = diagnostic.GetAwaiter().GetResult().Trim();
        var result = receipt.GetAwaiter().GetResult();
        const string prefix = "LEDGER_CLOSURE_INVALID ";
        if (child.ExitCode != 0)
            throw new InvalidOperationException(errorText.StartsWith(prefix, StringComparison.Ordinal)
                ? errorText[prefix.Length..] : $"Publication closure checker exited with {child.ExitCode}.");
        if (writeFailure is not null)
            throw new InvalidOperationException("Incomplete publication closure input.", writeFailure);
        return result;
    }
}
