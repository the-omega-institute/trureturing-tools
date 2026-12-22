using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace StrataLint.Engine;

internal static partial class JudgeSurfaceRevisionScanner
{
    private const string Head = "HEAD";

    // A parseable YAML tree can still be arbitrarily deep; the walk stops here, fail-closed.
    private const int MaximumYamlDepth = 64;

    private const string Suffix =
        " (SL-030, CLAUDE.md rule 19: base data enters the candidate judge through its snapshot reader)";

    // `github.base_ref`, `github.event.pull_request.base.sha` and the bracket spelling
    // `pull_request['base']['sha']` of the same expression (review round 15).
    private static readonly Regex BaseRefIndicator = new(
        @"base_ref|pull_request(\.base\b|\s*\[\s*[""']base[""']\s*\])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Git's own global options (`git [global options] <verb> …`). Options that take a value may
    // carry it as the next word, glued (`-Cdir`) or after `=`; any option outside these two tables
    // fails closed because an unknown option may consume the verb or shift it.
    private static readonly HashSet<string> GlobalOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-C", "-c", "--git-dir", "--work-tree", "--namespace", "--exec-path", "--super-prefix",
        "--config-env", "--attr-source", "--list-cmds",
    };

    private static readonly HashSet<string> GlobalFlags = new(StringComparer.Ordinal)
    {
        "--no-pager", "-p", "--paginate", "-P", "--bare", "--no-replace-objects", "--no-lazy-fetch",
        "--no-optional-locks", "--no-advice", "--literal-pathspecs", "--glob-pathspecs",
        "--noglob-pathspecs", "--icase-pathspecs", "--html-path", "--man-path", "--info-path",
        "--version", "--help",
    };

    private static readonly HashSet<string> Verbs = new(StringComparer.Ordinal)
    {
        "show", "cat-file", "archive", "worktree", "checkout", "checkout-index", "restore", "read-tree",
    };

    internal static bool IsJudgeSurfacePath(string path) =>
        IsActionsPath(path)
        || path.StartsWith("tools/scripts/workflow/", StringComparison.Ordinal);

    private static bool IsActionsPath(string path) =>
        path.StartsWith(".github/", StringComparison.Ordinal)
        || path.StartsWith("tools/ci/workflows/", StringComparison.Ordinal)
        || path.StartsWith("tools/ci/actions/", StringComparison.Ordinal);

    internal static ImmutableArray<string> Scan(string path, string text) =>
        ScanContent(IsActionsPath(path)
            && (path.EndsWith(".yml", StringComparison.Ordinal) || path.EndsWith(".yaml", StringComparison.Ordinal)),
            text);

    internal static ImmutableArray<string> ScanContent(bool yaml, string text)
    {
        var messages = ImmutableArray.CreateBuilder<string>();
        // Any YAML under `.github/**` (workflows and composite actions alike) is read by the same
        // parser family the Actions runner uses; every `run:` scalar is shell and every `ref:`
        // scalar is a checkout input, wherever the YAML structure puts them (review rounds 5–11:
        // a line-oriented reading of YAML missed folding, tags, flow mappings and multi-line
        // scalars one form per round). Everything else on the judge surface is shell, line by line.
        if (yaml)
        {
            ScanYaml(text, messages);
            return messages.ToImmutable();
        }

        messages.AddRange(JudgeShell(1, text));
        return messages.ToImmutable();
    }

