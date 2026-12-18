#!/usr/bin/env python3
"""Produce and verify explicit-root reports through Lake's existing module facets.

Lake alone decides module artifact reuse. Scoped sidecars bind a completed
report to independent roots, source inputs, configuration and execution inputs;
they are never a whole-report cache or an alternative compilation authority.
"""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile

import build_work
import cached_roots
import materials
import native
import publication as public

SCHEMA = 'stratalint-scoped-lean-report-v2'
FACT_SCHEMA = 'stratalint-scoped-lean-report-facts-v1'
PROVENANCE_SCHEMA = 'stratalint-scoped-lean-report-provenance-v1'
ATTESTATION_SCHEMA = 'stratalint-scoped-lean-report-input-attestation-v1'
MODULE = re.compile(r"[A-Za-z_][A-Za-z0-9_']*(?:\.[A-Za-z_][A-Za-z0-9_']*)*")


def parse_targets(value):
    roots = value.split()
    if not roots or any(not MODULE.fullmatch(name) for name in roots):
        raise ValueError('scoped report requires explicit nonempty Lean module roots')
    return sorted(set(roots))


def check_destination(repository, report):
    report = Path(report)
    canonical = Path(repository) / '.lake/build/stratalint/raw-lean-report.json'
    protected = [public.member(canonical, suffix) for suffix in (*public.SUFFIXES, '.reuse.json')]
    protected.append(native.state(repository) / 'report.zip')
    protected.append(Path(repository) / '.lake/lean-report-seed-base.json')
    for suffix in public.SUFFIXES:
        path = public.member(report, suffix)
        if any(path.resolve() == member.resolve()
                or path.exists() and member.exists() and path.samefile(member) for member in protected):
            raise ValueError('scoped output must not overwrite the canonical full report or its sidecars/receipt')
        if path.is_symlink():
            raise ValueError('scoped output must not traverse sidecar symlinks')


def check_scope(repository, scope, roots=None):
    materials.require_keys(scope, {'roots', 'modules', 'dependencies'}, 'scoped module selection')
    materials.require_sorted_strings(scope['roots'], 'scoped roots')
    if not scope['roots'] or roots is not None and scope['roots'] != roots:
        raise ValueError('scoped roots do not match the independent request')
    selection = public.selection.Selection(repository)
    registered = selection.modules()
    allowed = set(selection.dependency_sources())
    maps = []
    for kind in ('modules', 'dependencies'):
        rows = scope[kind]
        if not isinstance(rows, list) or not rows:
            raise ValueError('empty scoped membership')
        by_name, paths = {}, set()
        previous = None
        for row in rows:
            materials.require_keys(row, {'module', 'source_path', 'imports'}, 'scoped source')
            name, path = row['module'], row['source_path']
            if (not isinstance(name, str) or not MODULE.fullmatch(name)
                    or not isinstance(path, str) or path not in allowed
                    or path in paths or previous is not None and name <= previous):
                raise ValueError('invalid scoped module/source membership')
            selection.safe_file(path)
            materials.require_sorted_strings(row['imports'], 'scoped source imports for ' + name)
            if kind == 'modules' and registered.get(name) != path:
                raise ValueError('scoped source is not a registered report module')
            by_name[name] = row
            paths.add(path)
            previous = name
        maps.append(by_name)
    modules, dependencies = maps
    if (not set(scope['roots']) <= modules.keys()
            or any(dependencies.get(name) != row for name, row in modules.items())
            or set(modules) != dependencies.keys() & registered.keys()):
        raise ValueError('incomplete scoped report membership')
    return selection


def runtime_targets(names):
    targets = set()
    # The registry is needed by scopes with typed audit inputs.
    if names.intersection({'LeanInformationAuditInterface.Contract.Catalog',
                           'LeanInformationAuditInterface.Contract.Registration'}):
        targets.add('+LeanInformationAudit.TemplateEnrollment')
    return targets


def preparation_targets(scope):
    roots = scope['roots']
    # Lake builds imports transitively. Keep external utility roots even when
    # they are absent from the requested modules' import closures.
    dependencies = scope['dependencies']
    imported = {name for row in dependencies for name in row['imports']}
    names = {row['module'] for row in dependencies}
    # A bare Lake target can name an entire library with the same name.
    targets = {'+' + name for name in (names - imported) | set(roots)}
    targets.update(runtime_targets(names))
    return sorted(targets)


