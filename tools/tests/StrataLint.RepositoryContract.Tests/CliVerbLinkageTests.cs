using System.Collections.Immutable;
using System.Text.RegularExpressions;
using StrataLint.Cli;
using Tomlyn;
using Tomlyn.Model;

namespace StrataLint.RepositoryContract.Tests;

// 引用完整性(CLAUDE.md 第Ⅵ节「引用必须机械可判,悬空即红」):凡一处工件指向一个 CLI 动词,
// 就必须有机器验证那个动词存在。
//
// 本测试提取 Makefile 与脚本交给 CLI 的动词,并核对 dispatch 表中的注册,
// 以判定引用是否可解析。独立安装时也核对宿主 Make 实际选中的程序和参数。
public sealed class CliVerbLinkageTests
{
    [Fact]
    public void DepositWorkflowInvokesRegisteredFreezeCommands()
    {
        if (SelectedCheckout is { } checkout)
        {
            var packaged = File.ReadAllText(Path.Combine(checkout, "Makefile"))
                .Contains("trureturing-lean-deposit --packaged ", StringComparison.Ordinal);
            var profile = !packaged && File.Exists(Path.Combine(checkout, "Meta", "tools-release.json"))
                ? "Meta/lean-deposit" : "Meta/lean-deposit-standalone";
            AssertMakeInvocation(checkout, "deposit", profile, "trureturing-lean-deposit",
                packaged
                    ? $"/bin/sh -c 'CDPATH= cd \"$1\" && shift && exec /usr/bin/env \"$@\"' env-in-directory \"{checkout}\" trureturing-lean-deposit --packaged \"deposit\" \"$DEPOSIT_BASE\" \"$DEPOSIT_GID\""
                    : $"/usr/bin/env -C \"{checkout}\" trureturing-lean-deposit \"deposit\" \"$DEPOSIT_BASE\" \"$DEPOSIT_GID\"",
                packaged);
        }

        foreach (var verb in new[] { "deposit-header-check", "ledger-frozen", "ledger-align" })
        {
            Assert.Contains(verb, CliApplication.ImplementedCommands);
        }
    }

    private enum CommandProgram
    {
        StrataLint,
        Scribe,
    }

    private readonly record struct VerbInvocation(
        string File,
        int Line,
        string Verb,
        CommandProgram Program);

    [Fact]
    public void EveryCliVerbTheRepositoryInvokesIsImplemented()
    {
        var invocations = CollectInvocations();

        var tools = invocations.Where(call => call.Program == CommandProgram.StrataLint).ToArray();
        Assert.Contains(tools, call => call.File == "tools/Makefile" && call.Verb == "capacity-audit");
        Assert.Equal(2, tools.Count(call =>
            call.File == "tools/scripts/stratalint-selftest.sh" && call.Verb == "selftest"));

        var implemented = new Dictionary<CommandProgram, HashSet<string>>
        {
            [CommandProgram.StrataLint] =
                CliApplication.ImplementedCommands.ToHashSet(StringComparer.Ordinal),
            // 不得引用 Scribe 程序集(依赖方向:Tests→Cli+Engine)。此表为 Scribe 动词
            // 的本侧钉定;Scribe.Tests 有孪生断言钉 ScribeCli.ImplementedCommands 与此表
            // 一致,漂移时两侧必有一红。
            [CommandProgram.Scribe] = new HashSet<string>(StringComparer.Ordinal)
            {
                "content-check", "emit", "filemap", "lean-inputs",
                "resources", "resources release", "resources verify-release", "scripts",
            },
        };
        var dangling = invocations
            .Where(invocation => !implemented[invocation.Program].Contains(invocation.Verb))
            .OrderBy(invocation => invocation.Verb, StringComparer.Ordinal)
            .ThenBy(invocation => invocation.File, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            dangling.Length == 0,
            "these callers name a CLI verb the dispatch table does not implement:\n"
                + string.Join(
                    '\n',
                    dangling.Select(invocation =>
                        $"  {invocation.File}:{invocation.Line}  {invocation.Program}:{invocation.Verb}")));
    }

    [Fact]
    public void ScribeEmissionRemainsVisibleToTheExtractor()
    {
        if (SelectedCheckout is { } checkout)
        {
            AssertMakeInvocation(checkout, "emit", "Meta/scribe-emit", "trureturing-scribe", "trureturing-scribe emit");
        }

        var invocations = CollectInvocations();

        Assert.Contains(invocations, invocation =>
            invocation.File == "tools/scripts/scribe.sh"
            && invocation.Verb == "emit"
            && invocation.Program == CommandProgram.Scribe);
    }