    private static void ScanYaml(string text, ImmutableArray<string>.Builder messages)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(text));
        }
        catch (Exception exception) when (exception is YamlException or ArgumentException or InvalidOperationException)
        {
            // YAML the runner would not accept either: judged as it stands, never skipped.
            var line = exception is YamlException yaml ? yaml.Start.Line : 1;
            messages.Add($"line {line}: YAML on the judge surface does not parse ({exception.Message.Trim()}) — fail-closed" + Suffix);
            return;
        }

        var visited = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        if (IssuedCoordinates.Enabled)
        {
            IssuedYaml.Walk(stream, messages, visited);
            return;
        }

        foreach (var document in stream.Documents)
        {
            if (document.RootNode is not null)
            {
                WalkYaml(document.RootNode, messages, visited, 0);
            }
        }
    }

    private static string DepthFinding(YamlNode node) =>
        $"line {node.Start.Line}: YAML nesting deeper than {MaximumYamlDepth} levels is fail-closed" + Suffix;

    private static string NonScalarFinding(YamlNode value, string key) =>
        $"line {value.Start.Line}: a `{key}:` whose value is not a scalar is fail-closed" + Suffix;

    private static string RefFinding(YamlScalarNode reference) =>
        $"line {reference.Start.Line}: a `ref:` naming the protected base "
        + $"'{reference.Value}' is not allowed on the judge surface" + Suffix;

    private static class IssuedYaml
    {
        // Callback ordinals match judge_inputs::YamlStep. The parser owns the
        // nodes, including alias identity. Rust holds only walk continuations.
        private enum Step
        {
            Root, Deep, First, Kind, OpenJob, JobKey, SaveWith, CloseJob, OpenWith, CommandKey,
            CloseWith, OpenMap, Pair, Key, Value, OpenSequence, Item, Close,
            RunScalar, CommandScalar, RefScalar, Pattern, BadRef, BadRun, BadCommand, Style, Shell,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int offset, out nint key);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(int maximumDepth, Exchange exchange);

        private static readonly Lazy<Evaluate> Traverse = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_judge_yaml_v1")));

        internal static void Walk(YamlStream stream, ImmutableArray<string>.Builder messages, HashSet<YamlNode> visited)
        {
            using var documents = stream.Documents.GetEnumerator();
            var iterators = new Stack<IDisposable>();
            YamlNode node = null!;
            YamlNode? with = null;
            var firstLine = 0;
            GCHandle pin = default;
            ExceptionDispatchInfo? failure = null;
            try
            {
                var status = Traverse.Value(MaximumYamlDepth, Respond);
                failure?.Throw();
                if (status != 0 || iterators.Count != 0)
                    throw new InvalidDataException("invalid native judge YAML traversal");
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                while (iterators.TryPop(out var iterator)) iterator.Dispose();
            }

            IEnumerator<KeyValuePair<YamlNode, YamlNode>> Pairs() =>
                (IEnumerator<KeyValuePair<YamlNode, YamlNode>>)iterators.Peek();

            YamlNode Value() => Pairs().Current.Value;

            int Respond(Step step, int offset, out nint key)
            {
                key = 0;
                if (failure is not null) return -1;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    switch (step)
                    {
                        case Step.Root:
                            if (!documents.MoveNext()) return 0;
                            node = documents.Current.RootNode;
                            return node is null ? 1 : 2;
                        case Step.Deep:
                            messages.Add(DepthFinding(node));
                            break;
                        case Step.First: return visited.Add(node) ? 1 : 0;
                        case Step.Kind: return node switch { YamlMappingNode => 1, YamlSequenceNode => 2, _ => 0 };
                        case Step.OpenJob:
                            with = null;
                            goto case Step.OpenMap;
                        case Step.OpenMap:
                            iterators.Push(((YamlMappingNode)node).Children.GetEnumerator());
                            break;
                        case Step.JobKey:
                        case Step.CommandKey:
                        case Step.Pair:
                            var pairs = Pairs();
                            if (!pairs.MoveNext()) return 0;
                            var name = (pairs.Current.Key as YamlScalarNode)?.Value ?? string.Empty;
                            pin = GCHandle.Alloc(name, GCHandleType.Pinned);
                            key = pin.AddrOfPinnedObject();
                            return name.Length;
                        case Step.SaveWith:
                            with = Value();
                            break;
                        case Step.OpenWith:
                            if (with is not YamlMappingNode inputs) return 0;
                            iterators.Push(inputs.Children.GetEnumerator());
                            return 1;
                        case Step.CloseJob:
                        case Step.CloseWith:
                        case Step.Close:
                            iterators.Pop().Dispose();
                            break;
                        case Step.Key: node = Pairs().Current.Key; break;
                        case Step.Value: node = Value(); break;
                        case Step.OpenSequence:
                            iterators.Push(((YamlSequenceNode)node).Children.GetEnumerator());
                            break;
                        case Step.Item:
                            var items = (IEnumerator<YamlNode>)iterators.Peek();
                            if (!items.MoveNext()) return 0;
                            node = items.Current;
                            return 1;
                        case Step.RunScalar:
                        case Step.CommandScalar:
                        case Step.RefScalar: return Value() is YamlScalarNode ? 1 : 0;
                        case Step.Pattern:
                            return BaseRefIndicator.IsMatch(((YamlScalarNode)Value()).Value ?? string.Empty) ? 1 : 0;
                        case Step.BadRef: messages.Add(RefFinding((YamlScalarNode)Value())); break;
                        case Step.BadRun: messages.Add(NonScalarFinding(Value(), "run")); break;
                        case Step.BadCommand: messages.Add(NonScalarFinding(Value(), "with.command")); break;
                        case Step.Style:
                            var scalar = (YamlScalarNode)Value();
                            firstLine = (int)scalar.Start.Line;
                            return (int)scalar.Style;
                        case Step.Shell:
                            messages.AddRange(JudgeShell(firstLine + offset, ((YamlScalarNode)Value()).Value ?? string.Empty));
                            break;
                        default: throw new InvalidDataException("invalid native judge YAML query");
                    }
                    return 0;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }

    private static void WalkYaml(YamlNode node, ImmutableArray<string>.Builder messages, HashSet<YamlNode> visited, int depth)
    {
        if (depth > MaximumYamlDepth)
        {
            messages.Add(DepthFinding(node));
            return;
        }

        // Aliases resolve to the anchored node itself; visiting it once is enough and keeps a
        // self-referential document finite.
        if (!visited.Add(node))
        {
            return;
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                ScanReusableJobCommand(mapping, messages);
                foreach (var (key, value) in mapping.Children)
                {
                    if (key is YamlScalarNode { Value: "run" })
                    {
                        if (value is YamlScalarNode run)
                        {
                            // A block scalar's content starts on the line after its `|` / `>`
                            // indicator; a flow scalar starts on the key's line.
                            var firstLine = (int)run.Start.Line + (run.Style is ScalarStyle.Literal or ScalarStyle.Folded ? 1 : 0);
                            messages.AddRange(JudgeShell(firstLine, run.Value ?? string.Empty));
                        }
                        else
                        {
                            messages.Add(NonScalarFinding(value, "run"));
                        }

                        continue;
                    }

                    if (key is YamlScalarNode { Value: "ref" } && value is YamlScalarNode reference)
                    {
                        // Deliberately over-match: any `ref:` naming the protected base, whether or
                        // not it sits under `actions/checkout`; a visible Block beats a silent miss.
                        if (BaseRefIndicator.IsMatch(reference.Value ?? string.Empty))
                        {
                            messages.Add(RefFinding(reference));
                        }

                        continue;
                    }

                    WalkYaml(key, messages, visited, depth + 1);
                    WalkYaml(value, messages, visited, depth + 1);
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    WalkYaml(child, messages, visited, depth + 1);
                }

                break;
        }
    }

    private static void ScanReusableJobCommand(
        YamlMappingNode mapping,
        ImmutableArray<string>.Builder messages)
    {
        // Reusable workflow jobs carry their shell in `with.command`; inspect that scalar only
        // when the same mapping is a job invocation (`uses:`). Workflow resolution is deliberately
        // out of scope: the command is judged where it appears.
        var hasUses = false;
        YamlNode? with = null;
        foreach (var (key, value) in mapping.Children)
        {
            if (key is not YamlScalarNode scalarKey)
            {
                continue;
            }

            if (scalarKey.Value == "uses")
            {
                hasUses = true;
            }
            else if (scalarKey.Value == "with")
            {
                with = value;
            }
        }

        if (!hasUses || with is not YamlMappingNode withMapping)
        {
            return;
        }

        foreach (var (key, value) in withMapping.Children)
        {
            if (key is not YamlScalarNode { Value: "command" })
            {
                continue;
            }

            if (value is YamlScalarNode command)
            {
                var firstLine = (int)command.Start.Line
                    + (command.Style is ScalarStyle.Literal or ScalarStyle.Folded ? 1 : 0);
                messages.AddRange(JudgeShell(firstLine, command.Value ?? string.Empty));
            }
            else
            {
                messages.Add(NonScalarFinding(value, "with.command"));
            }
        }
    }

    // `firstLine` is where the text starts in its file (1 for a script, the scalar's start line for
    // YAML); every command carries its own line within the text, so the diagnostic points at it.
    private static IEnumerable<string> JudgeShell(int firstLine, string shell)
    {
        var lexed = JudgeSurfaceShellLexer.Commands(shell.ReplaceLineEndings("\n"));
        if (lexed.Truncated)
        {
            yield return $"line {firstLine}: shell nesting deeper than {JudgeSurfaceShellLexer.MaximumDepth} levels is fail-closed" + Suffix;
        }

        foreach (var command in lexed.Commands)
        {
            var reason = JudgeCommand(command.Words, out var verb);
            if (reason is not null)
            {
                yield return $"line {firstLine + command.Line - 1}: git {verb} {reason}; only HEAD may be materialized on the judge surface" + Suffix;
            }
        }
    }

    private static string? JudgeCommand(ImmutableArray<string> words, out string verb)
    {
        verb = string.Empty;
        if (IssuedCoordinates.Enabled)
        {
            var action = IssuedCommand.Select(words, out var selected);
            if (action == Dispatch.Ignore) return null;
            if (action == Dispatch.UnknownOption) return UnknownOption(words[selected], out verb);
            verb = words[selected];
            return action == Dispatch.DynamicVerb ? DynamicVerbReason : JudgeVerb(verb, words[(selected + 1)..].ToArray());
        }

        // `X=1 git …`, `! git …`: assignment prefixes and negation do not change what runs.
        var first = 0;
        while (first < words.Length)
        {
            var word = words[first];
            if (word == "!" || IsAssignmentWord(word))
            {
                first++;
                continue;
            }

            if (word == "time")
            {
                // `time [-p] [--] cmd` (review round 8: `time -p git show …`).
                first++;
                while (first < words.Length && words[first].StartsWith('-'))
                {
                    first++;
                }

                continue;
            }

            if (word == "coproc")
            {
                // `coproc [NAME] cmd`: an optional coprocess name precedes the command.
                first++;
                if (first + 1 < words.Length && !IsGit(words[first]) && !words[first].StartsWith('-'))
                {
                    first++;
                }

                continue;
            }

            if (CommandPrefixKeywords.Contains(word))
            {
                first++;
                continue;
            }

            break;
        }

        if (first >= words.Length)
        {
            return null;
        }

        // A dynamic command word (`$GIT`, `"$(command -v git)"`) is judged as git when a managed
        // verb follows it; followed by anything else it is out of class (`${X}` expansions are
        // declared unsupported). Measured on the real judge surface before choosing this: the
        // dynamic command words there (`"$HOME/.elan/bin/lake" --version`, …) are never followed
        // by a managed verb, so no real line is misjudged (review round 14).
        var dynamicCommand = !IsGit(words[first]) && words[first].Contains('$');
        if (!IsGit(words[first]) && !dynamicCommand)
        {
            return null;
        }

        var index = first + 1;
        while (index < words.Length && words[index].StartsWith('-'))
        {
            var option = words[index];
            if (GlobalFlags.Contains(option))
            {
                index++;
                continue;
            }

            if (GlobalOptionsWithValue.Contains(option))
            {
                index += 2;
                continue;
            }

            var separator = option.IndexOf('=', StringComparison.Ordinal);
            var name = separator > 0 ? option[..separator] : option;
            if (GlobalOptionsWithValue.Contains(name)
                || (option.Length > 2 && GlobalOptionsWithValue.Contains(option[..2])))
            {
                index++;
                continue;
            }

            if (dynamicCommand)
            {
                // `"$gate" --candidate …`, `[[ "$rc" -ne 0 ]]`: a dynamic command word followed by
                // something that is not git's option grammar is not git (review round 15: this
                // branch fired 13 times on the real judge surface before the verb was even looked
                // for).
                return null;
            }

            return UnknownOption(option, out verb);
        }

        if (index >= words.Length)
        {
            return null;
        }

        if (!dynamicCommand && words[index].Contains('$'))
        {
            // `git $(printf show) HEAD^1:p`: the verb itself is dynamic (review round 14).
            verb = words[index];
            return DynamicVerbReason;
        }

        if (!Verbs.Contains(words[index]))
        {
            return null;
        }

        verb = words[index];
        return JudgeVerb(verb, words[(index + 1)..].ToArray());
    }

    private const string DynamicVerbReason = "verb of unknown provenance (fail-closed)";

    private static string UnknownOption(string option, out string verb)
    {
        verb = "(global options)";
        return $"option '{option}' is not in the closed global option table (fail-closed)";
    }

    // Ordinals match judge_inputs. Only the selected verb's arguments go to JudgeVerb.
    private enum Dispatch { Ignore, UnknownOption, DynamicVerb, Managed }

    private static class IssuedCommand
    {
        private enum Query { Word, Keyword, Flag, Value, Name, Glued, Verb }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Query query, int index, int length, out nint data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate Dispatch Evaluate(int count, Exchange exchange, out int selected);

        private static readonly Lazy<Evaluate> Choose = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_judge_command_v1")));

        internal static Dispatch Select(ImmutableArray<string> words, out int selected)
        {
            GCHandle pin = default;
            ExceptionDispatchInfo? failure = null;
            try
            {
                var action = Choose.Value(words.Length, Respond, out selected);
                failure?.Throw();
                if (action == Dispatch.Ignore && (uint)selected <= (uint)words.Length) return action;
                if (action is Dispatch.UnknownOption or Dispatch.DynamicVerb or Dispatch.Managed
                    && (uint)selected < (uint)words.Length) return action;
                throw new InvalidDataException("invalid native judge command result");
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }

            int Respond(Query query, int index, int length, out nint data)
            {
                data = 0;
                if (failure is not null) return -1;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    var word = words[index];
                    if (query == Query.Word)
                    {
                        var size = word.Length;
                        pin = GCHandle.Alloc(word, GCHandleType.Pinned);
                        data = pin.AddrOfPinnedObject();
                        return size;
                    }

                    var hit = query switch
                    {
                        Query.Keyword => CommandPrefixKeywords.Contains(word),
                        Query.Flag => GlobalFlags.Contains(word),
                        Query.Value => GlobalOptionsWithValue.Contains(word),
                        Query.Name or Query.Glued => GlobalOptionsWithValue.Contains(word[..length]),
                        Query.Verb => Verbs.Contains(word),
                        _ => throw new InvalidDataException("invalid native judge command query"),
                    };
                    return hit ? 1 : 0;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }

    // Shell control keywords that prefix a simple command without changing what runs
    // (review round 7: `if git show HEAD^1:… >/dev/null; then :; fi`).
    private static readonly HashSet<string> CommandPrefixKeywords = new(StringComparer.Ordinal)
    {
        "if", "then", "elif", "else", "while", "until", "do",
    };

    private static bool IsGit(string word) =>
        word == "git" || word.EndsWith("/git", StringComparison.Ordinal);

    private static bool IsAssignmentWord(string word)
    {
        var equals = word.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            return false;
        }

        for (var index = 0; index < equals; index++)
        {
            var character = word[index];
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_') || (index == 0 && char.IsAsciiDigit(character)))
            {
                return false;
            }
        }

        return true;
    }
}
