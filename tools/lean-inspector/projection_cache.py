"""Reuse compiler-bound input classifications and batch only the remaining modules."""
from pathlib import Path
import hashlib
import os
import subprocess
import zipfile

import materials
import native
import publication as public
from report_trace import NIL, input_hash, is_hash, matching_tree, read_metadata


ALGORITHM = 'stratalint-judge-input-types-v2'


def checked_projection(path, name):
    contents = path.read_bytes()
    projection = materials.read_json(contents)
    public.validate_input_projection(projection, name)
    return projection, hashlib.sha256(contents).hexdigest()


def current_projection(path, name, inputs, dep_hash, executable_sha, traces):
    """Direct receipts bind both byte streams; the older Lake facet emits no output descriptor."""
    try:
        projection, digest = checked_projection(path, name)
        receipt_path = path.with_suffix('.projection-receipt.json')
        if receipt_path.is_file():
            receipt = materials.read_json(receipt_path.read_bytes())
            if receipt == dict(algorithm=ALGORITHM, module=name, compiler_inputs=dep_hash,
                               discovery_sha256=executable_sha, projection_sha256=digest):
                return projection
            return None
        lake = read_metadata(Path(str(path) + '.trace'))
        if (lake['synthetic'] or lake['outputs'] is not None or lake['depHash'] != dep_hash
                or not matching_tree(lake['inputs'], inputs)
                or Path(str(path) + '.hash').read_bytes() != traces.file_hash(path).encode('ascii')):
            return None
        # Only zero uniquely determines the complete row set from the Lake
        # producer's output count. Nonempty rows need a digest-bound receipt.
        expected = f'stdout:\nLEAN_INSPECTOR_DISCOVER module={name} inputs=0'
        if not projection['inputs'] and any(row.get('message') == expected for row in lake['log']):
            return projection
    except (OSError, ValueError, TypeError, AttributeError, RecursionError):
        pass
    return None


def valid_evidence(proof, name, dep_hash, executable_sha):
    fields = {'algorithm', 'module', 'compiler_inputs', 'projection'}
    if not isinstance(proof, dict) or set(proof) not in (fields, fields | {'discovery_sha256'}):
        return False
    if (not is_hash(proof['compiler_inputs']) or ('discovery_sha256' in proof
            and (not isinstance(proof['discovery_sha256'], str) or not public.HEX.fullmatch(proof['discovery_sha256'])))):
        return False
    public.validate_input_projection(proof['projection'], name)
    return (proof['module'] == name and proof['algorithm'] == ALGORITHM
            and proof['compiler_inputs'] == dep_hash
            and proof.get('discovery_sha256', executable_sha) == executable_sha)


def publication_evidence(build, name, archive):
    """Attach classification evidence only when it agrees with the authenticated ZIP's projection."""
    live = build / 'lean-inspector/judge-inputs' / (name + '.json')
    try:
        direct = live.with_suffix('.projection-receipt.json')
        lake = Path(str(live) + '.classification.json')
        if direct.is_file():
            projection, sha = checked_projection(live, name)
            receipt = materials.read_json(direct.read_bytes())
            if (set(receipt) != {'algorithm', 'module', 'compiler_inputs', 'discovery_sha256', 'projection_sha256'}
                    or receipt['projection_sha256'] != sha):
                return None
            proof = {k: v for k, v in receipt.items() if k != 'projection_sha256'}
            proof['projection'] = projection
        elif lake.is_file():
            proof = materials.read_json(lake.read_bytes())
        else:
            # Historic Lake traces contain a count but no output descriptor.
            # A verified zero determines the entire projection.
            trace = read_metadata(Path(str(live) + '.trace'))
            expected = f'stdout:\nLEAN_INSPECTOR_DISCOVER module={name} inputs=0'
            if (trace['synthetic'] or len(trace['inputs']) != 3 or trace['inputs'][0] != ['<nil>', NIL]
                    or trace['inputs'][1][0] != name + ':importAllArts'
                    or trace['inputs'][2] != ['<hash>', '0112be96d6a7b8d4']
                    or not any(row.get('message') == expected for row in trace['log'])):
                return None
            projection, _ = checked_projection(live, name)
            if projection['inputs']:
                return None
            proof = dict(algorithm=ALGORITHM, module=name, compiler_inputs=trace['depHash'], projection=projection)
        if not valid_evidence(proof, name, proof['compiler_inputs'], proof.get('discovery_sha256')):
            return None
        with zipfile.ZipFile(archive) as bundle:
            members = public.bundle_members(bundle, native.ROW_SUFFIXES)
            origin = members[public.RAW + '.provenance.json']
            with public.open_zip_member(bundle, origin) as stream:
                record = materials.read_json(stream.read())
        if record['module'] == name and record['input_projection'] == proof['projection']:
            return proof
    except (OSError, KeyError, TypeError, ValueError, AttributeError, RecursionError, zipfile.BadZipFile):
        pass
    return None


