"""Schedule cold compiler modules separately from published namespace shards."""

import base64
from collections import OrderedDict, defaultdict
from dataclasses import replace
from graphlib import TopologicalSorter
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zlib

import lean_compile_layers as compiler
from lean_artifact_inventory import import_closure
from lean_generation_plan import digest
from lean_module_shards import require_compiler_restore_space
from lean_release_index import safe_path, valid_digest

UNIT_LIMIT = 32
BASIS = {'OmegaInit', 'OmegaMathlib'}


def unit_key(mathlib, inputs, context=None):
    if context is None:
        return digest(['lean-compiler-unit-v2', mathlib, sorted(inputs.items())])
    return digest(['lean-compiler-unit-v3', mathlib, sorted(inputs.items()), context])


def receipt_cache_id(key, unit, receipts):
    """Bind a checkpoint to the actual outputs selected by all preceding workers."""
    if 'context' not in unit:
        return key
    dependencies = []
    for parent in sorted(unit['deps']):
        receipt = receipts.get(parent)
        if not receipt:
            raise ValueError('compiler checkpoint lacks prerequisite receipt: ' + parent)
        dependencies.append((parent, receipt['cache_id'], receipt['sha256']))
    return digest(['lean-compiler-checkpoint-v3', key, dependencies])


def unit_row(key, members):
    asset = 'compiler-unit-' + key + '.tar.gz'
    return dict(key=asset, asset=asset, fingerprint=key, members=sorted(members), artifact_kind='compiler')


