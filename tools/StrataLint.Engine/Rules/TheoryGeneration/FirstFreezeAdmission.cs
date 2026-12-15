using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataLint.Runtime;

namespace StrataLint.Engine;

internal static class FirstFreezeAdmission
{
    private sealed record Reply(
        [property: JsonRequired, JsonPropertyName("target")] string Target,
        [property: JsonRequired, JsonPropertyName("finding")] string? Finding);

    internal static Dictionary<RepoPath, string?> Evaluate(
        DeltaRuleContext context, Dictionary<RepoPath, UtilityValidationPhase> phases)
    {
        var decisions = new Dictionary<RepoPath, string?>();
        if (!phases.ContainsValue(UtilityValidationPhase.FirstFreeze)
            || Environment.GetEnvironmentVariable("TRURETURING_NATIVE_FIRST_FREEZE") != "1")
            return decisions;

        var modules = new List<object>();
        var paths = new List<RepoPath>();
        var needGraph = false;
        var report = context.Lean.Report;
        foreach (var (path, phase) in phases)
        {
            if (phase != UtilityValidationPhase.FirstFreeze
                || !context.Current.Files.TryGetValue(path, out var file)
                || !RepositoryRules.TryHeader(file.Text, out var header)) continue;
            _ = UtilitySyntax.TryParse(header.Utility, out var declaration, out _);
            var selected = new HashSet<RepoPath> { path };
            if (declaration is not null)
            {
                foreach (var gid in UtilityDeclarationValidator.DeclarationReferences(declaration))
                    selected.Add(gid.Path);
                needGraph |= declaration.BasisKind == UtilityBasisKind.Consumer;
            }
            var tasks = new List<object>();
            if (declaration?.BasisTarget?.Kind == UtilityTargetKind.Task)
            {
                foreach (var (owner, source) in RepositoryRules.FormalFiles(context.Current))
                    foreach (var code in UtilityDeclarationValidator.TaskDeclarations(source))
                        tasks.Add(new { path = owner.Value, code });
            }

            paths.Add(path);
            modules.Add(new
            {
                target = path.Value,
                inputs = new
                {
                    frozen = false, previous = (string?)null, current = file.Text, tasks,
                    report = selected.Where(report.Files.ContainsKey).Select(key => KeyValuePair.Create(key, report.Files[key])).Select(item => new
                    {
                        path = item.Key.Value, error = item.Value.Error is not null,
                        declarations = item.Value.Declarations.Select(d => new
                        {
                            name = d.Name, kind = d.Kind, included = d.IncludeInStatement, axioms = d.Axioms,
                        }),
                        refutation = item.Value.Refutation is { } evidence ? new
                        {
                            claim = evidence.ClaimGid, result = evidence.ResultGid, closed = evidence.IsClosedNegation,
                        } : null,
                    }),
                },
            });
        }
        if (paths.Count == 0) return decisions;

        var graph = new List<object>();
        if (needGraph)
        {
            foreach (var path in context.Current.Files.Keys.Where(p => LeanClosureValidator.IsManagedLean(p.Value)))
            {
                graph.Add(new
                {
                    path = path.Value, module = LeanImportClosure.ModuleName(path),
                    imports = report.Files.TryGetValue(path, out var row) && row.Error is null
                        ? row.Imports.ToArray() : null,
                });
            }
        }

        var executable = Path.Combine(AppContext.BaseDirectory, "trureturing-lean-deposit");
        if (!File.Exists(executable)) throw new InvalidDataException("missing issued first-freeze utility command");
        var response = BoundedProcessRunner.Run(executable, ["first-freeze-utility"], AppContext.BaseDirectory,
            BoundedProcessRunner.HangDetectionBudget, 4 * 1024 * 1024,
            JsonSerializer.SerializeToUtf8Bytes(new { modules, graph }));
        if (response.ExitCode != 0)
            throw new InvalidDataException("first-freeze utility: " + Encoding.UTF8.GetString(response.StandardError).TrimEnd());
        var replies = JsonSerializer.Deserialize<Reply[]>(response.StandardOutput);
        if (replies is null || replies.Length != paths.Count)
            throw new InvalidDataException("incomplete first-freeze utility decisions");
        for (var i = 0; i < paths.Count; i++)
        {
            var reply = replies[i];
            if (reply is null || reply.Target != paths[i].Value
                || (reply.Finding is { } message && (!message.StartsWith("UTILITY-", StringComparison.Ordinal)
                    || !message.Split(' ').Skip(1).Take(1).SequenceEqual(["module=" + reply.Target])
                    || message.Contains('\n') || message.Contains('\r'))))
                throw new InvalidDataException("mismatched first-freeze utility decision");
            decisions.Add(paths[i], reply.Finding);
        }
        return decisions;
    }
}