def selected_utilities(scope, utilities):
    paths = {row['source_path'] for row in scope['modules']}
    return sorted((entry for entry in utilities if entry['modulePath'] in paths),
                  key=lambda entry: entry['modulePath'])


def capture(repository, scope, utilities=()):
    """Data identity for verification, never a module reuse decision."""
    inputs = check_scope(repository, scope)
    execution = inputs.data.get('report_execution')
    if execution is None:
        raise ValueError('scoped report execution inputs must be registered')
    paths = sorted({row['source_path'] for row in scope['dependencies']}
                   | set(inputs.expand('config_inputs')))
    files = {path: public.digest(inputs.safe_file(path)) for path in paths}
    return dict(schema=SCHEMA, report_format=public.selection.REPORT_FORMAT,
        scope=scope, files=files, utilities=selected_utilities(scope, utilities),
        execution=dict(toolchain=execution['toolchain'], tools=execution['tools'],
            platform={name: getattr(platform, name)() for name in execution['platform']},
            environment={name: os.environ.get(name, '') for name in execution['environment']}))


def input_sha(inputs):
    return hashlib.sha256(materials.canonical_json(inputs)).hexdigest()


def write_sidecars(report, inputs, origins, *, protected_facts=False):
    sha = public.digest(report)
    public.member(report, '.sha256').write_text(f'{sha}  {Path(report).name}\n', encoding='ascii')
    public.member(report, '.input.attestation').write_text(
        f'schema={ATTESTATION_SCHEMA}\ninput_sha256={input_sha(inputs)}\nreport_sha256={sha}\n', encoding='ascii')
    public.member(report, '.provenance.json').write_bytes(materials.canonical_json(dict(
        schema=PROVENANCE_SCHEMA, inputs=inputs, report_sha256=sha, module_origins=origins,
        **({'protected_facts': True} if protected_facts else {}))))


def validate_bundle(report, repository, scope, *, utilities=(), expected=None):
    """Validate completed scoped bytes against independently discovered roots."""
    report = Path(report)
    public._require_bundle_files(report)
    sha = public.digest(report)
    if public.member(report, '.sha256').read_text(encoding='ascii') != f'{sha}  {report.name}\n':
        raise ValueError('scoped report SHA mismatch')
    provenance = public.read_json(public.member(report, '.provenance.json').read_bytes())
    protected_facts = isinstance(provenance, dict) and provenance.get('protected_facts') is True
    fields = {'schema', 'inputs', 'report_sha256', 'module_origins'}
    materials.require_keys(provenance, fields | ({'protected_facts'} if protected_facts else set()), 'scoped provenance')
    current = capture(repository, scope, utilities)
    if (provenance['schema'] != PROVENANCE_SCHEMA or provenance['report_sha256'] != sha
            or provenance['inputs'] != current or expected is not None and expected != current):
        raise ValueError('stale scoped input/provenance')
    attestation = (f'schema={ATTESTATION_SCHEMA}\ninput_sha256={input_sha(current)}\nreport_sha256={sha}\n')
    if public.member(report, '.input.attestation').read_text(encoding='ascii') != attestation:
        raise ValueError('invalid scoped input attestation')
    origins = provenance['module_origins']
    wanted = {row['module']: row for row in scope['modules']}
    materials.require_keys(origins, set(wanted), 'scoped production origins')
    obligations = {entry['modulePath']: entry for entry in current['utilities']}
    seen = set()
    template_inputs = public.selection.Selection(repository)
    for row in public.validated_rows(report, public.member(report, '.materials.zip'),
            schema=FACT_SCHEMA if protected_facts else SCHEMA,
            trusted=cached_roots.selected_rows() if protected_facts else None, required=scope['roots']):
        name = row['module']
        source = wanted.get(name)
        if (source is None or row['source_path'] != source['source_path']
                or row['source_sha256'] != 'sha256:' + current['files'][source['source_path']]
                or row['imports'] != source['imports']):
            raise ValueError('scoped source/import membership mismatch')
        public.check_origin(origins[name], row)
        public.validate_template_sources([row], repository, inputs=template_inputs)
        obligation = obligations.get(row['source_path'])
        evidence = row.get('utility_refutation')
        if obligation is None:
            if evidence is not None:
                raise ValueError('unexpected scoped utility evidence')
        elif evidence is None or any(evidence.get(field) != obligation[raw] for raw, field in (
                ('claimGid', 'claim_gid'), ('claimSourcePath', 'claim_source_path'),
                ('claimSourceSha256', 'claim_source_sha256'), ('resultGid', 'result_gid'))):
            raise ValueError('scoped utility evidence mismatch')
        seen.add(name)
    if seen != set(wanted):
        raise ValueError('incomplete scoped report membership')


