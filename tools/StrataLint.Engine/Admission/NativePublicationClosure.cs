using System.Diagnostics;
using System.Text.Json;

namespace StrataLint.Engine;

public static class NativePublicationClosure
{
    public static AcceptedLeanClosure Validate(
        string program, RepositorySnapshot snapshot, LeanAxiomReport report)
    {
        if (report.IsScoped)
            throw new InvalidOperationException("Publication requires the complete Lean report.");
        var start = new ProcessStartInfo(Path.GetFullPath(program))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("check-publication-closure");
        using var child = new Process { StartInfo = start };
        try
        {
            if (!child.Start())
                throw new InvalidOperationException("Could not start the publication closure checker.");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not start the publication closure checker.", error);
        }

        var receipt = child.StandardOutput.ReadToEndAsync();
        var diagnostic = child.StandardError.ReadToEndAsync();
        var count = 0;
        IOException? writeFailure = null;
        try
        {
            using var input = child.StandardInput.BaseStream;
            foreach (var (path, file) in snapshot.Files)
            {
                if (!LeanClosureValidator.IsReportLean(path.Value))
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
        if (writeFailure is not null || result != FormattableString.Invariant($"accepted {count}\n"))
            throw new InvalidOperationException("Incomplete publication closure acknowledgement.", writeFailure);
        return AcceptedLeanClosure.Create(report);
    }
}
