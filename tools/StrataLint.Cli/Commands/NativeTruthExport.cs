using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Scribe;

namespace StrataLint.Cli;

internal static class NativeTruthExport
{
    internal static ImmutableArray<byte> Generate(string executable, RepositorySnapshot snapshot,
        TruthDagProjection graph, ImmutableArray<byte> report, string source, string tree)
    {
        var temporary = Directory.CreateTempSubdirectory("truth-export-");
        try
        {
            _ = FrozenStateCatalog.Load(snapshot);
            var state = Directory.CreateDirectory(Path.Combine(temporary.FullName, "frozen"));
            foreach (var file in snapshot.Files.Values.Where(file => FrozenStatePath.IsUnderRoot(file.Path.Value)))
            {
                var target = Path.Combine(state.FullName, file.Path.Value[FrozenStatePath.Root.Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output = new FileStream(target, FileMode.CreateNew);
                output.Write(file.RawBytes.AsSpan());
            }

            // Frozen node identities use imports parsed from the immutable sources.
            var prerequisites = LeanImportAdjacency.BuildFromSources(snapshot);
            var input = Path.Combine(temporary.FullName, "topology.json");
            using (var topology = File.Create(input))
                JsonSerializer.Serialize(topology, new
                {
                    truth = new
                    {
                        nodes = graph.Nodes.Select(node => new
                        {
                            repo_path = node.RepoPath.Value,
                            state = node.State.ToString().ToLowerInvariant(),
                        }),
                        edges = prerequisites.SelectMany(module => module.Value.Select(dependency => new
                        {
                            dependency = dependency.Value,
                            dependent = module.Key.Value,
                        })),
                    },
                });

            var result = Path.Combine(temporary.FullName, "truth-export.v1.json");
            var start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false, RedirectStandardInput = true };
            foreach (var arg in new[] { state.FullName, input, "-", source, tree, result })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Truth exporter.");
            using (var inputStream = process.StandardInput.BaseStream)
                inputStream.Write(report.AsSpan());
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Truth exporter exited with {process.ExitCode}.");
            return ImmutableArray.Create(File.ReadAllBytes(result));
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not execute the selected Truth exporter.", error);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }
}
