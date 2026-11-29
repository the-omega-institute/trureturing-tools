"""Produce module report archives from a prepared workspace inside its cache guard."""
from dataclasses import dataclass
import fcntl
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

import materials
import native
import publication as public
from report_trace import ReportTraces


REGISTRY = 'LeanInformationAudit.TemplateEnrollment'


@dataclass
class Module:
    name: str
    source: Path
    utility: Path
    claims: list
    archive: Path
    judged: bool = False

    def document(self, traces, fmt, digest):
        return traces.document(self.name, self.source, self.utility, fmt, self.claims, self.judged, digest)


def archived_projection(path, module):
    with zipfile.ZipFile(path) as archive:
        entries = public.bundle_members(archive, native.ROW_SUFFIXES)
        with public.open_zip_member(archive, entries[public.RAW + '.provenance.json']) as stream:
            origin = public.read_json(stream.read())
    if origin['module'] != module.name:
        raise ValueError('report archive names a different module')
    public.validate_input_projection(origin['input_projection'], module.name)
    return origin['input_projection']


def module_inputs(root, scope, utilities):
    by_path = {}
    selection = public.selection.Selection(root)
    for u in utilities:
        path = u['modulePath']
        if path in by_path:
            raise ValueError('duplicate utility obligation: ' + path)
        if 'sha256:' + public.digest(selection.safe_file(u['claimSourcePath'])) != u['claimSourceSha256']:
            raise ValueError('stale authoritative claim source: ' + path)
        by_path[path] = u
    base = native.state(root)
    modules = []
    for row in scope['modules']:
        name, source = row['module'], row['source_path']
        records = [by_path[source]] if source in by_path else []
        claims = sorted({u['claimModule'] for u in records})
        utility = base / 'inputs' / (name + '.json')
        native.write_if_changed(utility, materials.canonical_json(
            dict(utilities=records, claims=claims, source_path=source)))
        modules.append(Module(name, root / source, utility, claims, base / 'modules' / (name + '.zip')))
    return modules


def compatible_hits(modules, traces, fmt, root):
    hits = {}
    candidates = {}
    staged = native.state(root) / 'report-candidates'
    for m in modules:
        paths = (m.archive, staged / m.archive.name)
        candidates[m.name] = [path for path in paths
                              if path.is_file() and Path(str(path) + '.trace').is_file()]
    traces.prepare([], files=[path for paths in candidates.values() for path in paths])
    for m in modules:
        projection = native.input_projection(root, m.name)
        for path in candidates[m.name]:
            try:
                if archived_projection(path, m) != projection:
                    continue
                document = m.document(traces, fmt, traces.file_hash(path))
                if traces.matches(path, document):
                    hits[m.name] = path
                    break
            except (KeyError, ValueError, OSError, TypeError, zipfile.BadZipFile):
                continue
    return hits


def dependency_sources(module, graph, selected):
    pending = [module.name, *module.claims]
    seen, paths = set(), set()
    while pending:
        name = pending.pop()
        if name in seen or name not in graph:
            continue
        seen.add(name)
        row = graph[name]
        if name == module.name or name not in selected:
            paths.add(row['source_path'])
        pending.extend(row['imports'])
    return sorted(paths)


def classify(root, workspace, missing, directory, environment):
    base = native.state(root) / 'judge-inputs'
    base.mkdir(parents=True, exist_ok=True)
    request = directory / 'discover.json'
    request.write_bytes(materials.canonical_json([
        [m.name, str(workspace.olean_for(m.name)), str(base / (m.name + '.json'))] for m in missing]))
    subprocess.run([str(workspace.discovery), '--batch', str(request)], cwd=root, env=environment, check=True)
    for m in missing:
        m.judged = bool(native.input_projection(root, m.name)['inputs'])


