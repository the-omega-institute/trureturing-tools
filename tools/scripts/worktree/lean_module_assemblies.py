"""Recover logical compiler receipts from the pinned outputs assembled into physical shards."""

from collections import defaultdict
from contextlib import closing
import gzip
from graphlib import TopologicalSorter
import json
import tarfile

from lean_generation_plan import digest
from lean_module_shards import MANIFEST, NAME
from lean_release_index import BlockInput, valid_digest


def compiler_assembly(shard, inputs):
    return digest([shard['fingerprint'], sorted(inputs)])


def origin_receipt(row):
    return [row['cache_id'], row['sha256'], row['bytes']]


def manifest(plan, name, members, receipts):
    units = plan['compiler_dag']['units']
    members = set(members)
    origins = {key: origin_receipt(receipts[key]) for key, unit in units.items() if members.intersection(unit['members'])}
    return {'group': name, 'origins': origins}


def read_origin(http, asset, tag):
    # Compression puts the manifest at the start of a shard. Limit both the
    # compressed HTTP ranges and the decompressed tar member independently.
    limit = 128 * 1024**2
    def blocks():
        offset, chunk_size = 0, 32 * 1024
        while offset < min(asset['size'], limit):
            size = min(chunk_size, asset['size'] - offset, limit - offset)
            yield from http.asset(asset, tag, offset, size)
            offset += size
            chunk_size = min(chunk_size * 2, 1024 * 1024)

    class Input(BlockInput):
        def read(self, size):
            # gzip can request a full 128 KiB even for the first tar header.
            return super().read(min(size, len(self.pending) or 8192))

    with closing(blocks()) as source, gzip.GzipFile(fileobj=Input(source), mode='rb') as stream:
        entry = tarfile.TarInfo.frombuf(stream.read(512), 'utf-8', 'strict')
        if entry.name != MANIFEST or not entry.isfile() or not 0 < entry.size <= limit:
            raise ValueError('invalid physical compiler member manifest')
        data = stream.read(entry.size)
        if len(data) != entry.size:
            raise ValueError('incomplete physical compiler member manifest')
        members = json.loads(data)
        origin = members[min(members)]['compiler_assembly']
        return dict(origin, members=sorted(members))


def physical_row(plan, origin, version, asset, sha, size):
    from lean_module_cache import shard_row
    from lean_module_remote import TAG, assembly_row

    group, members, origins = origin['group'], origin['members'], origin['origins']
    tag = TAG.fullmatch(version)
    if (not tag or tag[1] != plan['source'] or tag[2] or not NAME.fullmatch(group)
            or not members or members != sorted(set(members)) or set(members) - plan['targets'].keys()
            or not valid_digest(sha) or type(size) is not int or size <= 0):
        raise ValueError('invalid physical compiler checkpoint')
    dag = plan['compiler_dag']
    remaining = set(members)
    outputs = {}
    for key, address in origins.items():
        if (key not in dag['units'] or not isinstance(address, list) or len(address) != 3
                or not valid_digest(address[0]) or not valid_digest(address[1])
                or type(address[2]) is not int or address[2] <= 0):
            raise ValueError('invalid compiler unit in physical checkpoint')
        selected = remaining.intersection(dag['units'][key]['members'])
        if not selected:
            raise ValueError('compiler checkpoint lists an unrelated unit')
        outputs.update(dict.fromkeys(selected, address[1]))
        remaining -= selected
    seeds = dag['seeds']
    for n in remaining:
        outputs[n] = seeds['rows'][seeds['owners'][n]]['sha256']
    row = shard_row(plan['mathlib'], plan['mathlib_version'], plan['targets'], group, members, kind='compiler')
    identity = compiler_assembly(row, outputs.items())
    descriptor = assembly_row(row, identity)
    if descriptor['asset'] != asset:
        raise ValueError('physical compiler checkpoint differs from selected unit outputs')
    return dict(descriptor, group=group, origins=origins, version=version, sha256=sha, bytes=size)


def checked_physical(plan, key, logical, descriptors):
    if not isinstance(descriptors, list) or not descriptors:
        raise ValueError('invalid physical compiler receipt')
    remaining = set(plan['compiler_dag']['units'][key]['members'])
    checked = []
    for row in descriptors:
        expected = physical_row(plan, row, row['version'], row['asset'], row['sha256'], row['bytes'])
        if row != expected or expected['origins'].get(key) != origin_receipt(logical):
            raise ValueError('physical compiler receipt differs from logical unit')
        selected = remaining.intersection(row['members'])
        if not selected:
            raise ValueError('extraneous physical compiler shard')
        remaining -= selected
        checked.append(expected)
    if remaining:
        raise ValueError('incomplete physical compiler receipt')
    return checked


def select_receipts(plan, entries, physical):
    from lean_module_dag import receipt_cache_id, unit_row
    from lean_module_remote import ACTIONS_CACHE

    units = plan['compiler_dag']['units']
    grouped = defaultdict(lambda: defaultdict(list))
    for row in physical:
        for key, (cache_id, sha, size) in row['origins'].items():
            grouped[key, cache_id][sha, size].append(row)
    selected = {}
    for key in TopologicalSorter({k: u['deps'] for k, u in units.items()}).static_order():
        unit = units[key]
        if any(dep not in selected for dep in unit['deps']):
            continue
        cache_id = receipt_cache_id(key, unit, selected)
        row = unit_row(key, unit['members'])
        for (sha, size), shards in sorted(grouped[key, cache_id].items()):
            remaining = set(unit['members'])
            owners = []
            for shard in sorted(shards, key=lambda s: (s['asset'], s['version'])):
                if remaining.intersection(shard['members']):
                    owners.append(shard)
                    remaining.difference_update(shard['members'])
            if not remaining:
                selected[key] = dict(row, cache_id=cache_id, sha256=sha, bytes=size,
                                     version=ACTIONS_CACHE, physical=owners)
                break
        else:
            if address := entries.get(cache_id):
                selected[key] = dict(row, cache_id=cache_id, **address)
    return selected
