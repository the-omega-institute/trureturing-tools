using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static class AnchorReferenceRule
{
    internal static ImmutableArray<RuleFinding> Evaluate(DeltaRuleContext context)
    {
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        var report = context.Lean.Report;
        var checkAll = context.RuleImplementationChanged || RepositoryRules.LeanReportProducerAffected(context);
        var imports = LeanImportClosure.ImportGraph(report);
        if (IssuedCoordinates.Enabled)
        {
            Issued.Run(context, checkAll, imports, findings);
            return findings.ToImmutable();
        }

        foreach (var (path, file) in RepositoryRules.FormalFiles(context.Current, report)
            .OrderBy(static item => item.Path.Value, StringComparer.Ordinal))
        {
            if (!RepositoryRules.TryHeader(file, out var header) || header.Anchors.Length == 0
                || !checkAll && !RepositoryRules.IsLeanClosureFactAffected(context, path))
            {
                continue;
            }

            foreach (var anchor in header.Anchors)
            {
                // Anchor syntax is another rule's finding; an unparsable value is not this rule's business.
                if (Anchor.TryParseCanonical(anchor) is not AnchorParseResult.Parsed parsed)
                {
                    continue;
                }

                // The Lean import graph is the only authority this rule can check an anchor against,
                // and it only carries module edges. An anchor shape it cannot decide stays rejected —
                // that is exactly what the retired registry did to every unregistered anchor.
                var moduleName = parsed.Value switch
                {
                    LakeModuleAnchor lake => lake.Name,
                    MathlibAnchor { TargetKind: MathlibTargetKind.Module } mathlib => mathlib.Name,
                    _ => null,
                };
                if (moduleName is null)
                {
                    findings.Add(Undecidable(path, anchor));
                    continue;
                }

                if (moduleName is not null
                    && !LeanImportClosure.ImportsExternalModule(
                    imports,
                    LeanImportClosure.ModuleName(path),
                    moduleName.Value))
                {
                    findings.Add(Unreachable(path, anchor));
                }
            }
        }

        return findings.ToImmutable();
    }

    private static RuleFinding Undecidable(RepoPath path, string anchor) => new(
        path.Value,
        $"anchor '{anchor}' cannot be decided against the Lean import graph; "
        + "only lake/module and mathlib/module anchors are verifiable there");

    private static RuleFinding Unreachable(RepoPath path, string anchor) => new(
        path.Value,
        $"anchor '{anchor}' is not reachable through this file's repository import closure");

    private static class Issued
    {
        private enum Field { Header, Affected, Parse, Start, Target, Import, Contains, Undecidable, Unreachable }
        private enum Kind { Invalid, LakeModule, MathlibModule, MathlibDeclaration, Other }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Read(Field field, int file, int index, out nint value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Lookup(nint module, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate([In] nint[] names, [In] int[] lengths, int count, int checkAll,
            Read read, Lookup lookup);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_anchor_references_v1")));

        internal static void Run(DeltaRuleContext context, bool checkAll,
            Dictionary<string, ImmutableArray<string>> imports, ImmutableArray<RuleFinding>.Builder findings)
        {
            var files = RepositoryRules.FormalFiles(context.Current, context.Lean.Report).ToArray();
            var names = files.Select(item => item.Path.Value).ToArray();
            var lengths = names.Select(name => name.Length).ToArray();
            var header = RepositoryRules.HeaderData.Empty;
            LeanQualifiedName? name = null;
            ImmutableArray<string> dependencies = default;
            ExceptionDispatchInfo? failure = null;
            GCHandle pin = default;
            int status;
            try
            {
                status = IssuedPaths.WithPointers(names, paths =>
                    Rule.Value(paths, lengths, names.Length, checkAll ? 1 : 0, Get, Open));
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
            }
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native anchor evaluation");

            // Consult the original graph only when a module is popped. Reading
            // the size here preserves the lazy failure of a default import array.
            int Open(nint module, int length)
            {
                if (failure is not null) return -2;
                try
                {
                    var key = Marshal.PtrToStringUni(module, length);
                    return imports.TryGetValue(key, out dependencies) ? dependencies.Length : -1;
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -2;
                }
            }

            int Get(Field field, int file, int index, out nint value)
            {
                value = 0;
                if (failure is not null) return -2;
                try
                {
                    if (pin.IsAllocated) pin.Free();
                    var (path, source) = files[file];
                    string text;
                    switch (field)
                    {
                        case Field.Header:
                            return RepositoryRules.TryHeader(source, out header) ? header.Anchors.Length : 0;
                        case Field.Affected:
                            return RepositoryRules.IsLeanClosureFactAffected(context, path) ? 1 : 0;
                        case Field.Parse:
                            if (Anchor.TryParseCanonical(header.Anchors[index]) is not AnchorParseResult.Parsed parsed)
                                return (int)Kind.Invalid;
                            switch (parsed.Value)
                            {
                                case LakeModuleAnchor lake:
                                    name = lake.Name;
                                    return (int)Kind.LakeModule;
                                case MathlibAnchor mathlib:
                                    name = mathlib.Name;
                                    return (int)(mathlib.TargetKind == MathlibTargetKind.Module
                                        ? Kind.MathlibModule : Kind.MathlibDeclaration);
                                default: return (int)Kind.Other;
                            }
                        case Field.Start:
                            var startModule = LeanImportClosure.ModuleName(path);
                            var targetModule = name!.Value;
                            ArgumentException.ThrowIfNullOrWhiteSpace(startModule);
                            ArgumentException.ThrowIfNullOrWhiteSpace(targetModule);
                            text = startModule;
                            break;
                        case Field.Target: text = name!.Value; break;
                        case Field.Import:
                            text = dependencies[index];
                            if (text is null) return -1;
                            break;
                        case Field.Contains: return imports.ContainsKey(dependencies[index]) ? 1 : 0;
                        case Field.Undecidable:
                            findings.Add(Undecidable(path, header.Anchors[index]));
                            return 0;
                        case Field.Unreachable:
                            findings.Add(Unreachable(path, header.Anchors[index]));
                            return 0;
                        default: throw new InvalidDataException("invalid native anchor request");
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
        }
    }
}