def extract(root, workspace, modules, scope, scratch, environment):
    graph = {row['module']: row for row in scope['dependencies']}
    selected = {row['module'] for row in scope['modules']}
    requests = []
    for m in modules:
        paths = dependency_sources(m, graph, selected)
        native.write_if_changed(Path(str(m.utility) + '.sources.json'), materials.canonical_json(paths))
        requests.append(['produce', [str(root), m.name, str(m.source), str(m.utility),
                         str(workspace.executable), str(scratch / m.archive.name)]])
    workers = environment.get('STRATALINT_NATIVE_REPORT_WORKERS', '1')
    if workers not in ('1', '2'):
        raise ValueError('STRATALINT_NATIVE_REPORT_WORKERS must be 1 or 2')
    size = native.NATIVE_BATCH_MODULES
    batches = [requests[i:i + size] for i in range(0, len(requests), size)]
    for i in range(0, len(batches), int(workers)):
        groups = batches[i:i + int(workers)]
        parallel = len(groups) == 2
        request = scratch / 'requests.json'
        request.write_bytes(materials.canonical_json(groups if parallel else groups[0]))
        command = [sys.executable, '-B', native.__file__]
        if not parallel:
            subprocess.run([*command, 'batch', str(request)], cwd=root, env=environment, check=True)
            continue
        with subprocess.Popen([*command, 'windows', str(request)], cwd=root, env=environment,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as proc:
            try:
                for index in range(len(groups)):
                    if proc.stdout.readline().strip() != f'ready {index}':
                        raise ValueError('native report group failed before publication')
                    proc.stdin.write(f'committed {index}\n')
                    proc.stdin.flush()
                if proc.wait():
                    raise ValueError('parallel native report extraction failed')
            finally:
                proc.stdin.close()


def produce_modules(root, scope, utilities, workspace, snapshot, *, environment):
    root = Path(root)
    modules = module_inputs(root, scope, utilities)
    base = native.state(root)
    fmt = base / 'report-format'
    native.write_if_changed(fmt, (public.selection.REPORT_FORMAT + '\n').encode('ascii'))
    environment = dict(environment, LEAN_PATH=os.pathsep.join(map(str, workspace.search_path)))
    traces = ReportTraces(root, workspace, environment=environment)
    traces.prepare([name for m in modules for name in [m.name, *m.claims]],
                   files=[fmt, *(m.source for m in modules), *(m.utility for m in modules)])
    (base / 'modules').mkdir(parents=True, exist_ok=True)
    snapshot.mkdir()
    with (base / 'report-candidates.lock').open('a+b') as lock, tempfile.TemporaryDirectory(
            prefix='.direct-', dir=base) as directory:
        fcntl.flock(lock, fcntl.LOCK_SH)
        scratch = Path(directory)
        classify(root, workspace, modules, scratch, environment)
        if any(m.judged for m in modules):
            traces.prepare([REGISTRY])
        hits = compatible_hits(modules, traces, fmt, root)
        missing = [m for m in modules if m.name not in hits]
        if missing:
            extract(root, workspace, missing, scope, scratch, environment)
        pending = [(m, hits.get(m.name, scratch / m.archive.name)) for m in modules]
        traces.prepare([], files=[path for _, path in pending])
        traces.verify_current()
        for m, path in pending:
            if path != m.archive:
                digest = traces.file_hash(path)
                document = m.document(traces, fmt, digest)
                if path.parent != scratch:
                    copy = scratch / m.archive.name
                    shutil.copyfile(path, copy)
                    path = copy
                os.replace(path, m.archive)
                native.write_if_changed(Path(str(m.archive) + '.hash'), digest.encode('ascii'))
                native.write_if_changed(Path(str(m.archive) + '.trace'), materials.canonical_json(document))
            # The aggregator reads immutable files after the cache guard is released.
            private = snapshot / m.archive.name
            try:
                os.link(m.archive, private)
            except OSError:
                shutil.copyfile(m.archive, private)
    return [str(snapshot / m.archive.name) for m in modules]
