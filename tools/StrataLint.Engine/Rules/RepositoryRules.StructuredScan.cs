using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Trureturing.Truth;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    /// <summary>
    /// The candidate structural position of a node, tracked as the scan descends. <c>Entry</c> is
    /// assigned to document roots except Actions workflows. A slot says where a node stands,
    /// not whether it is an anomaly record.
    /// </summary>
    private enum AddressSlot
    {
        None,
        Entry,
        CoverageList,
        CoverageEntry,
        CoverageGid,
        Receipts,
        ReceiptList,
        ReceiptEntry,
        ReceiptGid,
        Workflow,
        WorkflowJobs,
        WorkflowJob,
        WorkflowSteps,
        WorkflowStep,
        WorkflowStepScalar,
    }

    private static bool IsGovernedStructured(RepoPath path, ValidatedPolicy policy) =>
        (RepositoryPathPolicy.TryResolve(path, policy, out _)
            || path.Value == TowerManifestPath)
        && (path.Value.EndsWith(".json", StringComparison.Ordinal)
            || path.Value.EndsWith(".yaml", StringComparison.Ordinal)
            || path.Value.EndsWith(".yml", StringComparison.Ordinal));

    private static void ScanJson(
        string path,
        JsonElement element,
        string location,
        AddressSlot slot,
        IReadOnlySet<string> tasks,
        ImmutableArray<RuleFinding>.Builder findings,
        bool scanAnomalies,
        bool scanStrings,
        bool enforceKeyOrder)
    {
        if (IssuedCoordinates.Enabled)
        {
            IssuedLedger.Scan(path, element, location, slot, tasks, findings, scanAnomalies, scanStrings, enforceKeyOrder);
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            var properties = element.EnumerateObject().ToArray();
            if (enforceKeyOrder && !properties.Select(static item => item.Name)
                .SequenceEqual(properties.Select(static item => item.Name).Order(StringComparer.Ordinal)))
            {
                findings.Add(new RuleFinding(path, $"object keys are not sorted at {location}"));
                return;
            }

            var classification = scanAnomalies
                ? ClassifyAnomaly(element)
                : null;
            if (classification is "unknown")
            {
                findings.Add(new RuleFinding(path, $"unknown anomaly-bearing schema at {location}"));
                return;
            }

            if (classification is "open")
            {
                var caseId = element.TryGetProperty("case_id", out var caseValue)
                    ? caseValue.GetString()
                    : element.TryGetProperty("case", out caseValue) ? caseValue.GetString() : null;
                if (caseId is null || !CasePattern.IsMatch(caseId) || !tasks.Contains(caseId))
                {
                    findings.Add(new RuleFinding(path, $"unledgered anomaly at {location}"));
                }
            }

            foreach (var property in properties)
            {
                if (classification is not null && AnomalySchemaKeys.Contains(property.Name))
                {
                    continue;
                }

                ScanJson(
                    path,
                    property.Value,
                    $"{location}.{property.Name}",
                    ChildSlot(slot, property.Name, property.Value.ValueKind),
                    tasks,
                    findings,
                    scanAnomalies,
                    scanStrings,
                    enforceKeyOrder);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var child in element.EnumerateArray())
            {
                ScanJson(
                    path,
                    child,
                    $"{location}[{index++}]",
                    ArrayElementSlot(slot, child.ValueKind),
                    tasks,
                    findings,
                    scanAnomalies,
                    scanStrings,
                    enforceKeyOrder);
            }
        }
        else if (scanStrings && element.ValueKind == JsonValueKind.String)
        {
            ScanSerializedString(path, element.GetString() ?? string.Empty, location, slot, tasks, findings);
        }
    }

    private static partial class IssuedLedger
    {
        // Matches the callback portion of policy::ledger_scan::Step.
        private enum ScanStep
        {
            Kind, Properties, Order, Classify, CaseId, Case, Text, Pattern, Task,
            Unsorted, Unknown, Unledgered, Schema, Property, Array, More, Element, String, Leave,
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Visit(ScanStep step, int index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Traverse(int anomalies, int strings, int order, Visit visit);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Ordered([In] nint[] names, [In] int[] lengths, int count);

        private static readonly Lazy<Traverse> Walk = new(() => Load<Traverse>("trureturing_ledger_scan_v1"));
        private static readonly Lazy<Ordered> KeyOrder = new(() => Load<Ordered>("trureturing_ledger_key_order_v1"));

        private sealed record Node(JsonElement Value, string Location, AddressSlot Slot)
        {
            internal JsonProperty[] Properties = [];
            internal IEnumerator<JsonElement>? Children;
        }

        internal static void Scan(string path, JsonElement element, string location, AddressSlot slot,
            IReadOnlySet<string> tasks, ImmutableArray<RuleFinding>.Builder findings,
            bool scanAnomalies, bool scanStrings, bool enforceKeyOrder)
        {
            var nodes = new Stack<Node>();
            nodes.Push(new(element, location, slot));
            JsonElement caseValue = default;
            string? caseId = null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                var status = Walk.Value(scanAnomalies ? 1 : 0, scanStrings ? 1 : 0, enforceKeyOrder ? 1 : 0, Respond);
                failure?.Throw();
                if (status != 0 || nodes.Count != 0) throw new InvalidDataException("invalid native ledger traversal");
            }
            finally
            {
                while (nodes.TryPop(out var node)) node.Children?.Dispose();
            }

            int Respond(ScanStep step, int index)
            {
                if (failure is not null) return -1;
                try
                {
                    var node = nodes.Peek();
                    switch (step)
                    {
                        case ScanStep.Kind: return (int)node.Value.ValueKind;
                        case ScanStep.Properties:
                            node.Properties = node.Value.EnumerateObject().ToArray();
                            return node.Properties.Length;
                        case ScanStep.Order:
                            // Order reads all names, including malformed escapes after an inversion.
                            var names = node.Properties.Select(static p => p.Name).ToArray();
                            var lengths = names.Select(static name => name.Length).ToArray();
                            return IssuedPaths.WithPointers(names, data => KeyOrder.Value(data, lengths, names.Length));
                        case ScanStep.Classify: return AnomalyCode(node.Value);
                        case ScanStep.CaseId: return node.Value.TryGetProperty("case_id", out caseValue) ? 1 : 0;
                        case ScanStep.Case: return node.Value.TryGetProperty("case", out caseValue) ? 1 : 0;
                        case ScanStep.Text:
                            caseId = caseValue.GetString();
                            return caseId is null ? 0 : 1;
                        case ScanStep.Pattern: return CasePattern.IsMatch(caseId!) ? 1 : 0;
                        case ScanStep.Task: return tasks.Contains(caseId!) ? 1 : 0;
                        case ScanStep.Unsorted:
                            findings.Add(new RuleFinding(path, $"object keys are not sorted at {node.Location}"));
                            break;
                        case ScanStep.Unknown:
                            findings.Add(new RuleFinding(path, $"unknown anomaly-bearing schema at {node.Location}"));
                            break;
                        case ScanStep.Unledgered:
                            findings.Add(new RuleFinding(path, $"unledgered anomaly at {node.Location}"));
                            break;
                        case ScanStep.Schema: return AnomalySchemaKeys.Contains(node.Properties[index].Name) ? 1 : 0;
                        case ScanStep.Property:
                            var property = node.Properties[index];
                            nodes.Push(new(property.Value, $"{node.Location}.{property.Name}",
                                Property(node.Slot, property.Name, property.Value.ValueKind)));
                            break;
                        case ScanStep.Array:
                            node.Children = node.Value.EnumerateArray();
                            break;
                        case ScanStep.More: return node.Children!.MoveNext() ? 1 : 0;
                        case ScanStep.Element:
                            var child = node.Children!.Current;
                            nodes.Push(new(child, $"{node.Location}[{index}]", Element(node.Slot, child.ValueKind)));
                            break;
                        case ScanStep.String:
                            ScanSerializedString(path, node.Value.GetString() ?? string.Empty,
                                node.Location, node.Slot, tasks, findings);
                            break;
                        case ScanStep.Leave:
                            nodes.Pop().Children?.Dispose();
                            break;
                        default: throw new InvalidDataException("invalid native ledger step");
                    }
                    return 1;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }

    private static string? ClassifyAnomaly(JsonElement record)
    {
        if (IssuedCoordinates.Enabled) return IssuedLedger.Anomaly(record);

        if (record.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String)
        {
            var kind = kindElement.GetString() ?? string.Empty;
            if (AnomalyKindPattern.IsMatch(kind))
            {
                var state = record.TryGetProperty("state", out var stateElement) ? stateElement.GetString() : null;
                return state switch { "resolved" => "closed", "unresolved" => "open", _ => "unknown" };
            }

            if (AnomalyBearingPattern.IsMatch(kind)) return "unknown";
        }

        foreach (var key in new[] { "type", "category", "record_type" })
        {
            if (record.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String
                && AnomalyBearingPattern.IsMatch(value.GetString() ?? string.Empty))
            {
                return "unknown";
            }
        }

        if (new[] { "anomalies", "exceptions", "failures", "tensions" }
            .Any(key => record.TryGetProperty(key, out _))) return "unknown";
        if (new[] { "anomaly", "exception", "failure", "tension", "unresolved" }
            .Any(key => record.TryGetProperty(key, out var value) && IsOpen(value))) return "open";
        return null;
    }

    private static bool IsOpen(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => value.GetString() is not ("" or "none" or "resolved"),
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => true,
    };

    private static void ScanSerializedString(
        string path,
        string value,
        string location,
        AddressSlot slot,
        IReadOnlySet<string> tasks,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        var normalized = value.Replace("\uFEFF", string.Empty, StringComparison.Ordinal).Trim();
        if (normalized.Length == 0) return;
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var opaque = new ArrayBufferWriter<byte>(bytes.Length);
        if (IssuedCoordinates.Enabled)
        {
            if (IssuedLedger.ScanEmbedded(path, bytes, opaque, location, slot, tasks, findings))
                findings.Add(new RuleFinding(path, $"unknown anomaly-bearing schema at {location}"));
            return;
        }

        var cursor = 0;
        var index = 0;
        var malformedAnomalyRecord = false;
        while (index < bytes.Length)
        {
            if (bytes[index] is not ((byte)'{' or (byte)'['))
            {
                index++;
                continue;
            }
            if (!CanStartNonemptyJsonContainer(bytes, index))
            {
                index++;
                continue;
            }

            if (!TryParseEmbeddedJson(bytes, index, out var document, out var consumed)
                || document is null)
            {
                if (slot == AddressSlot.WorkflowStepScalar && !malformedAnomalyRecord)
                {
                    malformedAnomalyRecord = ContainsSchemaKey(bytes.AsSpan(index));
                }

                index++;
                continue;
            }

            VisitEmbedded(document, bytes, cursor, index, opaque, path, location, tasks, findings);
            cursor = index + consumed;
            index = cursor;
        }

        var unescaped = UnescapeOpaque(opaque, bytes.AsSpan(cursor));
        if (malformedAnomalyRecord
            || (AnomalyBearingPattern.IsMatch(unescaped) && slot != AddressSlot.WorkflowStepScalar)
            || HasSchemaMarker(unescaped))
        {
            findings.Add(new RuleFinding(path, $"unknown anomaly-bearing schema at {location}"));
        }
    }

    private static bool ContainsSchemaKey(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName
                    && AnomalySchemaKeys.Contains(reader.GetString() ?? string.Empty)) return true;
            }
        }
        catch (JsonException)
        {
            // The malformed container may expose schema keys before parsing fails.
        }
        return false;
    }

    private static void VisitEmbedded(JsonDocument document, byte[] bytes, int cursor, int index,
        ArrayBufferWriter<byte> opaque, string path, string location, IReadOnlySet<string> tasks,
        ImmutableArray<RuleFinding>.Builder findings)
    {
        using (document)
        {
            opaque.Write(bytes.AsSpan(cursor, index - cursor));
            opaque.Write("\n"u8);
            ScanJson(path, document.RootElement, location, AddressSlot.None, tasks, findings,
                scanAnomalies: true, scanStrings: true, enforceKeyOrder: false);
        }
    }

    private static string UnescapeOpaque(ArrayBufferWriter<byte> opaque, ReadOnlySpan<byte> suffix)
    {
        opaque.Write(suffix);
        return Regex.Replace(
            Encoding.UTF8.GetString(opaque.WrittenSpan),
            "\\\\u([0-9a-fA-F]{4})",
            static match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
    }

    private static bool HasSchemaMarker(string unescaped) =>
        Regex.IsMatch(unescaped, "\\\"(?:kind|type|category|record_type)\\\"\\s*:");

    /// <summary>Advances the structural position by one property name.</summary>
    private static AddressSlot ChildSlot(AddressSlot slot, string name, JsonValueKind kind) => (slot, name) switch
    {
        (AddressSlot.Entry, "coverage_gids") => AddressSlot.CoverageList,
        (AddressSlot.Entry, "receipts") => AddressSlot.Receipts,
        (AddressSlot.Receipts, "scribe") => AddressSlot.ReceiptList,
        (AddressSlot.CoverageEntry, "gid") => AddressSlot.CoverageGid,
        (AddressSlot.ReceiptEntry, "gid") => AddressSlot.ReceiptGid,
        (AddressSlot.Workflow, "jobs") when kind == JsonValueKind.Object => AddressSlot.WorkflowJobs,
        (AddressSlot.WorkflowJobs, _) when kind == JsonValueKind.Object => AddressSlot.WorkflowJob,
        (AddressSlot.WorkflowJob, "steps") when kind == JsonValueKind.Array => AddressSlot.WorkflowSteps,
        (AddressSlot.WorkflowStep, "if" or "name") when kind == JsonValueKind.String => AddressSlot.WorkflowStepScalar,
        _ => AddressSlot.None,
    };

    private static AddressSlot ArrayElementSlot(AddressSlot slot, JsonValueKind elementKind) => slot switch
    {
        AddressSlot.CoverageList when elementKind == JsonValueKind.Object => AddressSlot.CoverageEntry,
        AddressSlot.ReceiptList => AddressSlot.ReceiptEntry,
        AddressSlot.WorkflowSteps when elementKind == JsonValueKind.Object => AddressSlot.WorkflowStep,
        _ => AddressSlot.None,
    };

    private static bool CanStartNonemptyJsonContainer(ReadOnlySpan<byte> value, int start)
    {
        var index = start + 1;
        while (index < value.Length && value[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }
        if (index >= value.Length || value[index] is (byte)'}' or (byte)']')
        {
            return false;
        }

        if (value[start] == (byte)'{')
        {
            return value[index] == (byte)'"';
        }

        return value[index] is (byte)'"' or (byte)'{' or (byte)'[' or (byte)'-'
            or (byte)'t' or (byte)'f' or (byte)'n'
            || value[index] is >= (byte)'0' and <= (byte)'9';
    }

    private static bool TryParseEmbeddedJson(
        ReadOnlySpan<byte> value,
        int start,
        out JsonDocument? document,
        out int consumedCharacters)
    {
        var reader = new Utf8JsonReader(value[start..], isFinalBlock: true, state: default);
        try
        {
            document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                document.Dispose();
                document = null;
                consumedCharacters = 0;
                return false;
            }

            consumedCharacters = checked((int)reader.BytesConsumed);
            return true;
        }
        catch (JsonException)
        {
            document = null;
            consumedCharacters = 0;
            return false;
        }
    }

    private static AddressSlot YamlRootSlot(string path)
    {
        if (IssuedCoordinates.Enabled) return IssuedLedger.Root(path);
        var workflowPrefix = path.StartsWith("tools/ci/workflows/", StringComparison.Ordinal)
            ? "tools/ci/workflows/" : ".github/workflows/";
        return path.StartsWith(workflowPrefix, StringComparison.Ordinal)
            && !path.AsSpan(workflowPrefix.Length).Contains('/')
            ? AddressSlot.Workflow : AddressSlot.Entry;
    }

    private static void ScanYaml(
        string path,
        string text,
        IReadOnlySet<string> tasks,
        ImmutableArray<RuleFinding>.Builder findings,
        bool scanAnomalies,
        bool enforceKeyOrder,
        bool reportParseErrors)
    {
        try
        {
            var value = YamlSubsetParser.Parse(text);
            var element = JsonSerializer.SerializeToElement(value);
            ScanJson(
                path,
                element,
                "$",
                YamlRootSlot(path),
                tasks,
                findings,
                scanAnomalies,
                scanStrings: scanAnomalies,
                enforceKeyOrder: enforceKeyOrder);
        }
        catch (FormatException exception)
        {
            if (reportParseErrors)
            {
                findings.Add(new RuleFinding(path, $"structured anomaly scan cannot parse YAML: {exception.Message}"));
            }
        }
    }

    private static void ScanLedgerBlocks(
        string path,
        string text,
        IReadOnlySet<string> tasks,
        ImmutableArray<RuleFinding>.Builder findings,
        bool scanAnomalies,
        bool reportParseErrors)
    {
        var matches = Regex.Matches(text, "(?s)<!-- STRATALINT-LEDGER\\n(?<body>.*?)\\n-->");
        var index = 0;
        foreach (Match match in matches)
        {
            index++;
            try
            {
                using var document = JsonDocument.Parse(match.Groups["body"].Value);
                ScanJson(
                    path,
                    document.RootElement,
                    $"ledger block {index}:$",
                    AddressSlot.None,
                    tasks,
                    findings,
                    scanAnomalies,
                    scanStrings: scanAnomalies,
                    enforceKeyOrder: false);
            }
            catch (JsonException)
            {
                if (reportParseErrors)
                {
                    findings.Add(new RuleFinding(path, $"invalid structured ledger block {index}"));
                }
            }
        }
    }
}

/// <summary>
/// Decodes the canonical Name production emitted by <c>Inspector.encodeName</c>. Scribe uses the
/// prefix entry point inside statement-v1; structured scanning adds full-consumption and repository
/// identifier checks through <see cref="IsRepositoryNameKey"/>.
/// </summary>
internal static class CanonicalLeanNameDecoder
{
    internal static string DecodePrefix(string input, int start, out int consumedCharacters)
    {
        ArgumentNullException.ThrowIfNull(input);
        if ((uint)start > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(start));

        var parser = new Parser(input, start);
        var decoded = parser.Name(requireRepositoryIdentifier: false);
        consumedCharacters = parser.Position - start;
        return decoded;
    }

    // Structural Name components for consumers that must preserve str/num and
    // UTF-8 atoms, rather than split the lossy display spelling on dots.
    internal static (string Kind, string Value)[] ComponentsPrefix(
        string input, int start, out int consumedCharacters)
    {
        ArgumentNullException.ThrowIfNull(input);
        if ((uint)start > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(start));
        var components = new List<(string Kind, string Value)>();
        var parser = new Parser(input, start, components);
        _ = parser.Name(requireRepositoryIdentifier: false);
        consumedCharacters = parser.Position - start;
        return components.ToArray();
    }

    internal static bool IsRepositoryNameKey(string input)
    {
        try
        {
            var parser = new Parser(input, 0);
            _ = parser.Name(requireRepositoryIdentifier: true);
            return parser.Position == input.Length;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class Parser(string text, int start, List<(string Kind, string Value)>? components = null)
    {
        internal int Position { get; private set; } = start;

        internal string Name(bool requireRepositoryIdentifier, int depth = 0)
        {
            if (components is not null && depth > 256) throw Error("Name depth exceeds source bound.");
            if (TryTake("n0")) return string.Empty;

            var tag = Word(2);
            Take("(");
            var parent = Name(requireRepositoryIdentifier, depth + 1);
            Take(",");
            var part = tag switch
            {
                "ns" => StringPart(requireRepositoryIdentifier),
                "nn" => CanonicalDecimal(),
                _ => throw Error("Unknown name tag."),
            };
            Take(")");
            components?.Add((tag, part));
            return parent.Length == 0 ? part : parent + "." + part;
        }

        private string StringPart(bool requireRepositoryIdentifier)
        {
            var value = Atom();
            if (requireRepositoryIdentifier && !IsRepositoryIdentifier(value))
            {
                throw Error("Name component is outside repository identifier policy.");
            }

            return value;
        }

        private string Atom()
        {
            var lengthText = CanonicalDecimal();
            if (!int.TryParse(
                    lengthText,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var byteLength))
            {
                throw Error("Atom length exceeds supported input size.");
            }

            Take(":");
            var atomStart = Position;
            var bytes = 0;
            while (bytes < byteLength)
            {
                if (Position == text.Length
                    || Rune.DecodeFromUtf16(
                        text.AsSpan(Position),
                        out var rune,
                        out var consumed) != OperationStatus.Done
                    || bytes + rune.Utf8SequenceLength > byteLength)
                {
                    throw Error("Atom does not match its UTF-8 byte length.");
                }

                Position += consumed;
                bytes += rune.Utf8SequenceLength;
            }

            return text[atomStart..Position];
        }

        private string CanonicalDecimal()
        {
            var start = Position;
            while (Position < text.Length && text[Position] is >= '0' and <= '9') Position++;
            if (start == Position) throw Error("Expected unsigned integer.");
            if (text[start] == '0' && Position - start > 1)
            {
                throw Error("Unsigned integer has leading zeroes.");
            }

            return text[start..Position];
        }

        private string Word(int length)
        {
            if (Position + length > text.Length) throw Error("Unexpected end.");
            var result = text.Substring(Position, length);
            Position += length;
            return result;
        }

        private void Take(string value)
        {
            if (!TryTake(value)) throw Error($"Expected {value}.");
        }

        private bool TryTake(string value)
        {
            if (!text.AsSpan(Position).StartsWith(value, StringComparison.Ordinal)) return false;
            Position += value.Length;
            return true;
        }

        private FormatException Error(string message) => new(
            $"{message} At byte {Encoding.UTF8.GetByteCount(text.AsSpan(0, Position))}.");
    }

    private static bool IsRepositoryIdentifier(string value)
    {
        if (value.Length == 0 || value[0] is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_'))
        {
            return false;
        }

        foreach (var character in value.AsSpan(1))
        {
            if (character is not ((>= 'A' and <= 'Z')
                or (>= 'a' and <= 'z')
                or (>= '0' and <= '9')
                or '_'
                or '\''))
            {
                return false;
            }
        }

        return true;
    }
}
