"""Compose scoped report facts from the current module and direct cached report inputs."""

import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
import zipfile

import materials
import publication as public


SCHEMA = 'lean-report-root-facts-v1'
SELECTION = 'lean-report-fact-selection-v1'
MODULE = re.compile(r"[A-Za-z_][A-Za-z0-9_']*(?:\.[A-Za-z_][A-Za-z0-9_']*)*")
KEY = re.compile('[a-f0-9]{64}')
FIELDS = ('name', 'name_key', 'kind', 'include_in_statement', 'axioms', 'statement_id', 'type_sha256')


def facts_path(build, name):
    if not MODULE.fullmatch(name):
        raise ValueError('invalid report fact module')
    return Path(build) / 'lean-inspector/report-facts' / (name + '.json.gz')


def read(build, name, input_key):
    if not KEY.fullmatch(input_key):
        raise ValueError('invalid report fact input')
    try:
        with gzip.open(facts_path(build, name), 'rt', encoding='utf-8') as stream:
            bundle = json.load(stream, object_pairs_hook=materials.unique_object)
    except FileNotFoundError:
        return None
    if bundle['schema'] != SCHEMA or bundle['input'] != input_key or bundle['module'] != name:
        return None
    if name not in bundle['facts']:
        raise ValueError('missing report root facts: ' + name)
    return bundle


def available(build, name, input_key):
    return read(build, name, input_key) is not None


def selected():
    manifest = os.environ.get('STRATALINT_REPORT_FACT_SELECTION')
    if not manifest:
        return {}
    selection = public.read_json(Path(manifest).read_bytes())
    if selection['schema'] != SELECTION or not isinstance(selection['keys'], dict):
        raise ValueError('invalid restored report fact selection')
    if any(not MODULE.fullmatch(n) or not KEY.fullmatch(key) for n, key in selection['keys'].items()):
        raise ValueError('invalid restored report fact address')
    return selection['keys']


def module_zip(build, name, expected=None):
    base = Path(build) / 'lean-inspector'
    for directory in ('modules', 'report-candidates'):
        path = base / directory / (name + '.zip')
        if path.is_file():
            if expected is not None:
                with zipfile.ZipFile(path) as outer, outer.open(public.RAW) as raw:
                    if hashlib.file_digest(raw, 'sha256').hexdigest() != expected:
                        continue
            return path
    return None


def compact(row, origin):
    public.require_module_keys(row)
    public.check_origin(origin, row)
    # Axiom closures recur across thousands of declarations. The fact table
    # preserves their originating declarations and typed identities.
    axioms = []
    indexes = {}
    declarations = []
    for decl in row['declarations']:
        values = [decl[k] for k in FIELDS]
        ax = tuple(decl['axioms'])
        if ax not in indexes:
            indexes[ax] = len(axioms)
            axioms.append(ax)
        values[4] = indexes[ax]
        declarations.append(values)
    return dict(header={k: v for k, v in row.items() if k != 'declarations'},
                axioms=axioms, declarations=declarations, origin=origin)


def expand(fact):
    declarations = []
    for values in fact['declarations']:
        decl = dict(zip(FIELDS, values, strict=True))
        decl['axioms'] = list(fact['axioms'][decl['axioms']])
        declarations.append(decl)
    return dict(fact['header'], declarations=declarations)


def own_fact(path, name):
    with zipfile.ZipFile(path) as archive:
        report = public.read_json(archive.read(public.RAW))
        origin = public.read_json(archive.read(public.RAW + '.provenance.json'))
    if report['schema'] != materials.REPORT_SCHEMA or len(report['modules']) != 1:
        raise ValueError('invalid module report')
    row, = report['modules']
    if row['module'] != name:
        raise ValueError('module report differs from requested facts: ' + name)
    return compact(row, origin)


def merge(facts, incoming):
    for name, row in incoming.items():
        previous = facts.setdefault(name, row)
        if previous['origin']['report_sha256'] != row['origin']['report_sha256']:
            raise ValueError('cached report inputs disagree on ' + name)