def group_units(graph, cold, basis, workers, cold_edges):
    """Fold the common facade generator's simultaneous basis build into one vertex."""
    foundation = import_closure(graph, basis) & cold
    anchor = min(foundation) if foundation else None

    def owner(n):
        return anchor if n in foundation else n

    edges = defaultdict(set)
    for n in cold:
        parent = owner(n)
        edges[parent].update(owner(d) for d in cold_edges[n] if owner(d) != parent)
    sorter = TopologicalSorter(edges)
    sorter.prepare()
    groups = []
    narrow = []
    while sorter.is_active():
        ready = sorted(sorter.get_ready())
        sorter.done(*ready)
        has_foundation = anchor in ready
        if has_foundation:
            if narrow:
                groups.append(narrow)
                narrow = []
            groups.append(sorted(foundation))
            ready.remove(anchor)
        if len(ready) == 1:
            narrow.extend(ready)
            if len(narrow) == UNIT_LIMIT:
                groups.append(narrow)
                narrow = []
            continue
        if narrow:
            groups.append(narrow)
            narrow = []
        if ready:
            # Balance the frontier across the available workers. Keep large frontiers
            # split into bounded units so each completion remains a reusable checkpoint.
            capacity = max(1, workers - int(has_foundation))
            count = max(min(len(ready), capacity), (len(ready) + UNIT_LIMIT - 1) // UNIT_LIMIT)
            size, extra = divmod(len(ready), count)
            start = 0
            for index in range(count):
                end = start + size + (index < extra)
                groups.append(ready[start:end])
                start = end
    if narrow:
        groups.append(narrow)
    return groups


def matching_seeds(targets, indexes):
    """Retain a single confirmed archive per target, including mixed historical indexes."""
    rows, owners = {}, {}
    for index in indexes:
        if not index:
            continue
        for n, t in index['targets'].items():
            if n in owners or n not in targets or t.get('compiler_input', t['key']) != targets[n]['key']:
                continue
            row = index['shards'].get(t['shard'])
            if not row:
                continue
            key = row['version'] + '/' + row['asset']
            rows[key] = row
            owners[n] = key
    return {'rows': rows, 'owners': owners}


def catalog_receipts(catalog, assets):
    units = catalog['units']
    coherent = catalog.get('format') == 'compiler-checkpoints-v3'
    graph = {key: row['deps'] if coherent else [] for key, row in units.items()}
    if any(dep not in units for deps in graph.values() for dep in deps):
        raise ValueError('compiler catalog lacks a prerequisite')
    selected = {}
    for key in TopologicalSorter(graph).static_order():
        unit = units[key]
        inputs = unit['inputs'] if coherent else unit
        context = unit['context'] if coherent else None
        if unit_key(catalog['mathlib'], inputs, context) != key:
            previous = digest(['lean-compiler-unit-v1', catalog['mathlib'], sorted(inputs.items())])
            if not coherent and key == previous:
                continue
            raise ValueError('compiler unit inputs differ from catalog')
        if not all(dep in selected for dep in graph[key]):
            continue
        cache_id = receipt_cache_id(key, unit, selected) if coherent else key
        address = assets.get(f'compiler-unit-{cache_id}.tar.gz')
        if not address:
            continue
        version, asset = address
        sha = (asset.get('digest') or '').removeprefix('sha256:')
        if asset['state'] != 'uploaded' or not valid_digest(sha) or asset['size'] <= 0:
            continue
        row = dict(unit_row(key, inputs), version=version, sha256=sha, bytes=asset['size'])
        if coherent:
            row['cache_id'] = cache_id
        selected[key] = row
        yield key, inputs, row


def recovery_index(plan, catalogs, assets):
    """Recover individual matching members even if a later unit has different membership."""
    targets, shards = {}, {}
    for catalog in sorted(catalogs, key=lambda c: c.get('format') != 'compiler-checkpoints-v3'):
        if catalog['mathlib'] != plan['mathlib']:
            continue
        for key, inputs, row in catalog_receipts(catalog, assets):
            for n, compiler_key in inputs.items():
                if n not in targets and plan['targets'].get(n, {}).get('key') == compiler_key:
                    shards[key] = row
                    targets[n] = dict(key=compiler_key, shard=key)
    return dict(targets=targets, shards=shards)


def encode_scope(mask):
    data = mask.to_bytes((mask.bit_length() + 7) // 8, 'little')
    return base64.b64encode(zlib.compress(data, level=1)).decode('ascii')


def decode_scope(encoded, names):
    data = zlib.decompress(base64.b64decode(encoded, validate=True))
    return {names[8 * i + bit] for i, byte in enumerate(data) if byte
            for bit in range(8) if byte & (1 << bit)}


def module_snapshot(root, modules, targets):
    from lean_module_cache import compiler_environment, file_digest
    from lean_artifact_inventory import INSPECTOR, REG_INSPECTOR, interface_config_dir
    metadata = {}
    for n in targets:
        module = modules[n]
        metadata[n] = [module.package, str(module.source), str(module.build),
                       list(map(str, module.extra_builds)), module.conditional_backends, list(map(str, module.shared_builds)), module.plugin_input]
    pin = Path('Meta/tools-release.json')
    files = set()
    if (root / pin).is_file():
        files.add(pin)
        release_digest = json.loads((root / pin).read_bytes())['sha256']
        if not valid_digest(release_digest):
            raise ValueError('invalid tools release pin')
        files.add(Path('build/tools-releases') / (release_digest + '.tar.gz'))
        files.update(m.source for n, m in modules.items() if n in targets
                     and (m.source.is_relative_to(INSPECTOR) or m.package == "leanInspectorInterface"))
        for package in (INSPECTOR, interface_config_dir(root), REG_INSPECTOR):
            files.update(package / name for name in ('lakefile.toml', 'lakefile.lean', 'lake-manifest.json')
                         if (root / package / name).is_file())
    return dict(modules=metadata, files={str(p): file_digest(root / p) for p in sorted(files)},
                environment=compiler_environment(root))


def worker_modules(root, dag):
    from lean_artifact_inventory import Module
    from lean_module_cache import compiler_environment, file_digest
    if compiler_environment(root) != dag['environment']:
        raise ValueError('compiler environment differs from plan')
    for name, expected in dag['files'].items():
        path = root / name
        if path.is_symlink() or file_digest(path) != expected:
            raise ValueError('compiler input differs from plan: ' + name)
    return {n: Module(package, Path(source), Path(build), tuple(map(Path, extra)), conditional_backends=conditional,
                      shared_builds=tuple(map(Path, shared)), plugin_input=plugin)
            for n, (package, source, build, extra, conditional, shared, plugin) in dag['modules'].items()}


def recover_cold_candidates(plan, remote, cold, seeds):
    """Prefer interrupted work for scheduled modules and keep release candidates for eviction."""
    pending = {n: plan['targets'][n] for n in cold}
    recovered = matching_seeds(pending, [remote.compiler_seeds(dict(plan, targets=pending))])
    fallbacks = {}
    for name, key in recovered['owners'].items():
        row = recovered['rows'][key]
        previous = seeds['owners'].get(name)
        if previous:
            if not row.get('cache_id'):
                continue
            fallbacks[name] = previous
        seeds['owners'][name] = key
        seeds['rows'][key] = row
    if fallbacks:
        seeds['fallbacks'] = fallbacks


def select_compiler_inputs(plan, base, remote, modules, graph):
    """Separate usable outputs from candidates which Lake must check in dependency order."""
    from lean_module_cache import partial_index
    from lean_module_remote import ACTIONS_CACHE
    from lean_module_shards import mismatched_imports
    targets = plan['targets']
    prior = dict(base, shards=remote.confirmed(base['shards'])) if base else None
    exact = matching_seeds(targets, [partial_index(plan, plan['inherited']), prior])
    owners, rows = exact['owners'], exact['rows']
    unusable = set()
    if prior and prior.get('compiler_imports_verified') == 1:
        # A verified release is a witness for all edges whose endpoints we still select.
        previous = matching_seeds(targets, [prior])
        cold = {n for n in targets if n not in owners or owners[n] != previous['owners'].get(n)}
    else:
        archives = {key: row for key, row in rows.items() if row['version'] != ACTIONS_CACHE}
        inspected = remote.compiler_evidence(archives, modules) if archives else {}
        records = {n: inspected[k]['compiler_evidence']['modules'].get(n)
                   for n, k in owners.items() if k in inspected}
        for n, record in records.items():
            if record is None:
                unusable.add((n, rows[owners[n]]['sha256']))
                del owners[n]
        mismatch, unknown = mismatched_imports(records, graph)
        cold = mismatch | unknown | (targets.keys() - records.keys())
    for n in TopologicalSorter(graph).static_order():
        if graph[n] & cold:
            cold.add(n)
    # A source-key change can come solely from an ancestor. Offer ordinary previous
    # artifacts to Lake as candidates even when only its dependency keys changed.
    if prior and prior['mathlib'] == plan['mathlib']:
        for n in cold - owners.keys():
            t = prior['targets'].get(n)
            row = prior['shards'].get(t['shard']) if t else None
            m = modules[n]
            if row and (n, row['sha256']) not in unusable and not (m.extra_builds or m.shared_builds or m.plugin_input):
                address = row['version'] + '/' + row['asset']
                owners[n] = address
                rows[address] = row
    # A physical row can bypass assembly only if every member was independently
    # accepted and its selected archive is this exact row.
    plan['inherited'] = {s: row for s, row in plan['inherited'].items()
                         if all(n not in cold and owners[n] == row['version'] + '/' + row['asset']
                                for n in row['members'])}
    return exact, cold


def prepare(plan, base, remote, workers, prepare_release, modules, root):
    from lean_module_cache import BACKEND_READER
    targets = plan['targets']
    graph = {n: set(t['deps']) for n, t in targets.items()}
    for n in targets:
        if modules[n].conditional_backends:
            graph[n].add(BACKEND_READER)
    facade_consumers = {n for n in targets if len(modules[n].extra_builds) == 2}
    basis = {n for n in targets if n.partition('.')[0] in BASIS} if facade_consumers else set()
    # Common facade generation reads all official and strict basis interfaces.
    foundation = import_closure(graph, basis)
    for n in facade_consumers - foundation:
        graph[n].update(basis)
    seeds, cold = select_compiler_inputs(plan, base, remote, modules, graph)
    names = sorted(targets)
    ordinal = {n: i for i, n in enumerate(names)}
    closure = {}
    cold_edges = {}
    # Bypass warm vertices for scheduling, while keeping their files in the restore scope.
    for n in TopologicalSorter(graph).static_order():
        parents = set()
        mask = 1 << ordinal[n]
        for dep in graph[n]:
            mask |= closure[dep]
            if dep in cold:
                parents.add(dep)
            else:
                parents.update(cold_edges[dep])
        cold_edges[n] = parents
        closure[n] = mask
    groups = group_units(graph, cold, basis, workers, cold_edges)
    units = {}
    owner = {}
    foundation_scope = sum(1 << ordinal[n] for n in foundation)
    # Bind each logical unit to the exact selected warm inputs, including inputs
    # reached through warm intermediaries. Runtime receipts also bind cold outputs.
    identities = {}
    for n in TopologicalSorter(graph).static_order():
        address = seeds['owners'].get(n)
        archive = seeds['rows'][address]['sha256'] if address else None
        identities[n] = digest([targets[n]['key'], archive, [(d, identities[d]) for d in sorted(graph[n])]])
    basis_context = digest([(n, identities[n]) for n in sorted(foundation)])
    for members in groups:
        inputs = {n: targets[n]['key'] for n in members}
        context = digest([[(n, identities[n]) for n in sorted(members)],
                          basis_context if basis.intersection(members) else None])
        key = unit_key(plan['mathlib'], inputs, context)
        owner.update(dict.fromkeys(members, key))
        units[key] = dict(unit_row(key, members), context=context)
    # Every cold dependency below a warm intermediary must still be installed
    # before Lake can consume the intermediary's restored artifact.
    ancestors = {}
    successors = defaultdict(list)
    # Groups were emitted in topological order. Compress transitive edges while
    # preserving cold dependencies reached through any number of warm modules.
    for members in groups:
        key = owner[members[0]]
        unit = units[key]
        scope = foundation_scope if basis.intersection(members) else 0
        for n in members:
            scope |= closure[n]
        scope &= ~sum(1 << ordinal[n] for n in members)
        unit['restore'] = encode_scope(scope)
        deps = {owner[d] for n in members for d in cold_edges[n]} - {key}
        indirect = set()
        for d in deps:
            indirect.update(ancestors[d])
        unit['deps'] = sorted(deps - indirect)
        ancestors[key] = deps | indirect
        for d in unit['deps']:
            successors[d].append(key)
        roots = members if any(modules[n].extra_builds for n in members) else compiler.terminal(set(members), graph)
        unit['roots'] = sorted(roots)
    for key in reversed([owner[m[0]] for m in groups]):
        units[key]['next'] = sorted(successors[key])
        units[key]['rank'] = 1 + max((units[k]['rank'] for k in successors[key]), default=0)
    # Use prior work as Lake input after assigning unit keys. Completing a unit
    # must leave its own checkpoint address stable when the same plan restarts.
    if cold:
        recover_cold_candidates(plan, remote, cold, seeds)
    plan['compiler_dag'] = dict(coherent=True, seeds=seeds, units=units, names=names,
                                **module_snapshot(root, modules, targets))
    if units and prepare_release:
        catalog = {key: dict(inputs={n: targets[n]['key'] for n in unit['members']},
                             context=unit['context'], deps=unit['deps']) for key, unit in units.items()}
        remote.save_compiler_catalog(plan['version'], dict(format='compiler-checkpoints-v3',
                                                           mathlib=plan['mathlib'], units=catalog))


def checked_receipts(plan, receipts):
    from lean_module_remote import ACTIONS_CACHE, TAG
    units = plan['compiler_dag']['units']
    if not isinstance(receipts, dict) or receipts.keys() - units.keys():
        raise ValueError('compiler receipts outside the plan')
    rows = {}
    for key, row in receipts.items():
        members = units[key]['members']
        expected = unit_row(key, members)
        inputs = {n: plan['targets'][n]['key'] for n in members}
        if (unit_key(plan['mathlib'], inputs, units[key].get('context')) != key
                or not isinstance(row, dict) or any(row.get(k) != v for k, v in expected.items())
                or not valid_digest(row.get('sha256')) or type(row.get('bytes')) is not int or row['bytes'] <= 0):
            raise ValueError('compiler receipt differs from pinned unit: ' + key)
        version = row.get('version')
        if version != ACTIONS_CACHE:
            tag = TAG.fullmatch(version) if isinstance(version, str) else None
            part = units[key].get('part')
            if (not tag or tag[2] or not tag[3] or tag[1] != plan['source'] or part is None
                    or not part <= int(tag[3]) < part + 8):
                raise ValueError('invalid compiler receipt address: ' + key)
        rows[key] = dict(expected, version=version, bytes=row['bytes'], sha256=row['sha256'])
        if 'context' in units[key]:
            if version != ACTIONS_CACHE or not valid_digest(row.get('cache_id')):
                raise ValueError('invalid compiler checkpoint cache address: ' + key)
            rows[key]['cache_id'] = row['cache_id']
            if 'physical' in row:
                from lean_module_remote import checked_physical
                rows[key]['physical'] = checked_physical(plan, key, row, row['physical'])
    for key, row in rows.items():
        if 'cache_id' in row and row['cache_id'] != receipt_cache_id(key, units[key], rows):
            raise ValueError('compiler checkpoint differs from selected prerequisites: ' + key)
    return rows


def compiler_traces(destination, name, module):
    from lean_artifact_inventory import compiler_path, plugin_outputs
    paths = [compiler_path(name, replace(module, build=build), 'lib/lean', 'trace')
             for build in (module.build, *module.extra_builds, *module.shared_builds)]
    paths.extend(path.with_name(path.name + '.trace') for path in plugin_outputs(name, module))
    return [destination / path for path in paths]


def trace_stamp(path):
    from lean_module_shards import file_identity
    try:
        return file_identity(path.stat())
    except FileNotFoundError:
        return None


def trace_identity(path):
    from lean_module_shards import read_trace
    trace = read_trace(path)
    return trace['depHash'], trace['outputs']



class SeedShardArchives:
    """Retain downloaded seed archives while the current assignment has disk headroom."""

    capacity = 2 * 1024**3
    reserve = 6 * 1024**3

    def __init__(self, directory):
        self.directory = Path(directory)
        self.entries = OrderedDict()
        self.bytes = 0
        self.hits = 0
        self.reused_bytes = 0

    def evict_to(self, limit):
        while self.entries and self.bytes > limit:
            identity, size = self.entries.popitem(last=False)
            (self.directory / identity).unlink()
            self.bytes -= size

    def trim(self, incoming=0):
        free = shutil.disk_usage(self.directory).free
        self.evict_to(self.bytes + free - self.reserve - incoming)

    def get(self, row, download, scratch):
        identity = digest([row['version'], row['asset'], row['key'], row['sha256'], row['bytes']])
        archive = self.directory / identity
        self.trim()
        if identity in self.entries:
            self.entries.move_to_end(identity)
            self.hits += 1
            self.reused_bytes += self.entries[identity]
            return archive
        size = row['bytes']
        self.trim(size)
        require_compiler_restore_space(scratch.parent, required_bytes=size)
        download(row, scratch)
        if size > self.capacity or shutil.disk_usage(self.directory).free < self.reserve:
            return scratch
        self.evict_to(self.capacity - size)
        scratch.replace(archive)
        self.entries[identity] = size
        self.bytes += size
        return archive


def assigned_units(root, plan, assignment, receipts, remote, modules, output):
    import lean_module_cache as cache
    from lean_cache_release import has_unsafe_parent
    from lean_module_remote import ACTIONS_CACHE, CompilerCacheMiss
    from lean_module_shards import checked_shard_files, pack_shard, restore_shard
    dag = plan['compiler_dag']
    units = dag['units']
    if not isinstance(assignment, list) or not all(isinstance(k, str) for k in assignment) or (
            len(assignment) != len(set(assignment)) or set(assignment) - units.keys()):
        raise ValueError('invalid compiler unit assignment')
    received = checked_receipts(plan, receipts)
    available = set(received)
    for key in assignment:
        inputs = {n: plan['targets'][n]['key'] for n in units[key]['members']}
        if unit_key(plan['mathlib'], inputs, units[key].get('context')) != key:
            raise ValueError('compiler assignment differs from pinned inputs: ' + key)
        if set(units[key]['deps']) - available:
            raise ValueError('compiler assignment lacks prerequisite receipts: ' + key)
        available.add(key)
    seeds = dag['seeds']['owners']
    fallbacks = dag['seeds'].get('fallbacks', {})
    owners = dict(seeds)
    rows = {**dag['seeds']['rows'], **received}
    for key, receipt in received.items():
        members = set(units[key]['members'])
        owners.update(dict.fromkeys(members, key))
        for shard in receipt.get('physical', []):
            address = shard['version'] + '/' + shard['asset']
            rows[address] = shard
            owners.update(dict.fromkeys(members.intersection(shard['members']), address))
    installed = set()
    destination = root / cache.inventory.PROJECT_BUILD
    common_prepared = False
    legacy = plan.get('legacy')
    if legacy:
        from lean_generation_checkpoints import remote_for
        legacy_remote = remote_for(root)
    seed_members = defaultdict(set)
    for n, address in owners.items():
        seed_members[address].add(n)

    coherent = dag.get('coherent', False)
    pinned_traces = {}

    def remember(names):
        if coherent and assignment:
            for name in names:
                pinned_traces[name] = {p: (trace_stamp(p), trace_identity(p)) for p in
                                       compiler_traces(destination, name, modules[name])}

    def check_prerequisites(names):
        for name in names:
            for path, (stamp, identity) in pinned_traces[name].items():
                current = trace_stamp(path)
                if current != stamp:
                    if current is None or trace_identity(path) != identity:
                        raise ValueError('Lake changed a pinned compiler prerequisite: ' + str(path))
                    pinned_traces[name][path] = current, identity

    def clear_artifacts(names):
        for name in names:
            for relative in cache.inventory.lean_artifact_paths(name, modules[name]):
                live = destination / safe_path(relative.as_posix())
                if (has_unsafe_parent(destination, relative) or live.is_symlink()
                        or (live.exists() and not live.is_file())):
                    raise ValueError('unsafe local compiler artifact: ' + str(relative))
                live.unlink(missing_ok=True)

    archives = None

    def install(names, *, candidates=False, addresses=owners):
        nonlocal common_prepared
        rebuild = set()
        needed = defaultdict(set)
        if absent := names - addresses.keys():
            raise ValueError('missing compiler receipt for ' + min(absent))
        for n in names - installed:
            needed[addresses[n]].add(n)
        with tempfile.TemporaryDirectory(dir=output) as stage:
            scratch = Path(stage) / 'compiler.tar.gz'
            for key, wanted in needed.items():
                row = rows[key]
                # A warm physical shard may serve many small DAG units. Install its
                # other matching members during this download while space permits.
                if not coherent and cache.shutil.disk_usage(root).free > 6 * 1024**3:
                    wanted.update(seed_members[key] - installed)
                path = scratch
                try:
                    if (archives is not None and key in dag['seeds']['rows']
                            and row['version'] != ACTIONS_CACHE and not row['asset'].startswith('compiler-unit-')):
                        path = archives.get(row, remote.download, scratch)
                    else:
                        require_compiler_restore_space(path.parent, required_bytes=row['bytes'])
                        remote.download(row, path)
                except CompilerCacheMiss:
                    if coherent:
                        if not candidates:
                            raise
                    else:
                        rebuild.update(wanted)
                    continue
                if row['asset'].startswith('compiler-unit-'):
                    with path.open('rb') as stream:
                        header = stream.read(75)
                    if header[:4] != b'\x1f\x8b\x08\x08' or header[10:] != row['fingerprint'].encode() + b'\0':
                        raise ValueError('compiler checkpoint differs from requested inputs')
                restored = restore_shard(path, row, wanted, modules, destination, root=root, kind='compiler',
                                         candidate_layouts=candidates and coherent)
                # A previous Lake job may have built a dependency in this checkout.
                # Its trace and sidecars alone cannot establish that the live bytes are intact.
                conflicts = wanted - restored
                if conflicts:
                    clear_artifacts(conflicts)
                    if coherent:
                        restored.update(restore_shard(path, row, conflicts, modules, destination, root=root,
                                                      kind='compiler', candidate_layouts=candidates))
                        if not candidates and wanted != restored:
                            raise ValueError('failed to restore pinned compiler artifact: ' + min(wanted - restored))
                    else:
                        rebuild.update(conflicts)
                cache.materialize_shared(destination, modules, restored)
                if not candidates:
                    remember(restored)
                installed.update(restored)
        if rebuild:
            print(f'Rebuilding {len(rebuild)} unavailable compiler checkpoint members from source', file=sys.stderr)
            cache.compiler.compile_roots(root, modules, sorted(rebuild))
            common_prepared = cache.compile_omega_outputs(root, modules, rebuild, common_prepared)
            selected = {n: replace(modules[n], report=False) for n in rebuild}
            checked_shard_files(root, selected, 'compiler', verify_compilers=True)
            installed.update(rebuild)
        return len(rebuild)

    task_plan = dict(plan, shards=units)
    output.mkdir(parents=True, exist_ok=True)
    compiled = 0

    def prepare_unit(key, members):
        nonlocal compiled, common_prepared, legacy
        scope = decode_scope(units[key]['restore'], dag['names'])
        compiled += install(scope)
        if (coherent and 'context' in units[key] and os.environ.get('LEAN_COMPILER_UNIT_LOOKUP') == '1'
                and members.isdisjoint(installed)):
            cache_id = receipt_cache_id(key, units[key], rows)
            if address := remote.lookup_compiler_unit(cache_id):
                rows[key] = dict(unit_row(key, members), cache_id=cache_id, **address)
                try:
                    install(members, addresses=dict.fromkeys(members, key))
                except (CompilerCacheMiss, subprocess.SubprocessError) as error:
                    del rows[key]
                    print(f'Late compiler checkpoint unavailable; continuing with Lake: {error}', file=sys.stderr)
                else:
                    check_prerequisites(scope)
                    print('Restored late compiler checkpoint ' + cache_id, file=sys.stderr, flush=True)
                    return
        expected_modules = {n: modules[n] for n in members}
        compiled += install(members & seeds.keys(), candidates=True)
        if remaining := (members - installed) & fallbacks.keys():
            compiled += install(remaining, candidates=True, addresses=fallbacks)
        if coherent:
            # Conditional backend selection must use the current compiled closure.
            modules.update(expected_modules)
        missing = members - installed
        if legacy and missing:
            candidates = {n for n in missing if not modules[n].extra_builds}
            try:
                recovered = cache.restore_legacy(legacy_remote, legacy, candidates, destination)
                cache.materialize_shared(destination, modules, recovered)
                missing -= recovered
            except (OSError, EOFError, ValueError, subprocess.SubprocessError) as error:
                print(f'Compiler seed unavailable; continuing with Lake: {error}', file=sys.stderr)
                legacy = None
        if coherent:
            check_prerequisites(scope)
            before_build = {name: {path: trace_stamp(path) for path in compiler_traces(destination, name, modules[name])}
                            for name in members}
        if coherent or missing:
            roots = units[key]['roots'] if coherent or missing == members else sorted(missing)
            selected = members if coherent else missing
            cache.compiler.compile_roots(root, modules, roots)
            common_prepared = cache.compile_omega_outputs(root, modules, selected, common_prepared, prepared_reader=True)
        if coherent:
            check_prerequisites(scope)
            compiled += sum(any(trace_stamp(path) != stamp for path, stamp in before_build[name].items())
                            for name in members)
        else:
            compiled += len(missing)
        with tempfile.TemporaryDirectory(dir=output) as stage:
            archive = Path(stage) / 'unit.tar.gz'
            data = pack_shard(root, modules, members, archive, key, kind='compiler', verify_compilers=True)
            row = dict(unit_row(key, members), bytes=data['bytes'], sha256=data['sha256'], version=plan['version'])
            if 'context' in units[key]:
                row['cache_id'] = receipt_cache_id(key, units[key], rows)
            rows[key] = remote.save(task_plan, key, archive, row)

    completed = {}
    if not assignment:
        return install, installed, compiled, completed
    with tempfile.TemporaryDirectory(dir=output) as directory:
        if coherent and len(assignment) > 1:
            archives = SeedShardArchives(directory)
        for key in assignment:
            if key in received:
                completed[key] = received[key]
                continue
            members = set(units[key]['members'])
            prepare_unit(key, members)
            completed[key] = rows[key]
            owners.update(dict.fromkeys(members, key))
            seed_members[key].update(members)
            installed.update(members)
            remember(members)
            if archives is not None:
                archives.trim()
            if cache.shutil.disk_usage(root).free < 4 * 1024**3:
                for n in installed:
                    for path in cache.inventory.lean_artifact_paths(n, modules[n]):
                        (destination / path).unlink(missing_ok=True)
                installed.clear()
    if archives is not None and archives.hits:
        print(f'Reused {archives.hits} seed shard reads ({archives.reused_bytes} compressed bytes) in this assignment',
              file=sys.stderr, flush=True)
    # The assembler can call install after the unit assignment has returned.
    archives = None
    return install, installed, compiled, completed
