"""Recompute the pinned report facet's input and output hashes from prepared compiler files."""
from __future__ import annotations

from dataclasses import dataclass
from graphlib import TopologicalSorter
from pathlib import Path
import re
import sys

import materials

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'scripts/worktree'))
from lean_module_shards import NIL, PARTS, is_hash, pairs, section, trace_hash, trace_record


REGISTRY = 'LeanInformationAudit.TemplateEnrollment'
TRACE_FIELDS = {'depHash', 'inputs', 'outputs', 'log', 'schemaVersion', 'synthetic'}


def input_hash(tree):
    if not pairs(tree):
        raise ValueError('malformed Lake input trace')
    hashes = []
    for _, child in tree:
        if isinstance(child, list):
            child = input_hash(child)
        if not is_hash(child):
            raise ValueError('invalid Lake input hash')
        hashes.append(child)
    return trace_hash(hashes)


def read_metadata(path, *, compiler=False):
    doc = materials.read_json(path.read_bytes())
    if compiler and isinstance(doc, dict) and doc.keys() - {'log'} == {'depHash', 'outputs', 'schemaVersion'}:
        # Lake's ltar stores output descriptors and retains nonempty build logs.
        # Reconstruct its omitted inputs from the workspace and check depHash.
        doc = dict(doc, synthetic=True, inputs=[], log=doc.get('log', []))
    if (not isinstance(doc, dict) or set(doc) != TRACE_FIELDS or doc['schemaVersion'] != '2025-09-10'
            or not is_hash(doc['depHash']) or not isinstance(doc['log'], list)
            or type(doc['synthetic']) is not bool):
        raise ValueError(f'invalid build metadata: {path}')
    if doc['synthetic']:
        if doc['inputs'] != []:
            raise ValueError(f'invalid synthetic trace: {path}')
    elif not doc['inputs'] or input_hash(doc['inputs']) != doc['depHash']:
        raise ValueError(f'inconsistent dependency hash: {path}')
    return doc


@dataclass
class ModuleInput:
    source: Path
    source_hash: str | None
    compiler_hash: str
    prefix: tuple[str, str]
    parts: dict[Path, str]
    imports: list
    build_edges: list | None


@dataclass
class Exports:
    arts: dict[str, str]
    trans: dict[str, str]


def module_exports(name, inputs, exports):
    """Lake ModuleImportInfo.addImport and computeExportInfo, preserving order and repeats."""
    parts = list(inputs.parts.values())
    ordinary = trace_hash(parts[:1])
    all_parts = trace_hash(parts)
    arts = dict(public=ordinary, meta=trace_hash([parts[0], *parts[3:]]),
                all=all_parts, legacy=all_parts)
    trans = {mode: [] for mode in arts}
    built = []
    modern = len(parts) > 1
    for dep, exported, meta, import_all in inputs.imports:
        dep_exports = exports[dep]

        def pair(mode):
            return dep_exports.trans[mode], dep_exports.arts[mode]

        declared = 'all' if import_all else 'meta' if meta else 'public'
        build_mode = declared if modern else 'legacy'
        built.append([dep, build_mode, *pair(build_mode)])
        trans['legacy'].extend(pair('legacy'))
        trans['all'].extend(pair(declared))
        trans['meta'].extend(pair('meta'))
        if exported:
            trans['public'].extend(pair('meta' if meta else 'public'))
    if inputs.build_edges is not None and inputs.build_edges != built:
        raise ValueError(f'stale compiler import trace: {name}')
    edges = trace_hash(value for _, _, t, a in built for value in (t, a))
    return Exports(arts, {mode: trace_hash(values) for mode, values in trans.items()}), edges


def matching_tree(actual, expected, file_captions=None):
    """File captions in genuine publisher traces may include the publishing worktree."""
    if not pairs(actual) or len(actual) != len(expected):
        return False
    for (label, value), (wanted, child) in zip(actual, expected, strict=True):
        if label != wanted:
            if '/' not in wanted and not wanted.endswith(('.lean', *PARTS)):
                return False
            captions = (wanted, file_captions.get(wanted, wanted)) if file_captions else (wanted,)
            path = '/' + label.replace('\\', '/')
            if not any(path.endswith('/' + caption) for caption in captions):
                return False
        if isinstance(child, list):
            if not matching_tree(value, child, file_captions):
                return False
        elif value != child:
            return False
    return True


def file_stamp(path):
    st = path.stat()
    return st.st_dev, st.st_ino, st.st_size, st.st_mtime_ns, st.st_ctime_ns