def compose(build, name, input_key, parents):
    """Return False if a required direct fact or this module's report is absent."""
    path = facts_path(build, name)
    if not KEY.fullmatch(input_key) or name in parents:
        raise ValueError('invalid report fact input or cycle')
    facts = {}
    for dep, key in sorted(parents.items()):
        bundle = read(build, dep, key)
        if bundle is None:
            return False
        merge(facts, bundle['facts'])
    if name in facts:
        raise ValueError('cycle in report facts: ' + name)
    archive = module_zip(build, name)
    if archive is None:
        return False
    facts[name] = own_fact(archive, name)
    root = dict(schema=SCHEMA, module=name, input=input_key, facts=facts)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as output:
        tmp = Path(output.name)
        try:
            with gzip.GzipFile(filename='', mode='wb', fileobj=output, mtime=0, compresslevel=1) as compressed:
                compressed.write(json.dumps(root, ensure_ascii=False, separators=(',', ':'), sort_keys=True).encode('utf-8'))
            output.close()
            os.replace(tmp, path)
        finally:
            tmp.unlink(missing_ok=True)
    return True


def frontier(build, roots, scope, utility_inputs, selected_keys):
    """Follow missed inputs and stop each branch at its first published fact."""
    graph = {r['module']: r['imports'] for r in scope['dependencies']}
    owners = {r['source_path']: r['module'] for r in scope['modules']}
    members = set(owners.values())
    pending = list(roots)
    for row in utility_inputs:
        if owners.get(row['modulePath']) in roots:
            pending.extend(row['inputModules'])
    facts, hits, visited = {}, [], set()
    while pending:
        name = pending.pop()
        if name in visited or name not in graph:
            continue
        visited.add(name)
        if name in selected_keys:
            bundle = read(build, name, selected_keys[name])
            if bundle:
                merge(facts, bundle['facts'])
                hits.append(name)
                continue
        pending.extend(graph[name])
    # A utility's claim can be selected independently of its module's imports.
    # The source-derived scope is authoritative for both additions and exclusions.
    return {n: facts[n] for n in facts.keys() & members}, sorted(hits)


def material_names(value, declarations, required):
    if isinstance(value, list):
        for item in value:
            material_names(item, declarations, required)
    elif isinstance(value, dict):
        binding = value.get('source_binding', {})
        if 'definition_entry' in binding:
            entry = binding['definition_entry']
            owner = entry.get('owner')
            # A registration can live outside the theorem's module. Its own
            # inputs identify the named theorem and definition in that owner.
            for item in value.get('extraction_inputs', []):
                if item.get('owner') == owner and (name := item.get('name')) in declarations.get(owner, {}):
                    required.setdefault(owner, set()).add(declarations[owner][name])
        for item in value.values():
            if isinstance(item, (dict, list)):
                material_names(item, declarations, required)


def named_materials(facts, roots):
    declarations = {n: {d[0]: d[-1] for d in fact['declarations']} for n, fact in facts.items()}
    required = {n: set(declarations[n].values()) for n in roots if n in facts}
    for fact in facts.values():
        material_names(fact['header'].get('information_templates', []), declarations, required)
    return required


def write_materials(destination, paths, facts, required):
    import io
    import native

    written = set()
    with zipfile.ZipFile(destination, 'w') as output:
        for name, addresses in sorted(required.items()):
            wanted = {'sha256/' + a.removeprefix('sha256:') for a in addresses} - written
            if not wanted:
                continue
            with zipfile.ZipFile(paths[name]) as outer:
                # The protected fact names the precise module row. Check it
                # before consuming material from an independently restored ZIP.
                data = outer.read(public.RAW)
                if hashlib.sha256(data).hexdigest() != facts[name]['origin']['report_sha256']:
                    raise ValueError('named material owner differs from published report: ' + name)
                packed = outer.read(public.RAW + '.materials.zip')
            with zipfile.ZipFile(io.BytesIO(packed)) as archive:
                for entry in sorted(wanted):
                    info = archive.getinfo(entry)
                    compressed = native.compressed_member(archive, info)
                    native.append_compressed(output, info, compressed)
                    written.add(entry)


def selected_rows():
    manifest = os.environ.get('STRATALINT_REPORT_FACT_SELECTION')
    if not manifest:
        return {}
    value = public.read_json(Path(manifest).read_bytes())
    rows = value.get('rows', {}) if value['schema'] == SELECTION else {}
    if not isinstance(rows, dict) or any(not MODULE.fullmatch(n) or not KEY.fullmatch(key) for n, key in rows.items()):
        raise ValueError('invalid protected module report digests')
    return rows
