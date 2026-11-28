"""Compare Lake's recorded import edges with the compiler artifacts selected for release."""

import json
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile

from lean_artifact_inventory import compiler_path
from lean_module_shards import ARTIFACT_HASH_READER

HEX = re.compile(r'[0-9a-f]{16}')
TRANSITIVE = re.compile(r'(.+) transitive imports \((public|meta|all|legacy)\)')
ARTS = {'public': ':importArts', 'meta': ':importArts (meta)',
        'all': ':importAllArts', 'legacy': ':importAllArts'}
PARTS = ('olean', 'olean.server', 'olean.private', 'ir.sig', 'ir')
NIL = '00000000000006bb'


def trace_hash(parts):
    # Lake.Hash.nil and lean_uint64_mix_hash in the pinned Lean runtime.
    multiplier = 0xc6a4a7935bd1e995
    mask = (1 << 64) - 1
    result = int(NIL, 16)
    for item in parts:
        k = (int(item, 16) * multiplier) & mask
        result = ((result ^ k ^ (k >> 47) ^ multiplier) * multiplier) & mask
    return f'{result:016x}'


def pairs(tree):
    return isinstance(tree, list) and all(isinstance(item, list) and len(item) == 2
                                           and isinstance(item[0], str) for item in tree)


def section(tree, name):
    if pairs(tree):
        values = [value for caption, value in tree if caption == name]
        if len(values) == 1:
            return values[0]
    return None


def read_edges(document, modern):
    imports = section(section(document.get('inputs'), 'deps'), 'imports')
    if imports == NIL:
        return []
    if not pairs(imports) or not imports or len(imports) % 2:
        return None
    edges = []
    for (caption, trans), (label, arts) in zip(imports[::2], imports[1::2], strict=True):
        match = TRANSITIVE.fullmatch(caption)
        if not match:
            return None
        name, mode = match.groups()
        if (modern == (mode == 'legacy') or label != name + ARTS[mode]
                or not is_hash(trans) or not is_hash(arts)):
            return None
        edges.append([name, mode, trans, arts])
    return edges


def empty_trace(value):
    if value == NIL:
        return True
    return pairs(value) and all(empty_trace(child) for _, child in value)


def is_hash(value):
    return isinstance(value, str) and HEX.fullmatch(value) is not None


def valid_record(record):
    return (isinstance(record, dict) and set(record) == {'parts', 'imports', 'native'}
            and isinstance(record['parts'], list) and len(record['parts']) in (1, 5)
            and all(is_hash(h) for h in record['parts']) and type(record['native']) is bool
            and isinstance(record['imports'], list)
            and all(isinstance(e, list) and len(e) == 4 and isinstance(e[0], str) and e[0]
                    and isinstance(e[1], str) and e[1] in ARTS
                    and (e[1] == 'legacy') == (len(record['parts']) == 1)
                    and is_hash(e[2]) and is_hash(e[3]) for e in record['imports']))


def trace_record(document, native):
    if (not isinstance(document, dict) or document.get('synthetic') is not False
            or document.get('schemaVersion') != '2025-09-10'):
        return None
    outputs = document.get('outputs')
    if not isinstance(outputs, dict) or type(modern := outputs.get('m')) is not bool:
        return None
    oleans = outputs.get('o')
    if not isinstance(oleans, list) or len(oleans) != (3 if modern else 1):
        return None
    descriptors = [*oleans, outputs.get('rs'), outputs.get('r')] if modern else oleans
    parts = []
    for item, suffix in zip(descriptors, PARTS):
        if not isinstance(item, str) or not re.fullmatch('[0-9a-f]{16}\\.' + re.escape(suffix), item):
            return None
        parts.append(item[:16])
    edges = read_edges(document, modern)
    if edges is None:
        return None
    inputs = document['inputs']
    deps = section(inputs, 'deps')
    # Plugins, dynamic libraries and custom Lake prerequisites have their own
    # products. Their edges are outside the module import graph.
    native |= (not empty_trace(section(inputs, 'libs'))
               or any(not empty_trace(value) for label, value in deps if label != 'imports'))
    return {'parts': parts, 'imports': edges, 'native': native}