class ReportTraces:
    """An invocation-local memo, shared by selected modules, utility claims and the registry."""

    def __init__(self, root, workspace, *, environment=None):
        self.root = Path(root).resolve()
        self.workspace = workspace
        self.inputs = {}
        self.exports = {}
        self.hashes = {}
        self.text_hashes = {}
        self.compiler_stamps = {}
        self.widget_extras = {}

    def _widget_extra(self, widget):
        # ProofWidgets' lean_lib needs widgetJsAll. inputDir folds its four
        # supported extensions in path order; the job then mixes three text
        # files. isDev affects the JS build check but is not the job's output.
        if widget in self.widget_extras:
            return self.widget_extras[widget]
        directory = widget / 'src'
        tree = sorted(directory.rglob('*'))
        sources = [p for p in tree if p.suffix in ('.ts', '.tsx', '.js', '.jsx') and p.is_file()]
        configs = [widget / name for name in ('rollup.config.js', 'tsconfig.json', 'package-lock.json')]
        package = widget / 'package.json'
        self._hash_files([], [*sources, *configs, package])
        lock = read_metadata(widget / 'package-lock.json.trace')
        if lock['depHash'] != trace_hash([self.text_hashes[package][1], NIL]):
            raise ValueError('stale ProofWidgets package lock')
        src_hash = trace_hash(self.text_hashes[p][1] for p in sources)
        js = trace_hash([src_hash, *(self.text_hashes[p][1] for p in configs)])
        for p in [*sources, *configs, package]:
            self.compiler_stamps[p] = self.text_hashes[p][0]
        for path in [directory, *(p for p in tree if p.is_dir())]:
            self.compiler_stamps[path] = file_stamp(path)
        self.widget_extras[widget] = trace_hash([NIL, js])
        return self.widget_extras[widget]

    def _inputs(self, name):
        olean = Path(self.workspace.olean_for(name))
        source = Path(self.workspace.source_for(name))
        trace = olean.with_suffix('.trace')
        self.compiler_stamps[trace] = file_stamp(trace)
        document = read_metadata(trace, compiler=True)
        modern, imports = self.workspace.header_for(name)
        # Core modules come from the pinned toolchain, outside Lake.findModules.
        imports = [imp for imp in imports if imp[0] in self.workspace.module_sources]
        if document['synthetic']:
            outputs = document['outputs']
            if not isinstance(outputs, dict) or outputs.get('m') is not modern:
                raise ValueError(f'invalid cached compiler output: {name}')
            parts = outputs.get('o')
            if not isinstance(parts, list) or len(parts) != (3 if modern else 1):
                raise ValueError(f'incomplete cached compiler output: {name}')
            descriptors = [*parts, outputs.get('rs'), outputs.get('r')] if modern else parts
            if any(not isinstance(item, str) or not re.fullmatch('[0-9a-f]{16}\\.' + re.escape(suffix), item)
                   for item, suffix in zip(descriptors, PARTS)):
                raise ValueError(f'invalid cached compiler artifact descriptor: {name}')
            hashes = [item[:16] for item in descriptors]
            # A synthetic compiler trace omits the input tree. Try the ordinary Lake
            # library/package extraDep and empty native libraries; the computed
            # hash must still equal its published depHash, for this exact source.
            prefix = trace_hash([NIL]), trace_hash([NIL] * 4)
            if name.startswith('ProofWidgets.'):
                widget = source.parents[len(name.split('.')) - 1] / 'widget'
                if (widget / 'js/lake.trace').is_file():
                    prefix = self._widget_extra(widget), prefix[1]
            source_hash, edges = None, None
        else:
            record = trace_record(document, False)
            if record is None or modern != (len(record['parts']) > 1):
                raise ValueError(f'invalid compiler trace for module: {name}')
            if section(document['inputs'], 'Module.name: ' + name) is None:
                raise ValueError(f'wrong module in compiler trace: {name}')
            source_rows = [value for caption, value in document['inputs'] if caption.endswith('.lean')]
            if len(source_rows) != 1 or not is_hash(source_rows[0]):
                raise ValueError(f'missing compiler source hash: {name}')
            deps = section(document['inputs'], 'deps')
            extra = [value for caption, value in deps if caption != 'imports']
            if len(extra) != 1:
                raise ValueError(f'invalid compiler extras: {name}')
            libs = section(document['inputs'], 'libs')
            prefix = tuple(input_hash(node) if isinstance(node, list) else node for node in (extra[0], libs))
            if not all(is_hash(value) for value in prefix):
                raise ValueError(f'invalid compiler prerequisite trace: {name}')
            hashes, edges, source_hash = record['parts'], record['imports'], source_rows[0]
        parts = {olean.with_suffix('.' + suffix): digest for suffix, digest in zip(PARTS, hashes)}
        return ModuleInput(source, source_hash, document['depHash'], prefix, parts, imports, edges)

    def _hash_files(self, binaries, texts):
        pending = []
        for paths, memo in [(binaries, self.hashes), (texts, self.text_hashes)]:
            stamps = {Path(path): file_stamp(path) for path in paths}
            pending.append({p: st for p, st in stamps.items() if memo.get(p, (None,))[0] != st})
        if not any(pending):
            return
        readings = self.workspace.file_hashes(*[list(group) for group in pending])
        for group, memo, hashes in zip(pending, [self.hashes, self.text_hashes], readings, strict=True):
            for (path, stamp), value in zip(group.items(), hashes, strict=True):
                if not is_hash(value) or stamp != file_stamp(path):
                    raise ValueError(f'file changed during report input hashing: {path}')
                memo[path] = stamp, value

    def prepare(self, names, files=()):
        pending = list(names)
        new = {}
        while pending:
            name = pending.pop()
            if name in self.exports or name in new:
                continue
            obj = self._inputs(name)
            new[name] = obj
            pending.extend(imp[0] for imp in obj.imports)
        binaries = [p for obj in new.values() for p in obj.parts]
        self._hash_files([*binaries, *files], [obj.source for obj in new.values()])
        graph = {name: [dep for dep, *_ in obj.imports if dep in new] for name, obj in new.items()}
        for name in TopologicalSorter(graph).static_order():
            obj = new[name]
            source_hash = self.text_hashes[obj.source][1]
            if obj.source_hash is not None and source_hash != obj.source_hash:
                raise ValueError(f'stale compiler source: {name}')
            for path, digest in obj.parts.items():
                if self.hashes[path][1] != digest:
                    raise ValueError(f'compiler artifact differs from trace: {path}')
            exports, import_hash = module_exports(name, obj, self.exports)
            platform, (lean, options, mode, module, package, args) = self.workspace.compiler_config_for(
                name, len(obj.parts) > 1)
            extra, libraries = obj.prefix
            config = [trace_hash([extra, import_hash]), libraries]
            if platform is not None:
                config.append(platform)
            current = trace_hash([*config, lean, source_hash, options, mode, module, package, args])
            if current != obj.compiler_hash:
                raise ValueError(f'compiler input hash differs from prepared configuration: {name}')
            self.exports[name] = exports
            self.inputs[name] = obj
            self.compiler_stamps[obj.source] = self.text_hashes[obj.source][0]
            self.compiler_stamps.update((path, self.hashes[path][0]) for path in obj.parts)

    def verify_current(self):
        """Reject a compile or edit racing this invocation's snapshot before publishing its results."""
        for path, stamp in self.compiler_stamps.items():
            if file_stamp(path) != stamp:
                raise ValueError(f'compiler input changed during report production: {path}')

    def file_hash(self, path):
        path = Path(path)
        self._hash_files([path], [])
        return self.hashes[path][1]

    def export_input(self, name):
        """The allArtsTrace.mix legacyTransTrace shared by report and judgeInputs facets."""
        rows = [[name.replace('.', '/') + '.' + suffix, digest]
                for suffix, digest in zip(PARTS, self.inputs[name].parts.values())]
        rows.append([name + ' transitive imports (legacy)', self.exports[name].trans['legacy']])
        return [name + ':importAllArts', rows]

    def document(self, name, source, utility_file, format_file, claims, judged, output_hash):
        """Produce a portable Lake .trace. Paths provided for hashing may be private staging paths."""
        if not is_hash(output_hash):
            raise ValueError('invalid report output hash')
        source = self.root / source
        roots = [name, *claims]
        if judged:
            roots.append(REGISTRY)
        self.prepare(roots, files=[source, utility_file, format_file])
        if source.resolve() != self.inputs[name].source.resolve():
            raise ValueError('report source differs from the compiled module: ' + name)
        base = '.lake/build/lean-inspector/'
        inputs = [['<nil>', NIL], ['<nil>', [
            [source.relative_to(self.root).as_posix(), self.file_hash(source)],
            [base + 'inputs/' + name + '.json', self.file_hash(utility_file)]]]]
        inputs.extend(self.export_input(dependency) for dependency in roots)
        inputs.append([base + 'report-format', self.file_hash(format_file)])
        return dict(synthetic=False, schemaVersion='2025-09-10', outputs=output_hash + '.zip',
                    log=[], inputs=inputs, depHash=input_hash(inputs))

    def matches(self, archive, expected):
        """Check a published triplet, including its actual ZIP bytes. Trust/authentication is the caller's."""
        archive = Path(archive)
        try:
            actual = read_metadata(Path(str(archive) + '.trace'))
            digest = self.file_hash(archive)
            return (actual['outputs'] == expected['outputs'] == digest + '.zip'
                    and Path(str(archive) + '.hash').read_bytes() == digest.encode('ascii')
                    and actual['depHash'] == expected['depHash']
                    and (actual['synthetic'] or matching_tree(actual['inputs'], expected['inputs'])))
        except (OSError, ValueError, RecursionError):
            return False