@contextmanager
def local_phase_output(stdout, stderr):
    # Native children inherit these descriptors as well as Python's own prints.
    sys.stdout.flush()
    sys.stderr.flush()
    out, err = os.dup(1), os.dup(2)
    try:
        os.dup2(stdout.fileno(), 1)
        os.dup2(stderr.fileno(), 2)
        yield
    finally:
        sys.stdout.flush()
        sys.stderr.flush()
        os.dup2(out, 1)
        os.dup2(err, 2)
        os.close(out)
        os.close(err)


class Entry:
    def __init__(self, repository, temporary, logs, *, driver=None):
        self.root = Path(repository).resolve()
        self.temporary, self.logs = Path(temporary), Path(logs)
        self.workspace = None
        self.environment = dict(os.environ, FULL_BUILD='0')
        self.driver = driver or self.environment.get('STRATALINT_SCOPED_REPORT_DRIVER', 'direct')
        if self.driver not in ('lake', 'direct'):
            raise ValueError('STRATALINT_SCOPED_REPORT_DRIVER must be lake or direct')
        self.lake = self.environment.get('LAKE_BIN') or shutil.which('lake')
        self.producer = self.environment.get('STRATALINT_LEAN_PRODUCER_DLL')

    def phase(self, name, command, *, environment=None):
        out, err = self.logs / (name + '.stdout.log'), self.logs / (name + '.stderr.log')
        print('LEAN_INSPECTOR_PHASE phase=' + name + ' status=started', file=sys.stderr, flush=True)
        with out.open('wb') as stdout, err.open('wb') as stderr:
            if callable(command):
                with local_phase_output(stdout, stderr):
                    try:
                        command()
                    except BaseException:
                        (self.logs / (name + '.exit.log')).write_text('1\n')
                        raise
                result = subprocess.CompletedProcess(name, 0)
            else:
                result = subprocess.run(command, cwd=self.root,
                    env=environment or self.environment, stdout=stdout, stderr=stderr)
        (self.logs / (name + '.exit.log')).write_text(str(result.returncode) + '\n')
        if result.returncode:
            sys.stderr.write(out.read_text(errors='replace') + err.read_text(errors='replace'))
            raise subprocess.CalledProcessError(result.returncode, command)
        print('LEAN_INSPECTOR_PHASE phase=' + name + ' status=completed exit=0', file=sys.stderr, flush=True)
        return out

    def provision(self):
        workspace_producer = self.root / 'tools/StrataLint.Lean/bin/Release/net10.0/StrataLint.Lean.dll'
        self.producer = self.producer or str(workspace_producer)
        if not Path(self.producer).is_absolute() or not Path(self.producer).is_file():
            raise ValueError(f'missing prebuilt producer {self.producer}; run make lean-report-prepare '
                             'with the selected LEAN_TARGETS first')
        if workspace_producer.exists() and workspace_producer.samefile(self.producer):
            self.phase('producer-check', [sys.executable, '-B', str(Path(native.__file__)),
                                          'check-workspace-producer', str(self.root)])
        self.environment['STRATALINT_LEAN_PRODUCER_DLL'] = self.producer
        if self.driver == 'direct':
            return
        if not self.lake or not Path(self.lake).is_absolute() or not os.access(self.lake, os.X_OK):
            raise ValueError('an installed Lake toolchain is required (LAKE_BIN)')
        self.environment['LAKE_BIN'] = self.lake

    def lake_workspace(self, *arguments):
        return [self.lake, '-d', str(self.root / 'tools/lean-inspector-reg'), *arguments]

    def guarded(self, *arguments):
        # Use the existing writer lock without provisioning compiler inputs.
        return ['/bin/bash', str(self.root / 'tools/scripts/worktree/lean-cache-run.sh'), '--prebuilt',
                *self.lake_workspace(*arguments)]

    def discover(self, roots, *, writer_owned=False, inputs=None):
        inputs = inputs or public.selection.Selection(self.root)
        inputs.validate('lean-report')
        if not set(roots) <= inputs.modules().keys():
            raise ValueError('scoped roots must be registered report modules')
        utility_file = self.phase('utility', ['dotnet', self.producer, 'lean-utility-input', '--with-scope',
            '--targets', ' '.join(roots)])
        # Each line is the original canonical JSON document, including its terminating newline.
        utility_bytes, scope_bytes = utility_file.read_bytes().splitlines(keepends=True)
        utility_file.write_bytes(utility_bytes)
        utilities = public.read_json(utility_bytes)
        if not isinstance(utilities, list):
            raise ValueError('utility input must be an array')
        for entry in utilities:
            materials.require_keys(entry, native.UTILITY_FIELDS, 'authoritative utility input')
            if any(not isinstance(value, str) or not value for value in entry.values()):
                raise ValueError('incomplete authoritative utility input')
        input_file = self.phase('utility-scope', lambda: sys.stdout.buffer.write(scope_bytes))
        utility_inputs = public.read_json(input_file.read_bytes())
        if not isinstance(utility_inputs, list):
            raise ValueError('utility scope input must be an array')
        for entry in utility_inputs:
            materials.require_keys(entry, {'modulePath', 'inputModules'}, 'authoritative utility scope input')
            if not isinstance(entry['modulePath'], str) or not entry['modulePath']:
                raise ValueError('incomplete authoritative utility scope input')
            materials.require_sorted_strings(entry['inputModules'], 'utility input modules')
            if any(not MODULE.fullmatch(name) for name in entry['inputModules']):
                raise ValueError('invalid utility input module')
        request, output = self.temporary / 'scope-request.json', self.temporary / 'selected-modules.json'
        data = dict(roots=roots, modules=sorted(inputs.modules()), utilities=utilities, utility_inputs=utility_inputs)
        if self.workspace is not None:
            from compiled_scope import discover_scope
            def read_scope():
                rows = discover_scope(self.root, data, module_sources=self.workspace.module_sources)
                output.write_bytes(materials.canonical_json(rows))
            self.phase('scope', read_scope)
        else:
            request.write_bytes(materials.canonical_json(data))
            workspace = self.lake_workspace if writer_owned else self.guarded
            self.phase('scope', workspace('script', 'run', 'leanInspector/reportScope', str(request), str(output)))
        scope = public.read_json(output.read_bytes())
        check_scope(self.root, scope, roots)
        self.environment['STRATALINT_INSPECTOR_SCOPE_FILE'] = str(output)
        self.environment['STRATALINT_INSPECTOR_UTILITY_INPUT'] = str(utility_file)
        return scope, utilities


