using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    internal const string TowerManifestPath = "tools/TOWER.yaml";
    internal const string DomainsPolicyPath = "Meta/domains.yaml";
    internal const string FileMapPolicyPath = "Meta/FILEMAP.toml";

    // FILEMAP and domains jointly compile the live validated policy.
    private static readonly ImmutableHashSet<string> LedgerPolicyDataPaths =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            DomainsPolicyPath,
            FileMapPolicyPath);

    private static ImmutableArray<RuleFinding> Ledger(CurrentRuleContext context) =>
        ValidateLedger(context, AppContext.BaseDirectory);

    internal static ImmutableArray<RuleFinding> ValidateLedger(CurrentRuleContext context, string applicationDirectory)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        HashSet<string>? tasks = null;
        IEnumerable<RepositoryFile> files = context.Current.Files.Values;
        if (RegisteredCheckMaterials.TryReadPublishedTower(context.Current, applicationDirectory) is { } tower)
            files = files.Append(tower);
        foreach (var file in files)
        {
            var path = file.Path;
            if (HistoricalTheoryPaths.IsAuxiliaryData(path)) continue;
            LedgerRoute? route = IssuedCoordinates.Enabled
                ? IssuedLedger.Route(path.Value, RepositoryPathPolicy.TryResolve(path, context.Policy, out _))
                : null;
            var governed = route is null ? IsGovernedStructured(path, context.Policy)
                : route is LedgerRoute.GovernedJson or LedgerRoute.GovernedYaml or LedgerRoute.Tower;
            if (governed && route is not null)
            {
                if (IssuedLedger.FormatFinding(file) is { } issue)
                {
                    findings.Add(issue);
                    continue;
                }
            }
            else if (governed)
            {
                if (file.HasBom)
                {
                    findings.Add(new RuleFinding(path.Value, "structured artifact must not start with a BOM"));
                    continue;
                }

                if (file.HasTrailingWhitespace || file.HasCarriageReturn)
                {
                    var lines = file.Text.Split('\n');
                    var lineNumber = Array.FindIndex(
                        lines,
                        static line => line.EndsWith(' ') || line.EndsWith('\t') || line.EndsWith('\r')) + 1;
                    findings.Add(new RuleFinding(
                        path.Value,
                        $"structured artifact has trailing whitespace on line {lineNumber}"));
                    continue;
                }

                if (!file.Text.EndsWith('\n') || file.Text.EndsWith("\n\n", StringComparison.Ordinal))
                {
                    findings.Add(new RuleFinding(path.Value, "structured artifact must end with exactly one LF"));
                    continue;
                }
            }

            if (route is null ? path.Value == TowerManifestPath : route == LedgerRoute.Tower)
            {
                if (TowerManifestParser.SchemaDiagnostic(file.RawBytes.AsMemory()) is { } diagnostic)
                {
                    findings.Add(new RuleFinding(path.Value, $"invalid TOWER schema: {diagnostic}"));
                }

                continue;
            }

            tasks ??= CollectTaskCodes(context.Current);

            if (route is null ? path.Value.EndsWith(".json", StringComparison.Ordinal)
                : route is LedgerRoute.Json or LedgerRoute.GovernedJson)
            {
                try
                {
                    using var document = JsonDocument.Parse(file.Text.TrimStart('\uFEFF'));
                    ScanJson(
                        path.Value,
                        document.RootElement,
                        "$",
                        AddressSlot.Entry,
                        tasks,
                        findings,
                        scanAnomalies: true,
                        scanStrings: governed,
                        enforceKeyOrder: governed);
                }
                catch (JsonException)
                {
                    if (governed)
                    {
                        findings.Add(new RuleFinding(path.Value, "structured anomaly scan cannot parse JSON"));
                    }
                }
            }
            else if (route is null
                ? path.Value.EndsWith(".yaml", StringComparison.Ordinal)
                    || path.Value.EndsWith(".yml", StringComparison.Ordinal)
                : route is LedgerRoute.Yaml or LedgerRoute.GovernedYaml)
            {
                ScanYaml(
                    path.Value,
                    file.Text,
                    tasks,
                    findings,
                    scanAnomalies: true,
                    enforceKeyOrder: governed,
                    reportParseErrors: true);
            }
            else if (route is null ? path.Value.StartsWith("Chronicle/", StringComparison.Ordinal)
                : route == LedgerRoute.Chronicle)
            {
                ScanLedgerBlocks(
                    path.Value,
                    file.Text,
                    tasks,
                    findings,
                    scanAnomalies: true,
                    reportParseErrors: true);
            }
        }

        return findings.ToImmutable();
    }

    internal static bool IsLedgerPolicyDataPath(string path) =>
        LedgerPolicyDataPaths.Contains(path) || FileMapDocuments.IsPolicyPath(path);

    private enum LedgerRoute { Other, Json, Yaml, Chronicle, Tower, GovernedJson, GovernedYaml }

    private static partial class IssuedLedger
    {
        private enum Format { Clean, Bom, Whitespace, Ending }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate LedgerRoute Select(string path, int length, int resolved);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate Format Check(string text, int length, int bom, int trailing, int cr, out int line);

        private static readonly Lazy<Select> Classify = new(() => Load<Select>("trureturing_ledger_route_v1"));
        private static readonly Lazy<Check> Validate = new(() => Load<Check>("trureturing_ledger_format_v1"));

        private enum Edge { YamlRoot, Property, ArrayElement }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate AddressSlot Transition(Edge edge, AddressSlot parent, string text, int length, JsonValueKind kind);

        private static readonly Lazy<Transition> Advance = new(() => Load<Transition>("trureturing_ledger_slot_v1"));

        private static AddressSlot Slot(Edge edge, AddressSlot parent, string text, JsonValueKind kind)
        {
            var slot = Advance.Value(edge, parent, text, text.Length, kind);
            return Enum.IsDefined(slot) ? slot : throw new InvalidDataException("invalid native ledger slot");
        }

        internal static AddressSlot Root(string path) =>
            Slot(Edge.YamlRoot, AddressSlot.None, path, JsonValueKind.Undefined);

        internal static AddressSlot Property(AddressSlot parent, string name, JsonValueKind kind) =>
            Slot(Edge.Property, parent, name, kind);

        internal static AddressSlot Element(AddressSlot parent, JsonValueKind kind) =>
            Slot(Edge.ArrayElement, parent, string.Empty, kind);

        private static T Load<T>(string symbol) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")), symbol));

        private enum ScalarStep { Parse, Probe, Visit, Suffix, Bearing, Schema }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadScalar(ScalarStep step, int index, int cursor);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Embedded([In] byte[] bytes, int length, AddressSlot slot, ReadScalar read);

        private static readonly Lazy<Embedded> ScanScalar = new(() =>
            Load<Embedded>("trureturing_ledger_embedded_v1"));

        internal static bool ScanEmbedded(string path, byte[] bytes, ArrayBufferWriter<byte> opaque,
            string location, AddressSlot slot, IReadOnlySet<string> tasks, ImmutableArray<RuleFinding>.Builder findings)
        {
            JsonDocument? pending = null;
            string? unescaped = null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                var result = ScanScalar.Value(bytes, bytes.Length, slot, Respond);
                failure?.Throw();
                if (pending is not null || unescaped is null || result is not (0 or 1))
                    throw new InvalidDataException("invalid native embedded ledger scan");
                return result == 1;
            }
            finally
            {
                pending?.Dispose();
            }

            int Respond(ScalarStep step, int index, int cursor)
            {
                if (failure is not null) return -1;
                try
                {
                    switch (step)
                    {
                        case ScalarStep.Parse:
                            return TryParseEmbeddedJson(bytes, index, out pending, out var consumed)
                                && pending is not null ? consumed : 0;
                        case ScalarStep.Probe:
                            return ContainsSchemaKey(bytes.AsSpan(index)) ? 1 : 0;
                        case ScalarStep.Visit:
                            // VisitEmbedded owns disposal, including a throwing nested scan.
                            var document = pending!;
                            pending = null;
                            VisitEmbedded(document, bytes, cursor, index, opaque, path, location, tasks, findings);
                            return 1;
                        case ScalarStep.Suffix:
                            unescaped = UnescapeOpaque(opaque, bytes.AsSpan(cursor));
                            return 1;
                        case ScalarStep.Bearing: return AnomalyBearingPattern.IsMatch(unescaped!) ? 1 : 0;
                        case ScalarStep.Schema: return HasSchemaMarker(unescaped!) ? 1 : 0;
                        default: throw new InvalidDataException("invalid native embedded ledger step");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }

        // Field ordinals and queries match the private ledger ABI.
        private static readonly string[] Keys =
        [
            "kind", "type", "category", "record_type",
            "anomalies", "exceptions", "failures", "tensions",
            "anomaly", "exception", "failure", "tension", "unresolved",
        ];

        private enum Query { Lookup, Exists, Strict, Bearing, State, Text, ArrayLength, ObjectAny }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(int field, Query query, out nint data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Exchange exchange);

        private static readonly Lazy<Evaluate> ClassifyRecord = new(() =>
            Load<Evaluate>("trureturing_ledger_anomaly_v1"));

        internal static string? Anomaly(JsonElement record) => AnomalyCode(record) switch
        {
            0 => null,
            1 => "open",
            2 => "closed",
            _ => "unknown",
        };

        private static int AnomalyCode(JsonElement record)
        {
            JsonElement value = default;
            string? decoded = null;
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            try
            {
                var result = ClassifyRecord.Value(Respond);
                failure?.Throw();
                return result is >= 0 and <= 3 ? result
                    : throw new InvalidDataException("invalid native anomaly classification");
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }

            int Respond(int field, Query query, out nint data)
            {
                data = 0;
                if (failure is not null) return -1;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    switch (query)
                    {
                        case Query.Lookup:
                            decoded = null;
                            return record.TryGetProperty(Keys[field], out value)
                                ? (int)value.ValueKind : (int)JsonValueKind.Undefined;
                        case Query.Exists:
                            return record.TryGetProperty(Keys[field], out _) ? 1 : 0;
                        case Query.Strict:
                        case Query.Bearing:
                            // Reuse the same decoded kind and the original patterns, including finite timeouts.
                            decoded ??= value.GetString() ?? string.Empty;
                            var pattern = query == Query.Strict ? AnomalyKindPattern : AnomalyBearingPattern;
                            return pattern.IsMatch(decoded) ? 1 : 0;
                        case Query.State:
                        case Query.Text:
                            // Preserve GetString's exception for a present non-string state.
                            var text = query == Query.Text ? value.GetString()
                                : record.TryGetProperty("state", out var state) ? state.GetString() : null;
                            text ??= string.Empty;
                            pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                            data = pin.AddrOfPinnedObject();
                            return text.Length;
                        case Query.ArrayLength:
                            return value.GetArrayLength();
                        case Query.ObjectAny:
                            return value.EnumerateObject().Any() ? 1 : 0;
                        default:
                            throw new InvalidDataException("invalid native anomaly query");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }

        internal static LedgerRoute Route(string path, bool resolved)
        {
            var route = Classify.Value(path, path.Length, resolved ? 1 : 0);
            return Enum.IsDefined(route) ? route : throw new InvalidDataException("invalid native ledger route");
        }

        internal static RuleFinding? FormatFinding(RepositoryFile file)
        {
            // A BOM short-circuits the lazy text decoder even on malformed bytes.
            var text = file.HasBom ? string.Empty : file.Text;
            var result = Validate.Value(text, text.Length, file.HasBom ? 1 : 0,
                file.HasTrailingWhitespace ? 1 : 0, file.HasCarriageReturn ? 1 : 0, out var line);
            return result switch
            {
                Format.Clean => null,
                Format.Bom => new(file.Path.Value, "structured artifact must not start with a BOM"),
                Format.Whitespace when line >= 0 => new(file.Path.Value,
                    $"structured artifact has trailing whitespace on line {line}"),
                Format.Ending => new(file.Path.Value, "structured artifact must end with exactly one LF"),
                _ => throw new InvalidDataException("invalid native ledger format"),
            };
        }
    }
}
