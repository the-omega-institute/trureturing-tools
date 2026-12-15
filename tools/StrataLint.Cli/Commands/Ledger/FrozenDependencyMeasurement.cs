using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using StrataLint.Engine;
using StrataLint.Runtime;
using Trureturing.Truth;

namespace StrataLint.Cli;

internal static class FrozenDependencyMeasurement
{
    internal delegate IReadOnlySet<RepoPath> Measure(string root, IReadOnlyDictionary<RepoPath, LeanFileReport> reports,
        IDictionary<RepoPath, FrozenStateRecord> records);

    internal static IReadOnlySet<RepoPath> Attach(string root, IReadOnlyDictionary<RepoPath, LeanFileReport> reports,
        IDictionary<RepoPath, FrozenStateRecord> records, string? refreshMeasurer, string? agentRoot = null)
    {
        var mathlibOnly = new HashSet<RepoPath>();
        if (reports.Count == 0) return mathlibOnly;
        agentRoot ??= Environment.GetEnvironmentVariable("TRURETURING_AGENT_SCRIPTS_ROOT");
        var updated = new Dictionary<RepoPath, FrozenStateRecord>();
        if (Environment.GetEnvironmentVariable("TRURETURING_DEPOSIT_MEASUREMENTS") is { Length: > 0 } verifier)
        {
            foreach (var batch in reports.Keys.Chunk(16))
            {
                var expected = batch.ToDictionary(LeanImportClosure.ModuleName, StringComparer.Ordinal);
                ReadIssued(root, verifier, refreshMeasurer, agentRoot, expected, reports, records, updated, mathlibOnly);
            }
            foreach (var (path, record) in updated) records[path] = record;
            return mathlibOnly;
        }
        var command = refreshMeasurer is null
            ? Path.Combine(string.IsNullOrEmpty(agentRoot) ? Path.Combine(root, "build/agent-scripts") : agentRoot,
                "tools/scripts/agent/frozen-dependencies.sh")
            : "measure-dependencies";
        var temporary = Directory.CreateTempSubdirectory("frozen-dependencies-");
        try
        {
            var request = Path.Combine(temporary.FullName, "request.json");
            var output = Path.Combine(temporary.FullName, "response.json");
            foreach (var batch in reports.Keys.Chunk(16))
            {
                var expected = batch.ToDictionary(LeanImportClosure.ModuleName, StringComparer.Ordinal);
                File.WriteAllBytes(request, JsonSerializer.SerializeToUtf8Bytes(expected.Keys));
                File.Delete(output);
                var result = BoundedProcessRunner.Run(refreshMeasurer ?? "/bin/bash",
                    [command, request, output],
                    root, TimeSpan.FromMinutes(20), 1024 * 1024);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"compiled declaration measurement exited {result.ExitCode}\n"
                        + Encoding.UTF8.GetString(result.StandardError) + Encoding.UTF8.GetString(result.StandardOutput));

                using var document = JsonDocument.Parse(File.ReadAllBytes(output));
                foreach (var (path, record) in ReadResponse(document.RootElement, expected, reports, records, mathlibOnly))
                    updated.Add(path, record);
            }
            foreach (var (path, record) in updated) records[path] = record;
            return mathlibOnly;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private sealed record Checked(string module, bool mathlib_only, FrozenDeclaration[] declarations);

    private static void ReadIssued(string root, string verifier, string? refreshMeasurer, string? agentRoot,
        Dictionary<string, RepoPath> expected, IReadOnlyDictionary<RepoPath, LeanFileReport> reports,
        IDictionary<RepoPath, FrozenStateRecord> records, Dictionary<RepoPath, FrozenStateRecord> updated,
        HashSet<RepoPath> mathlibOnly)
    {
        if (!Path.IsPathFullyQualified(verifier))
            throw new FormatException("measurement verifier requires an absolute path");
        var input = expected.Select(pair => new
        {
            module = pair.Key,
            imports = reports[pair.Value].Imports,
            declarations = reports[pair.Value].Declarations.Select(row => new
            {
                nameKey = row.NameKey, kind = row.Kind, includeInStatement = row.IncludeInStatement,
                statementTypeAddress = row.StatementTypeAddress, axioms = row.Axioms,
            }),
        });
        var tool = refreshMeasurer ?? (string.IsNullOrEmpty(agentRoot) ? Path.Combine(root, "build/agent-scripts") : agentRoot);
        var result = BoundedProcessRunner.Run(verifier,
            ["measure-frozen", refreshMeasurer is null ? "--agent-root" : "--pinned", tool],
            root, TimeSpan.FromMinutes(20), Array.MaxLength, JsonSerializer.SerializeToUtf8Bytes(input));
        if (result.ExitCode != 0)
            throw new FormatException(Encoding.UTF8.GetString(result.StandardError));
        foreach (var item in JsonSerializer.Deserialize<Checked[]>(result.StandardOutput)
            ?? throw new FormatException("missing checked measurements"))
        {
            var path = expected[item.module];
            expected.Remove(item.module);
            var record = records[path];
            var measured = item.declarations.ToDictionary(row => row.Identity);
            updated.Add(path, record with
            {
                Declarations = record.Declarations.Select(row => measured[row.Identity]).ToImmutableArray(),
            });
            if (item.mathlib_only) mathlibOnly.Add(path);
        }
        if (expected.Count != 0) throw new FormatException("missing checked measurements");
    }

    private static Dictionary<RepoPath, FrozenStateRecord> ReadResponse(JsonElement response,
        Dictionary<string, RepoPath> expected, IReadOnlyDictionary<RepoPath, LeanFileReport> reports,
        IDictionary<RepoPath, FrozenStateRecord> records, HashSet<RepoPath> mathlibOnly)
    {
        var updated = new Dictionary<RepoPath, FrozenStateRecord>();
        foreach (var module in response.EnumerateArray())
        {
            RequireUniqueProperties(module);
            var name = module.GetProperty("module").GetString();
            if (name is null || !expected.Remove(name, out var path))
                throw new FormatException($"unexpected or duplicate measured module {name}");
            if (!module.TryGetProperty("strictEligible", out var eligibility)
                || eligibility.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException($"compiled declaration measurement requires strictEligible: {name}");
            var strictEligible = eligibility.GetBoolean();
            if (module.TryGetProperty("mathlibOnly", out var reason))
            {
                if (strictEligible || !ValidSelectionPath(reason, name, reports[path].Imports))
                    throw new FormatException($"invalid compiled mathlibOnly path for {name}");
                mathlibOnly.Add(path);
            }
            var declarations = reports[path].Declarations
                .ToDictionary(static declaration => (declaration.NameKey, declaration.Kind));
            var measured = new Dictionary<(string, string), FrozenDeclaration>();
            foreach (var row in module.GetProperty("declarations").EnumerateArray())
            {
                RequireUniqueProperties(row);
                var key = RequiredString(row, "nameKey");
                var kind = RequiredString(row, "kind");
                var included = row.GetProperty("includeInStatement").GetBoolean();
                var axioms = ReadSet(row, "axioms");
                if (!declarations.Remove((key, kind), out var declaration)
                    || declaration.IncludeInStatement != included
                    || !StringComparer.Ordinal.Equals(declaration.StatementTypeAddress, RequiredString(row, "statementTypeAddress"))
                    || !axioms.SequenceEqual(declaration.Axioms.Order(StringComparer.Ordinal)))
                    throw new FormatException($"measured declaration does not match current report: {name}:{key}");

                var hasStrict = row.TryGetProperty("strict_omega", out var strictElement);
                var officialDerivedOnly = row.TryGetProperty("officialDerivedOnly", out var derived);
                if (officialDerivedOnly && (derived.ValueKind != JsonValueKind.True || !strictEligible || !included || hasStrict))
                    throw new FormatException($"invalid officialDerivedOnly measurement: {name}:{key}");
                if (hasStrict != (strictEligible && included && !officialDerivedOnly))
                    throw new FormatException($"strict_omega eligibility does not match measured declaration: {name}:{key}");
                if (!included) continue;
                var strict = hasStrict ? StrictOmegaMeasurement.Read(strictElement) : null;
                measured.Add((key, kind), new(key, kind, ReadSet(row, "libraries"), axioms, strict));
            }
            if (declarations.Count != 0)
                throw new FormatException($"compiled declaration measurement is incomplete: {name}");
            var record = records[path];
            var paired = record with
            {
                Declarations = record.Declarations.Select(declaration => measured[declaration.Identity]).ToImmutableArray(),
            };
            FrozenStateRecord.ValidateDeclarations(paired.Declarations);
            paired.ValidatePairedStatements(reports[path]);
            updated.Add(path, paired);
        }
        if (expected.Count != 0)
            throw new FormatException("compiled declaration measurement is missing modules: " + string.Join(", ", expected.Keys));
        return updated;
    }

    private static bool ValidSelectionPath(JsonElement reason, string module, ImmutableArray<string> imports)
    {
        if (reason.ValueKind != JsonValueKind.Array || reason.GetArrayLength() == 0
            || reason[0].ValueKind != JsonValueKind.String || reason[0].GetString() != module)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in reason.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name
                || name.Split('.').Any(string.IsNullOrWhiteSpace) || name.Any(char.IsControl) || !seen.Add(name))
                return false;
        }
        return reason.GetArrayLength() == 1 || imports.Contains(reason[1].GetString()!, StringComparer.Ordinal);
    }

    private static void RequireUniqueProperties(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Any(property => !names.Add(property.Name)))
            throw new FormatException("compiled declaration measurement requires objects with unique keys");
    }

    private static string RequiredString(JsonElement row, string key) =>
        row.GetProperty(key).GetString() ?? throw new FormatException(key + " must be a string");

    private static ImmutableArray<string> ReadSet(JsonElement row, string key) =>
        row.GetProperty(key).EnumerateArray()
            .Select(item => item.GetString() ?? throw new FormatException(key + " must contain strings"))
            .Order(StringComparer.Ordinal).ToImmutableArray();
}