def archive_imports(archive, row, modules, names, *, root=None):
    """Read a digest-confirmed archive once. A missing/unsupported trace requires Lake validation."""
    if not set(names) <= set(row['members']) & modules.keys():
        raise ValueError('import evidence requested outside the indexed archive')
    entries = {str(compiler_path(name, modules[name], 'lib/lean', suffix)): (name, suffix)
               for name in names for suffix in ('trace', *PARTS, *(p + '.hash' for p in PARTS))}
    records = dict.fromkeys(names)
    with tempfile.TemporaryDirectory(dir=archive.parent) as temporary:
        directory = Path(temporary)
        files = {}
        sidecars = {}
        with tarfile.open(archive, 'r|gz', bufsize=256 * 1024) as bundle:
            for entry in bundle:
                key = entries.get(entry.name)
                if key is None:
                    continue
                if key in files or key in sidecars or not entry.isfile():
                    raise ValueError('invalid archived compiler artifact: ' + entry.name)
                if key[1].endswith('.hash'):
                    sidecars[key] = bundle.extractfile(entry).read(17)
                    continue
                # Paths from the archive never become local paths.
                output = directory / str(len(files))
                files[key] = output
                with output.open('xb') as stream:
                    shutil.copyfileobj(bundle.extractfile(entry), stream)
        expected = {}
        traces = {}
        for name in names:
            trace = files.get((name, 'trace'))
            if not trace:
                continue
            module = modules[name]
            native = bool(module.extra_builds or module.conditional_backends or module.plugin_input)
            try:
                record = trace_record(json.loads(trace.read_bytes()), native)
            except (ValueError, RecursionError):
                continue
            if record is None:
                continue
            hashes = dict(zip(PARTS, record['parts']))
            if any((name, part) not in files or sidecars.get((name, part + '.hash')) != digest.encode('ascii')
                   for part, digest in hashes.items()):
                continue
            for part, digest in hashes.items():
                expected[name, part] = digest
            traces[name] = trace
            records[name] = record
        if expected:
            request = {'files': [str(files[key].absolute()) for key in expected],
                       'localTraces': [str(path.absolute()) for path in traces.values()],
                       'traces': []}
            output = subprocess.run(['lean', '--run', str(ARTIFACT_HASH_READER)], input=json.dumps(request),
                                    text=True, cwd=root, check=True, stdout=subprocess.PIPE)
            readings = output.stdout.splitlines()
            for ((name, _), digest), actual in zip(expected.items(), readings[:len(expected)], strict=True):
                if digest != actual:
                    records[name] = None
            for name, status in zip(traces, readings[len(expected):], strict=True):
                if status != 'valid':
                    records[name] = None
    return records


def export_hashes(record):
    """Compute the facets determined by this artifact and the archived ordered inputs."""
    parts = record['parts']
    plain = trace_hash(parts[:1])
    outputs = {'public': plain, 'meta': trace_hash([parts[0], *parts[3:]]), 'all': trace_hash(parts)}
    outputs['legacy'] = outputs['all']
    # A legacy module's build sees every import as legacy. A modern module's build
    # uses its declared modes (the same fold used by Lake for 'all'). Other export
    # modes may use different import levels or filter private imports.
    edges = record['imports']
    mode = 'legacy' if len(parts) == 1 else 'all'
    trans = {mode: trace_hash(h for _, _, t, a in edges for h in (t, a))}
    if not edges:
        trans = dict.fromkeys(ARTS, NIL)
    elif all(edge[1] == 'meta' for edge in edges):
        trans['meta'] = trans[mode]
    return outputs, trans


def mismatched_imports(records, graph):
    """Return definite mismatches and modules whose project imports need native Lake validation."""
    mismatches, unknown = set(), set()
    exports = {name: export_hashes(record) for name, record in records.items() if valid_record(record)}
    for name, dependencies in graph.items():
        if name not in exports:
            unknown.add(name)
            continue
        record = records[name]
        edges = record['imports']
        if record['native'] or {e[0] for e in edges if e[0] in graph} != set(dependencies):
            unknown.add(name)
        for dep, mode, trans, arts in edges:
            if dep not in graph:
                continue
            if dep not in exports:
                unknown.add(name)
                continue
            outputs, transitive = exports[dep]
            if outputs[mode] != arts or (mode in transitive and transitive[mode] != trans):
                mismatches.add(name)
            elif mode not in transitive:
                unknown.add(name)
    return mismatches, unknown - mismatches
