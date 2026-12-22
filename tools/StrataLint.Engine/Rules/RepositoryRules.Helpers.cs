using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    private static bool ImportAllowed(string source, string target)
    {
        if (source == "Trureturing.lean")
        {
            return target.StartsWith("D5/", StringComparison.Ordinal)
                && !target.Contains("/X_Frontier/", StringComparison.Ordinal);
        }

        var sourceParts = source.Split('/');
        var targetParts = target.Split('/');
        if (sourceParts.Length < 3 || targetParts.Length < 3)
        {
            return false;
        }

        var sourceZone = sourceParts[1];
        var targetZone = targetParts[1];
        if (sourceZone == "X_Frontier") return true;
        if (targetZone == "X_Frontier") return false;
        if (IsStratum(sourceZone))
        {
            // Strata build up on the registered-assumption foundation: content that
            // carries a classical theorem via AxiomDebt must import X_Assumptions.
            return (IsStratum(targetZone) && targetZone[1] <= sourceZone[1])
                || targetZone == "X_Assumptions";
        }

        return sourceZone switch
        {
            // X_Assumptions is the foundation (imports only external Mathlib, nothing
            // in-repo); keeping it a sink makes the import partial order acyclic.
            "X_Assumptions" => false,
            "X_Certificates" => IsStratum(targetZone) || targetZone == "X_Assumptions",
            _ => false,
        };
    }

    private static bool IsStratum(string value) => value is "S0" or "S1" or "S2" or "S3" or "S4";

    private static bool IsStatusScope(string path) =>
        IssuedCoordinates.Enabled ? IssuedBadges.InScope(path) : path.StartsWith(
            new[] { "D5/", "Blueprint/", "Evidence/", "Library/", "Papers/", "Chronicle/" },
            StringComparison.Ordinal);

    private static class IssuedBadges
    {
        private enum Step { Path, Text, Emit }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int Scope(string path, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(int count, Exchange exchange);

        private static readonly Lazy<Scope> Select = new(() => Load<Scope>("trureturing_status_scope_v1"));
        private static readonly Lazy<Evaluate> Rule = new(() => Load<Evaluate>("trureturing_status_badges_v1"));

        private static T Load<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")), name));

        internal static bool InScope(string path) => Select.Value(path, path.Length) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native status scope result"),
        };

        internal static ImmutableArray<RuleFinding> Findings(CurrentRuleContext context)
        {
            var files = context.Current.Files.ToArray();
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            try
            {
                var result = Rule.Value(files.Length, Respond);
                failure?.Throw();
                if (result != 0)
                    throw new InvalidDataException("invalid native status badge result");
                return findings.ToImmutable();
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }

            // Rust requests Text only after matching the dictionary key. Keep
            // the original lazy decoder and hold a single pin between callbacks.
            int Respond(Step step, int index, out nint value)
            {
                value = 0;
                if (failure is not null) return -1;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    var (path, file) = files[index];
                    if (step == Step.Emit)
                    {
                        findings.Add(new RuleFinding(path.Value, "hand-written status badge is forbidden"));
                        return 0;
                    }
                    var text = step switch
                    {
                        Step.Path => path.Value,
                        Step.Text => file.Text,
                        _ => throw new InvalidDataException("invalid native status badge field"),
                    };
                    pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                    value = pin.AddrOfPinnedObject();
                    return text.Length;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }

    internal static IEnumerable<(RepoPath Path, RepositoryFile File)> FormalFiles(RepositorySnapshot snapshot) =>
        snapshot.Files
            .Where(static item => item.Key.Value.StartsWith("D5/", StringComparison.Ordinal)
                && item.Key.Value.EndsWith(".lean", StringComparison.Ordinal))
            .Select(static item => (item.Key, item.Value));

    internal static IEnumerable<(RepoPath Path, RepositoryFile File)> FormalFiles(
        RepositorySnapshot snapshot, LeanAxiomReport report) =>
        report.IsScoped ? report.Files.Keys
            .Where(path => path.Value.StartsWith("D5/", StringComparison.Ordinal)
                && path.Value.EndsWith(".lean", StringComparison.Ordinal))
            .Select(path => (path, snapshot.Files[path])) : FormalFiles(snapshot);

    private static readonly UTF8Encoding HeaderUtf8 = new(false, true);

    internal static bool TryHeader(RepositoryFile file, out HeaderData header)
    {
        if (!file.TextIsRawUtf8)
        {
            return TryHeader(file.Text, out header);
        }

        // The canonical pattern needs six lines, or seven with utility. Include
        // complete lines to preserve greedy digest matching and its final newline.
        var bytes = file.RawBytes.AsSpan();
        var length = 0;
        for (var line = 0; line < 7; line++)
        {
            var lineStart = length;
            var newline = bytes[length..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                length = bytes.Length;
                break;
            }

            length += newline + 1;
            if (line == 5 && !bytes[lineStart..].StartsWith("   utility: "u8))
            {
                break;
            }
        }

        return TryHeader(HeaderUtf8.GetString(bytes[..length]), out header);
    }

    internal static bool TryHeader(string text, out HeaderData header)
        => TryHeader(HeaderPattern.Match(text), out header);

    // Only the protected baseline may contain a wrapped list of canonical anchors.
    internal static bool TryHeaderWithWrappedAnchors(string text, out HeaderData header) =>
        TryHeader(WrappedAnchorsHeaderPattern.Match(text), out header)
        && header.Anchors.All(anchor => Anchor.TryParseCanonical(anchor) is AnchorParseResult.Parsed);

    private static bool TryHeader(Match match, out HeaderData header)
    {
        if (!match.Success || string.IsNullOrWhiteSpace(match.Groups["digest"].Value))
        {
            header = HeaderData.Empty;
            return false;
        }

        header = new HeaderData(
            match.Groups["gid"].Value.Trim(),
            match.Groups["generality"].Value,
            match.Groups["mirrorB"].Value.Trim(),
            match.Groups["mirrorE"].Value.Trim(),
            match.Groups["anchors"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            match.Groups["utility"].Success ? match.Groups["utility"].Value : null)
        {
            BodyOffset = match.Length,
        };
        return true;
    }

    private static void ValidateMirror(
        string source,
        string label,
        string value,
        string prefix,
        RepositorySnapshot snapshot,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        if (value.StartsWith("none(waiver:", StringComparison.Ordinal) && value.EndsWith(')'))
        {
            if (string.IsNullOrWhiteSpace(value["none(waiver:".Length..^1]))
            {
                findings.Add(new RuleFinding(source, $"{label} waiver has no reason"));
            }

            return;
        }

        if (!value.StartsWith(prefix, StringComparison.Ordinal) || !Gid.TryParse(value, out var gid))
        {
            findings.Add(new RuleFinding(source, $"{label} must be a full GID or explicit waiver"));
            return;
        }

        if (!snapshot.TryGetFile(gid.Path.Value, out _))
        {
            var kind = label == "mirror-E" ? "evidence mirror" : "mirror";
            findings.Add(new RuleFinding(source, $"missing {kind} {gid.Path.Value}"));
        }
    }

    private static class IssuedMirrors
    {
        private enum Field { Next, Header, Blueprint, Evidence, Parse, Present }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Get(Field field, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Emit(nint message, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Get get, Emit emit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_mirror_checks_v1")));

        internal static ImmutableArray<RuleFinding> Read(RepositorySnapshot snapshot)
        {
            using var files = FormalFiles(snapshot).GetEnumerator();
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            var header = HeaderData.Empty;
            string? address = null;
            string? path = null;
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = Rule.Value(GetField, Add);
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native mirror result");
            return findings.ToImmutable();

            // Parse only the requested field of the current header. The shared
            // parsers and the snapshot retain their normal exception boundaries.
            int GetField(Field field, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    string text;
                    switch (field)
                    {
                        case Field.Next: return files.MoveNext() ? 1 : 0;
                        case Field.Header: return TryHeader(files.Current.File.Text, out header) ? 1 : 0;
                        case Field.Blueprint: text = address = header.MirrorB; break;
                        case Field.Evidence: text = address = header.MirrorE; break;
                        case Field.Parse:
                            if (!Gid.TryParse(address, out var gid)) return -1;
                            text = path = gid.Path.Value;
                            break;
                        case Field.Present: return snapshot.TryGetFile(path!, out _) ? 1 : 0;
                        default: throw new InvalidDataException("invalid native mirror field");
                    }
                    pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                    value = pin.AddrOfPinnedObject();
                    return text.Length;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }

            int Add(nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    findings.Add(new RuleFinding(files.Current.Path.Value, Marshal.PtrToStringUni(message, length)));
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

    private static class IssuedHeaders
    {
        private enum Field { Path, Header, Gid, Parse }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Get(Field field, int index, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Emit(int index, nint message, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(int count, Get get, Emit emit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_canonical_headers_v1")));

        internal static ImmutableArray<RuleFinding> Read(RepositorySnapshot snapshot)
        {
            var files = FormalFiles(snapshot).ToArray();
            var headers = new HeaderData?[files.Length];
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = Rule.Value(files.Length, GetField, Add);
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }

            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native canonical header result");
            return findings.ToImmutable();

            int GetField(Field field, int index, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if ((uint)index >= (uint)files.Length)
                        throw new InvalidDataException("invalid native canonical header index");
                    if (pin.IsAllocated) pin.Free();
                    switch (field)
                    {
                        case Field.Path:
                            return Pin(files[index].Path.Value, out value);
                        case Field.Header:
                            if (!TryHeader(files[index].File, out var parsedHeader))
                            {
                                headers[index] = null;
                                return 0;
                            }

                            headers[index] = parsedHeader;
                            return 1;
                        case Field.Gid:
                            return headers[index] is { } gidHeader
                                ? Pin(gidHeader.Gid, out value)
                                : -1;
                        case Field.Parse:
                            return headers[index] is { } parseHeader
                                ? (Gid.TryParse(parseHeader.Gid, out _) ? 1 : 0)
                                : -1;
                        default:
                            throw new InvalidDataException("invalid native canonical header field");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }

            int Pin(string text, out nint value)
            {
                pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                value = pin.AddrOfPinnedObject();
                return text.Length;
            }

            int Add(int index, nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    if ((uint)index >= (uint)files.Length || length < 0)
                        throw new InvalidDataException("invalid native canonical header finding");
                    findings.Add(new RuleFinding(
                        files[index].Path.Value,
                        Marshal.PtrToStringUni(message, length)
                            ?? throw new InvalidDataException("native canonical header message is null")));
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

    private static class IssuedGenerality
    {
        private enum Field { Path, Header, Report, Import }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Get(Field field, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Emit(int source, nint message, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Get get, Emit? emit);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_generality_v1")));

        internal static bool AppliesTo(RepositoryFile artifact) => Run(artifact, null, null) == 1;

        internal static ImmutableArray<RuleFinding> Findings(CurrentRuleContext context)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            Run(null, context, findings);
            return findings.ToImmutable();
        }

        private static int Run(RepositoryFile? artifact, CurrentRuleContext? context,
            ImmutableArray<RuleFinding>.Builder? findings)
        {
            var report = context?.Lean.Report;
            using var files = context is null ? null : FormalFiles(context.Current, report!).GetEnumerator();
            var paths = new List<string>();
            IEnumerator<KeyValuePair<RepoPath, LeanFileReport>>? rows = null;
            IEnumerator<string>? imports = null;
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = Rule.Value(Read, findings is null ? null : Add);
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                imports?.Dispose();
                rows?.Dispose();
            }
            failure?.Throw();
            if (status != 0 && !(findings is null && status == 1))
                throw new InvalidDataException("invalid native generality result");
            return status;

            // The scope predicate reads Text. The current rule uses the
            // RepositoryFile overload and the shared scoped file enumeration.
            int Read(Field field, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    string text;
                    switch (field)
                    {
                        case Field.Path when files is null:
                            text = artifact!.Path.Value;
                            break;
                        case Field.Path:
                            if (!files.MoveNext()) return -1;
                            text = files.Current.Path.Value;
                            paths.Add(text);
                            break;
                        case Field.Header:
                            HeaderData header;
                            var parsed = files is null ? TryHeader(artifact!.Text, out header)
                                : TryHeader(files.Current.File, out header);
                            return parsed ? header.Generality[0] : 0;
                        case Field.Report:
                            rows ??= report!.Files.AsEnumerable().GetEnumerator();
                            if (!rows.MoveNext()) return -1;
                            text = rows.Current.Key.Value;
                            // The original LINQ reader enumerates through IEnumerable,
                            // including its exception for a default immutable array.
                            imports = ((IEnumerable<string>)rows.Current.Value.Imports).GetEnumerator();
                            break;
                        case Field.Import:
                            if (!imports!.MoveNext())
                            {
                                imports.Dispose();
                                imports = null;
                                return -1;
                            }
                            text = imports.Current;
                            break;
                        default: throw new InvalidDataException("invalid native generality field");
                    }
                    var length = text.Length;
                    pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                    value = pin.AddrOfPinnedObject();
                    return length;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }

            int Add(int source, nint message, int length)
            {
                if (failure is not null) return -1;
                try
                {
                    if ((uint)source >= (uint)paths.Count || message == 0 || length < 0)
                        throw new InvalidDataException("invalid native generality finding");
                    findings!.Add(new RuleFinding(paths[source], Marshal.PtrToStringUni(message, length)));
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

    private static HashSet<string> ImportClosure(
        string source,
        IReadOnlyDictionary<string, ImmutableArray<string>> imports)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(imports.GetValueOrDefault(source, ImmutableArray<string>.Empty));
        while (stack.TryPop(out var target))
        {
            if (!seen.Add(target)) continue;
            foreach (var nested in imports.GetValueOrDefault(target, ImmutableArray<string>.Empty))
            {
                stack.Push(nested);
            }
        }

        return seen;
    }

    // SL-019 consumes the repository-wide TASK token grammar. Keep this regex byte-for-byte
    // identical to the retired task-block scanner's production pattern.
    private static readonly Regex TaskTokenPattern = new(
        "TASK\\s+(?<code>D5-T[0-9]{4})",
        RegexOptions.CultureInvariant);

    private static HashSet<string> CollectTaskCodes(RepositorySnapshot snapshot) =>
        CollectTaskCodes(FormalFiles(snapshot).Select(static item => item.File));

    private static HashSet<string> CollectTaskCodes(IEnumerable<RepositoryFile> files)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.OrderBy(static item => item.Path.Value, StringComparer.Ordinal))
        {
            if (IssuedCoordinates.Enabled && TaskTokenPattern.MatchTimeout == Regex.InfiniteMatchTimeout)
            {
                IssuedTaskCodes.Collect(file.Text, result);
                continue;
            }
            foreach (Match match in TaskTokenPattern.Matches(file.Text))
            {
                result.Add(match.Groups["code"].Value);
            }
        }

        return result;
    }

    private static class IssuedTaskCodes
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Capture(int offset);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int Scan(string text, int length, Capture capture);

        private static readonly Lazy<Scan> Tokens = new(() =>
            Marshal.GetDelegateForFunctionPointer<Scan>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_task_codes_v1")));

        internal static void Collect(string text, HashSet<string> result)
        {
            ExceptionDispatchInfo? failure = null;
            var status = Tokens.Value(text, text.Length, Add);
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native TASK scan");

            int Add(int offset)
            {
                if (failure is not null) return -1;
                try
                {
                    result.Add(text.Substring(offset, 8));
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

    internal sealed record HeaderData(
        string Gid,
        string Generality,
        string MirrorB,
        string MirrorE,
        string[] Anchors,
        string? Utility)
    {
        internal int BodyOffset { get; init; }

        internal static HeaderData Empty { get; } = new(
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            Array.Empty<string>(),
            null);
    }

}

internal static class StringExtensions
{
    internal static bool StartsWith(
        this string value,
        IEnumerable<string> prefixes,
        StringComparison comparison) =>
        prefixes.Any(prefix => value.StartsWith(prefix, comparison));
}