    [Fact]
    public void ReleaseCommandsRemainVisibleToTheExtractor()
    {
        if (SelectedCheckout is { } checkout)
        {
            AssertMakeInvocation(checkout, "scribe-release", null, "trureturing-scribe", "trureturing-scribe release");
        }

        var invocations = CollectInvocations()
            .Where(invocation => invocation.File == "tools/scripts/scribe-release.sh").ToArray();
        Assert.Equal(2, invocations.Length);
        Assert.All(invocations, invocation =>
        {
            Assert.Equal(CommandProgram.Scribe, invocation.Program);
            Assert.Equal("resources", invocation.Verb);
        });
    }

    // `dotnet run --project <cli> --configuration Release -- <verb>` 与
    // `dotnet "$SOME_DLL" <verb>`:动词是 CLI 分隔符之后的第一个 token。
    private static readonly Regex AfterSeparator = new(
        @"(?<![\w-])--\s+(?<verb>[a-z][a-z0-9-]*)",
        RegexOptions.CultureInvariant);

    private static readonly Regex AfterAssembly = new(
        @"dotnet\s+""?\$\{?\w+\}?""?\s+(?<verb>[a-z][a-z0-9-]*)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ThroughForwarder = new(
        @"(?<![\w-])run_cli\s+(?<verb>[a-z][a-z0-9-]*)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ArrayAssignment = new(
        @"^\s*(?:local\s+)?(?<array>[a-z_][a-z0-9_]*)=\(\s*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ForwardedArray = new(
        @"(?<![\w-])run_cli\s+""\$\{(?<array>[a-z_][a-z0-9_]*)\[@\]\}""",
        RegexOptions.CultureInvariant);

    private static ImmutableArray<VerbInvocation> CollectInvocations()
    {
        var root = SelectedCheckout ?? TestRepositoryLayout.FindRoot();
        var builder = ImmutableArray.CreateBuilder<VerbInvocation>();
        foreach (var (relative, physicalLines) in CallerInputs(root))
        {
            var arrays = ArrayLiteralVerbs(physicalLines);
            var projectIsScribe = physicalLines.Any(line => line.StartsWith("PROJECT=", StringComparison.Ordinal)
                && line.Contains("StrataLint.Scribe.csproj", StringComparison.Ordinal));
            foreach (var (line, text) in LogicalLines(physicalLines))
            {
                if (text.TrimStart().StartsWith('#'))
                {
                    continue;
                }

                var namesStrataLint = text.Contains("StrataLint.Cli.csproj", StringComparison.Ordinal)
                    || text.Contains("StrataLint.dll", StringComparison.Ordinal)
                    || (!projectIsScribe
                        && text.Contains("$PROJECT", StringComparison.Ordinal))
                    || text.Contains("$CLI_PROJECT", StringComparison.Ordinal)
                    || text.Contains("$JUDGE_DLL", StringComparison.Ordinal);
                var namesScribe = text.Contains("StrataLint.Scribe.csproj", StringComparison.Ordinal)
                    || text.Contains("$SCRIBE_DLL", StringComparison.Ordinal)
                    || (projectIsScribe
                        && text.Contains("$PROJECT", StringComparison.Ordinal));

                foreach (var (namesProgram, program) in new[]
                         {
                             (namesStrataLint, CommandProgram.StrataLint),
                             (namesScribe, CommandProgram.Scribe),
                         })
                {
                    if (!namesProgram) continue;
                    // 一条命令里可能出现多个 `--` 分隔符:例如 ingest.sh 先用一个把被包装的命令
                    // 交给 report-consumer,CLI 自己的动词在最后一个分隔符之后。取最后一个。
                    var separated = AfterSeparator.Matches(text);
                    if (separated.Count > 0)
                    {
                        builder.Add(new VerbInvocation(
                            relative,
                            line,
                            separated[^1].Groups["verb"].Value,
                            program));
                    }

                    foreach (Match match in AfterAssembly.Matches(text))
                    {
                        builder.Add(new VerbInvocation(
                            relative,
                            line,
                            match.Groups["verb"].Value,
                            program));
                    }
                }

                foreach (Match match in ThroughForwarder.Matches(text))
                {
                    builder.Add(new VerbInvocation(
                        relative,
                        line,
                        match.Groups["verb"].Value,
                        CommandProgram.StrataLint));
                }

                foreach (Match match in ForwardedArray.Matches(text))
                {
                    if (arrays.TryGetValue(match.Groups["array"].Value, out var invocation))
                    {
                        builder.Add(new VerbInvocation(
                            relative,
                            invocation.Line,
                            invocation.Verb,
                            CommandProgram.StrataLint));
                    }
                }
            }
        }

        return builder.ToImmutable();
    }

