using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;
using StrataLint.Scribe;
using Trureturing.Truth;

namespace StrataLint.Cli;

internal static class NativeTruthExport
{
    internal static byte[] Projection(string executable, string operation, byte[] request)
    {
        try
        {
            var result = BoundedProcessRunner.Run(Path.GetFullPath(executable), [operation], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, 64 * 1024 * 1024, request);
            if (result.ExitCode != 0)
            {
                var error = System.Text.Encoding.UTF8.GetString(result.StandardError).TrimEnd();
                const string prefix = "truth-export: ";
                throw new FormatException(error.StartsWith(prefix, StringComparison.Ordinal)
                    ? error[prefix.Length..] : $"Truth {operation} exited with {result.ExitCode}: {error}");
            }
            return result.StandardOutput;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException($"Could not execute the selected Truth {operation} command.", error);
        }
    }

    internal static string ContentDigest(string executable, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> hashes,
        IEnumerable<string> documents)
    {
        var generated = GeneratedArtifactInventory.Create(documents).Select(a => a.Path).ToHashSet(StringComparer.Ordinal);
        var rows = hashes.Select(pair => new object[] { pair.Key, generated.Contains(pair.Key), Convert.ToHexStringLower(pair.Value.Span) });
        try
        {
            var result = BoundedProcessRunner.Run(Path.GetFullPath(executable), ["graph-digest"], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, 65536, JsonSerializer.SerializeToUtf8Bytes(rows));
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Truth graph digest exited with {result.ExitCode}.");
            var digest = System.Text.Encoding.UTF8.GetString(result.StandardOutput);
            TruthExportValidation.RequireSha256Id(digest, "content_digest");
            return digest;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not execute the selected Truth graph digest.", error);
        }
    }

    internal static ImmutableArray<byte> Graph(string executable, TruthGraphExportModel graph,
        TruthExportModel export, IReadOnlyDictionary<string, TruthGraphNode>? reused)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            graph = TruthGraphJsonWriter.Projection(graph),
            declarations = export.Nodes.ToDictionary(n => n.RepoPath, n => n.Declarations, StringComparer.Ordinal),
            reused = reused ?? new Dictionary<string, TruthGraphNode>(StringComparer.Ordinal),
        });
        try
        {
            var result = BoundedProcessRunner.Run(Path.GetFullPath(executable), ["graph"], AppContext.BaseDirectory,
                BoundedProcessRunner.HangDetectionBudget, int.MaxValue, input);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Truth graph writer exited with {result.ExitCode}.");
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(result.StandardOutput);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not execute the selected Truth graph writer.", error);
        }
    }

    internal static string WriteBundle(string executable, string output, TruthReleaseBundleInput bundle, Stream report)
    {
        var snapshot = SourceSnapshotJsonWriter.Write(bundle.SourceSnapshot);
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
        };
        start.ArgumentList.Add("bundle");
        start.ArgumentList.Add(Path.GetFullPath(output));
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Truth bundle writer.");
            try
            {
                using var stream = process.StandardInput.BaseStream;
                JsonSerializer.Serialize(stream, new
                {
                    source_commit = bundle.Source.SourceCommit,
                    source_tree = bundle.Source.SourceTree,
                    producer_commit = bundle.Producer.PackageCommit,
                    @protected = bundle.Trust.CommitOnProtectedDev,
                    checks = bundle.Trust.RequiredChecks.Select(check => new { name = check.Name, conclusion = check.Conclusion }),
                    produced_at = bundle.ProducedAt,
                    lengths = new long[] { snapshot.Length, bundle.TruthGraphBytes.Length, bundle.TruthExportBytes.Length,
                        bundle.BlueprintIndexBytes.Length, report.Length - report.Position },
                });
                stream.WriteByte((byte)'\n');
                stream.Write(snapshot.AsSpan());
                stream.Write(bundle.TruthGraphBytes.AsSpan());
                stream.Write(bundle.TruthExportBytes.AsSpan());
                stream.Write(bundle.BlueprintIndexBytes.AsSpan());
                report.CopyTo(stream);
            }
            finally
            {
                process.WaitForExit();
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Truth bundle writer exited with {process.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException("Could not execute the selected Truth bundle writer.", error);
        }

        var reference = TruthReleasePublicationReader.Read(
            File.ReadAllBytes(Path.Combine(output, TruthReleaseBundleWriter.PublicationFileName)));
        if (reference.SourceCommit != bundle.Source.SourceCommit || reference.SourceTree != bundle.Source.SourceTree
            || reference.ProducerCommit != bundle.Producer.PackageCommit
            || reference.ReleaseDigest != Sha256Sums.ReleaseDigest(File.ReadAllBytes(Path.Combine(output, TruthReleaseBundleWriter.Sha256SumsFileName))))
            throw new FormatException("Truth bundle writer returned a different release.");
        return reference.ReleaseDigest;
    }

    internal static ImmutableArray<byte> Generate(string executable, RepositorySnapshot snapshot,
        TruthDagProjection graph, Stream report, string source, string tree)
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
                report.CopyTo(inputStream);
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Truth exporter exited with {process.ExitCode}.");
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(result));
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