def recovered_projection(base, live, name, dep_hash, executable_sha):
    # The restore path writes this sidecar under the candidate lock only
    # after verifying the report shard SHA-256 and the complete member inventory.
    for file in (Path(str(live) + '.classification.json'), base.parent / 'report-candidates' /
                 (name + '.classification.json')):
        try:
            proof = materials.read_json(file.read_bytes())
            if valid_evidence(proof, name, dep_hash, executable_sha):
                projection = proof['projection']
                if not live.exists() or materials.read_json(live.read_bytes()) != projection:
                    Path(str(live) + '.trace').unlink(missing_ok=True)
                    Path(str(live) + '.hash').unlink(missing_ok=True)
                    native.write_if_changed(live, materials.canonical_json(projection))
                return projection
        except (OSError, ValueError, TypeError, KeyError):
            continue
    return None


def prepare_projections(root, workspace, modules, traces, scratch, environment):
    """Fill judge-inputs and module.judged under the caller's compiler/cache guard."""
    base = native.state(root) / 'judge-inputs'
    base.mkdir(parents=True, exist_ok=True)
    algorithm = scratch / 'judge-algorithm'
    algorithm.write_bytes(ALGORITHM.encode('ascii'))
    version = traces.file_hash(algorithm)
    executable_sha = public.digest(workspace.discovery)
    missing = []
    for module in modules:
        inputs = [['<nil>', NIL], traces.export_input(module.name), ['<hash>', version]]
        dep_hash = input_hash(inputs)
        live = base / (module.name + '.json')
        projection = current_projection(live, module.name, inputs, dep_hash, executable_sha, traces)
        if projection is None:
            projection = recovered_projection(base, live, module.name, dep_hash, executable_sha)
        if projection is None:
            missing.append((module, dep_hash, live))
        else:
            module.judged = bool(projection['inputs'])
    if not missing:
        return []
    stage = scratch / 'classified'
    stage.mkdir()
    request = scratch / 'discover.json'
    request.write_bytes(materials.canonical_json([
        [module.name, str(workspace.olean_for(module.name)), str(stage / live.name)]
        for module, _, live in missing]))
    subprocess.run([str(workspace.discovery), '--batch', str(request)], cwd=root, env=environment, check=True)
    for module, dep_hash, live in missing:
        source = stage / live.name
        projection, sha = checked_projection(source, module.name)
        receipt = dict(algorithm=ALGORITHM, module=module.name, compiler_inputs=dep_hash,
                       discovery_sha256=executable_sha, projection_sha256=sha)
        staged_receipt = stage / (module.name + '.receipt')
        staged_receipt.write_bytes(materials.canonical_json(receipt))
        # A successful locally generated receipt authorizes these exact bytes
        # on retry. A process interrupted between renames simply misses.
        # The previous Lake trace also authorizes the live JSON for its old
        # compiler input. Retire it before replacing bytes so a checkout that
        # switches back cannot read this generation under that old trace.
        Path(str(live) + '.trace').unlink(missing_ok=True)
        Path(str(live) + '.hash').unlink(missing_ok=True)
        os.replace(source, live)
        os.replace(staged_receipt, live.with_suffix('.projection-receipt.json'))
        module.judged = bool(projection['inputs'])
    return [module.name for module, _, _ in missing]