    private static Dictionary<string, (int Line, string Verb)> ArrayLiteralVerbs(string[] lines)
    {
        var arrays = new Dictionary<string, (int Line, string Verb)>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Length; index++)
        {
            var assignment = ArrayAssignment.Match(lines[index]);
            if (!assignment.Success) continue;
            for (var valueIndex = index + 1; valueIndex < lines.Length; valueIndex++)
            {
                var value = lines[valueIndex].Trim();
                if (value == ")") break;
                var verb = Regex.Match(
                    value,
                    @"^(?<verb>[a-z][a-z0-9-]*)(?:\s|$)",
                    RegexOptions.CultureInvariant);
                if (!verb.Success) continue;
                arrays[assignment.Groups["array"].Value] =
                    (valueIndex + 1, verb.Groups["verb"].Value);
                break;
            }
        }

        return arrays;
    }

    private static string? SelectedCheckout =>
        Environment.GetEnvironmentVariable("TRURETURING_REPOSITORY_CONTRACT_CHECKOUT");

    private static void AssertMakeInvocation(string checkout, string target, string? profile, string tool, string command, bool pinned = false)
    {
        var (code, output, error) = TestProcessRunner.CaptureText("make", ["-n", target],
            checkout, TestBudgets.ScriptProcessHangGuard, 65536);
        Assert.True(code == 0, $"make -n {target} exited {code}: {error}");
        var config = profile is null ? ".config/mise/conf.d/scribe.toml" : Path.Combine(profile, "mise.toml");
        var document = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(Path.Combine(checkout, config)));
        var tools = Assert.IsType<TomlTable>(document!["tools"]);
        var release = Assert.IsType<TomlTable>(tools[$"http:{tool}"]);
        var owner = tool == "trureturing-lean-deposit" ? "lean" : "scribe";
        if (release.TryGetValue("platforms", out var platforms))
        {
            var variants = Assert.IsType<TomlTable>(platforms);
            Assert.NotEmpty(variants);
            Assert.All(variants.Values, variant => AssertIssuedAsset(Assert.IsType<TomlTable>(variant), owner));
        }
        else
        {
            AssertIssuedAsset(release, owner);
        }

        var invocation = profile is null ? "mise exec" : $"mise -C {profile} exec";
        var selector = pinned ? $"\"http:{tool}@$version\"" : $"http:{tool}";
        if (pinned)
            Assert.Contains($"mise --quiet config get --file {profile}/mise.toml 'tools.\"http:{tool}\".version'", output, StringComparison.Ordinal);
        var expected = $"{invocation} {selector} -- {command}";
        Assert.Contains(output.Split('\n'), line =>
            line.Trim() == expected || line.Trim() == $"MISE_ACTIVATE_AGGRESSIVE=1 {expected}");
    }

    private static void AssertIssuedAsset(TomlTable asset, string owner)
    {
        Assert.StartsWith($"https://github.com/the-omega-institute/trureturing-harness-{owner}/releases/download/",
            Assert.IsType<string>(asset["url"]), StringComparison.Ordinal);
        Assert.Matches("^sha256:[0-9a-f]{64}$", Assert.IsType<string>(asset["checksum"]));
    }

    private static IEnumerable<(string File, string[] Lines)> CallerInputs(string root)
    {
        foreach (var file in CallerFiles(root))
        {
            yield return (Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllLines(file));
        }

        // A withdrawn archive has no producer shell files. Keep testing their shipped bytes
        // alongside the selected checkout's own callers. A partial installation stays visible.
        if (SelectedCheckout is null || File.Exists(Path.Combine(root, "tools", "Makefile")) || Directory.Exists(Path.Combine(root, "tools", "scripts")))
        {
            yield break;
        }

        var assembly = typeof(CliVerbLinkageTests).Assembly;
        foreach (var path in assembly.GetManifestResourceNames().Where(path => path.StartsWith("tools/", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(path)!);
            yield return (path, reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n'));
        }
    }

    private static IEnumerable<string> CallerFiles(string root)
    {
        var makefile = Path.Combine(root, "Makefile");
        if (File.Exists(makefile))
        {
            yield return makefile;
        }

        var toolsMakefile = Path.Combine(root, "tools", "Makefile");
        if (File.Exists(toolsMakefile))
        {
            yield return toolsMakefile;
        }

        foreach (var directory in new[]
                 {
                     Path.Combine(root, "tools", "scripts"),
                     Path.Combine(root, ".github", "scripts"),
                 })
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var script in Directory
                         .EnumerateFiles(directory, "*.sh", SearchOption.AllDirectories)
                         .OrderBy(static path => path, StringComparer.Ordinal))
            {
                yield return script;
            }
        }
    }

    // shell 与 make 的续行合并成一条逻辑行,行号保留续行块的首行,便于诊断定位。
    private static IEnumerable<(int Line, string Text)> LogicalLines(string[] lines)
    {
        for (var index = 0; index < lines.Length; index++)
        {
            var first = index;
            var text = lines[index];
            while (text.EndsWith('\\') && index + 1 < lines.Length)
            {
                text = string.Concat(text.AsSpan(0, text.Length - 1), " ", lines[++index].Trim());
            }

            yield return (first + 1, text);
        }
    }

}