def compiled_modules(root, logs):
    """Actual successful Lean build captions, separate from report extraction."""
    names = build_work.output_names(root / '.lake/build')
    result = set()
    # Match a complete target caption, not the first word of a compound job.
    expression = re.compile(r'^[^\s]+ \[[0-9]+/[0-9]+\](?: \(Optional\))? Built ([^\s()]+)(?: \([^()]*\))?$')
    for stream in ('stdout', 'stderr'):
        for line in (logs / ('report.' + stream + '.log')).read_text().splitlines():
            if match := expression.match(line):
                target, _, facet = match[1].partition(':')
                name = target.rsplit('/', 1)[-1]
                if facet in ('', 'lean') and name in names:
                    result.add(name)
    return sorted(result)


def produce(entry, output, scope, utilities):
    before = capture(entry.root, scope, utilities)
    shutil.copyfile(entry.temporary / 'selected-modules.json', entry.logs / 'selected-modules.json')
    for name in ('module-work.jsonl', 'native-work.jsonl', 'native-phases.jsonl'):
        (entry.logs / name).write_text('')
    entry.environment.update(STRATALINT_INSPECTOR_MODULE_WORK=str(entry.logs / 'module-work.jsonl'),
        STRATALINT_INSPECTOR_ACTIVITY=str(entry.logs / 'native-work.jsonl'),
        STRATALINT_INSPECTOR_PHASES=str(entry.logs / 'native-phases.jsonl'))
    keys = cached_roots.selected() if entry.workspace is not None else {}
    facts = {}
    explicit = set(scope['roots'])
    if keys:
        utility_inputs = public.read_json((entry.logs / 'utility-scope.stdout.log').read_bytes())
        paths = {r['source_path']: r['module'] for r in scope['modules']}
        for row in utility_inputs:
            if paths.get(row['modulePath']) in scope['roots']:
                explicit.update(row['inputModules'])
        facts, hits = cached_roots.frontier(entry.root / '.lake/build', explicit, scope, utility_inputs, keys)
        print(f'Protected Report facts: {len(hits)} selected hits cover {len(facts)} modules.', flush=True)
    all_names = {r['module'] for r in scope['modules']}
    missing = all_names - facts.keys()
    if entry.workspace is not None:
        from independent import produce_modules
        from report_trace import file_stamp
        artifacts_before = {}
        for row in scope['dependencies']:
            path = entry.workspace.olean_for(row['module'])
            artifacts_before[row['module']] = path, file_stamp(path)
        def read_modules():
            if not missing:
                return []
            options = {'wanted': missing} if facts else {}
            return produce_modules(entry.root, scope, utilities, entry.workspace, entry.temporary / 'archives',
                                   environment=entry.environment, **options)
        artifacts = []
        entry.phase('report', lambda: artifacts.extend(read_modules()))
    else:
        entry.phase('report', entry.guarded('build', ':moduleReports'))
        artifacts = [str(native.state(entry.root) / 'modules' / (row['module'] + '.zip'))
                     for row in scope['modules']]
    if capture(entry.root, scope, utilities) != before:
        raise ValueError('scoped inputs changed during report production')
    aggregate = entry.temporary / 'scoped-report.zip'
    phase_log = entry.environment['STRATALINT_INSPECTOR_PHASES']
    if facts:
        build = entry.root / '.lake/build'
        fresh = {Path(path).stem: Path(path) for path in artifacts}
        for name, path in fresh.items():
            facts[name] = cached_roots.own_fact(path, name)
        required = cached_roots.named_materials(facts, explicit | missing)
        paths = {name: fresh.get(name) or cached_roots.module_zip(build, name, facts[name]['origin']['report_sha256'])
                 for name in required}
        absent = {name for name, path in paths.items() if not path}
        if absent:
            named = produce_modules(entry.root, scope, utilities, entry.workspace,
                entry.temporary / 'named-archives', environment=entry.environment, wanted=absent)
            paths.update({Path(path).stem: Path(path) for path in named})
        report = entry.temporary / public.RAW
        with build_work.scoped_phase(phase_log, 'scoped-aggregation'):
            with report.open('wb') as stream:
                stream.write(b'{"modules": [')
                for index, name in enumerate(sorted(facts)):
                    if index:
                        stream.write(b', ')
                    stream.write(materials.canonical_json(cached_roots.expand(facts[name]))[:-1])
                stream.write(b'], "schema": ' + materials.canonical_json(FACT_SCHEMA)[:-1] + b'}\n')
            cached_roots.write_materials(public.member(report, '.materials.zip'), paths, facts, required)
            write_sidecars(report, before, {n: f['origin'] for n, f in facts.items()}, protected_facts=True)
    else:
        with build_work.scoped_phase(phase_log, 'scoped-aggregation'):
            native.aggregate(entry.root, aggregate, *artifacts, config=dict(
            modules=[row['module'] for row in scope['modules']], coordinates=before),
            schema=SCHEMA, write_sidecars=write_sidecars)
        report = public.unpack(aggregate, entry.temporary)
    def validator(staged):
        validate_bundle(staged, entry.root, scope, utilities=utilities, expected=before)
        if entry.workspace is not None:
            entry.workspace.verify_programs()
    with build_work.scoped_phase(phase_log, 'scoped-publication'):
        public.publish(report, output, validator=validator)
    work = [public.read_json(line) for line in (entry.logs / 'module-work.jsonl').read_text().splitlines()]
    extracted = sorted({row['module'] for row in work if row['operation'] == 'extract'})
    if entry.workspace is not None:
        compiled = sorted(name for name, (path, stamp) in artifacts_before.items()
                          if not path.is_file() or file_stamp(path) != stamp)
    else:
        compiled = compiled_modules(entry.root, entry.logs)
    discoveries = sorted({row['module'] for row in work if row['operation'] == 'discover'})
    observation = dict(selected_modules=len(scope['modules']), extracted_modules=len(extracted),
        compiled_modules=len(compiled), extracted_module_names=extracted, compiled_module_names=compiled,
        classified_modules=len(discoveries), classified_module_names=discoveries,
        compile_observation='scoped-olean-stat' if entry.workspace else 'lake-build-captions')
    if entry.workspace is not None:
        observation['compiler_outputs_observed'] = len(artifacts_before)
        observation['extraction_workers'] = max(
            (row['workers'] for row in work if row['operation'] == 'extraction-window'), default=0)
        for source in ('live', 'staged'):
            observation[source + '_report_hits'] = sorted(row['module'] for row in work
                if row['operation'] == 'reuse' and row['source'] == source)
        observation['report_cache_misses'] = {row['module']: row['rejected'] or row['reason']
            for row in work if row['operation'] == 'cache-miss'}
    (entry.logs / 'work.json').write_bytes(materials.canonical_json(observation))
    print('LEAN_INSPECTOR_SCOPED_WORK ' + json.dumps(observation, sort_keys=True), flush=True)
    print(f'SCOPED_LEAN_REPORT path={output} sha256={public.digest(output)}', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=('targets', 'produce', 'verify'))
    parser.add_argument('--repository', type=Path, required=True)
    parser.add_argument('--report', type=Path)
    parser.add_argument('--targets', required=True)
    parser.add_argument('--log-dir', type=Path)
    args = parser.parse_args()
    root = args.repository.resolve()
    roots = parse_targets(args.targets)
    output = None
    if args.command != 'targets':
        if args.report is None:
            parser.error('--report is required to produce or verify a report')
        output = root / args.report
        check_destination(root, output)
    # Input failures precede cache admission, output-directory creation and any report seal.
    inputs = public.selection.Selection(root)
    inputs.validate('lean-report')
    if not set(roots) <= inputs.modules().keys():
        raise ValueError('scoped roots must be registered report modules')
    if args.command == 'verify':
        public._require_bundle_files(output)
    with tempfile.TemporaryDirectory(prefix='stratalint-scoped-report.') as directory:
        temporary = Path(directory)
        startup_logs = temporary / 'logs'
        startup_logs.mkdir()
        entry = Entry(root, temporary, startup_logs, driver='lake' if args.command == 'targets' else None)
        if args.command == 'produce' and entry.driver == 'lake':
            public.member(output, '.input.attestation').unlink(missing_ok=True)
        entry.provision()
        if entry.driver == 'direct':
            request = temporary / 'request.json'
            request.write_bytes(materials.canonical_json(dict(command=args.command, roots=roots,
                output=str(output) if output else None, log_dir=str(args.log_dir) if args.log_dir else None)))
            subprocess.run(['dotnet', entry.producer, 'with-cache-reader', '--prebuilt', '--',
                            sys.executable, '-B', str(Path(__file__).with_name('direct_report.py')),
                            str(root), str(request)], cwd=root, env=entry.environment, check=True)
        else:
            run_entry(entry, args.command, roots, output, args.log_dir, inputs)


def run_entry(entry, command, roots, output, log_dir, inputs=None):
    # Keep scope discovery logs separate from publication and verification.
    scope, utilities = entry.discover(roots, inputs=inputs)
    if command == 'targets':
        print(' '.join(preparation_targets(scope)))
    elif command == 'verify':
        validate_bundle(output, entry.root, scope, utilities=utilities)
        print('SCOPED_LEAN_REPORT_VERIFIED path=' + str(output))
    else:
        logs = log_dir or Path(str(output) + '.logs')
        if not logs.is_absolute():
            logs = entry.root / logs
        logs.mkdir(parents=True, exist_ok=True)
        for path in entry.logs.iterdir():
            shutil.copyfile(path, logs / path.name)
        entry.logs = logs
        produce(entry, output, scope, utilities)


if __name__ == '__main__':
    try:
        main()
    except subprocess.CalledProcessError as error:
        print(f'lean-report-scoped: command failed with exit {error.returncode}', file=sys.stderr)
        sys.exit(error.returncode if 0 < error.returncode < 126 else 1)
    except (OSError, UnicodeError, ValueError, KeyError, TypeError, zipfile.BadZipFile) as error:
        print(f'lean-report-scoped: {error}', file=sys.stderr)
        sys.exit(2)
