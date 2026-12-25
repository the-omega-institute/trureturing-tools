"""Release shards shared by immutable version indexes and their Actions cache copies."""

from collections import Counter, defaultdict
from contextlib import closing
import gzip
import tarfile
from concurrent.futures import ThreadPoolExecutor
from functools import cache
from graphlib import TopologicalSorter
import hashlib
from itertools import chain
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
from urllib.parse import quote, urlencode

from lean_cache import publication_mathlib
import lean_cache_release as host
from lean_generation_checkpoints import publisher
from lean_generation_index import MAX_INDEX, read
from lean_generation_objects import GitHubHTTP
from lean_generation_plan import digest
from lean_module_shards import MANIFEST, NAME
from lean_release_index import BlockInput, valid_digest

PREFIX = 'lean-modules-'
MARKER = 'heads/lean-modules-published'
INDEX = 'index.json'
CANDIDATE = 'candidate-index.json'
VERIFIED_INDEX = 'verified-compiler-index'
VERIFIED_REPORT_INDEX = 'verified-report-index'
LAYOUT = 'publication-layout.json'
COMPILER_PLAN = 'compiler-plan-v2.json'
PROMOTED = 'published.json'
TAG = re.compile(r'lean-modules-([0-9a-f]{40})(-report)?(?:-part-([2-9]|[1-9][0-9]+))?')
CAPACITY = 900
UNIT_PART_START = 10000000
ACTIONS_CACHE = 'actions-cache'
UNIT_ASSET = re.compile(r'compiler-unit-([0-9a-f]{64})\.tar\.gz')
UNIT_CATALOG = re.compile(r'compiler-units-([0-9a-f]{64})\.json')


class CompilerCacheMiss(FileNotFoundError):
    """The exact compiler cache entry was evicted after discovery."""


def json_body(value):
    return json.dumps(value, sort_keys=True, separators=(',', ':')).encode()


def assembly_row(row, assembly):
    if not valid_digest(assembly):
        raise ValueError('invalid compiler shard assembly')
    # Keep the Actions key stable while allowing independent immutable Release
    # uploads when a worker assembled different compiler outputs for these sources.
    identity = hashlib.sha256(json_body([row['key'], assembly])).hexdigest()
    return dict(row, assembly=assembly, asset='compiler-shard-' + identity + '.tar.gz')


def split_filename(group, fingerprint, assembly=None):
    inputs = [group, fingerprint]
    if assembly is not None:
        inputs.append(assembly)
    identity = hashlib.sha256(json_body(inputs)).hexdigest()
    return 'split-' + identity + '.json'


PAGE_TEXT = {
    'compiler': 'Lean compilation cache',
    'report': 'Lean module report',
    'truth': 'Download the latest Truth snapshot and DAG',
    'index': 'Download the full index (index.json)',
    'source': 'View source ({sha})',
    'summary': '**{targets:,}** modules across **{shards:,}** shards. '
               'This release publishes **{current:,}** and reuses **{historical:,}** from earlier releases.',
    'downloads': '### Downloads for this release',
    'files': '| File | Modules | Compressed size |',
    'more_files': 'See the [full index]({url}) for the remaining {count:,} shards.',
    'sources': '### Sources of reused shards',
    'reused': '| Release | Reused shards |',
    'more_sources': 'See the [full index]({url}) for the remaining {count:,} source releases.',
    'usage': 'To download a module, find `targets[module].shard` in the index. '
             'Use `shards[shard].version` and `.asset` to locate its file.',
}

# Used only for an exact comparison when retrying a previously completed release.
LEGACY_PAGE_TEXT = {
    'compiler': 'Lean 编译缓存',
    'report': 'Lean 模块报告',
    'truth': '下载最新 Truth 与 DAG',
    'index': '下载完整索引（index.json）',
    'source': '查看源码（{sha}）',
    'summary': '覆盖 **{targets:,}** 个模块，共 **{shards:,}** 个分片。'
               '本版发布 **{current:,}** 个，复用历史分片 **{historical:,}** 个。',
    'downloads': '### 本版下载',
    'files': '| 文件 | 模块数 | 压缩大小 |',
    'more_files': '其余 {count:,} 个本版分片可通过[完整索引]({url})定位。',
    'sources': '### 历史分片来源',
    'reused': '| Release | 复用分片数 |',
    'more_sources': '其余 {count:,} 个来源见[完整索引]({url})。',
    'usage': '按模块下载时，在索引中查 `targets[模块].shard`，再用 `shards[分片].version` 和 `.asset` 定位文件。',
}


def truth_link(text=PAGE_TEXT):
    return f'[{text["truth"]}](https://github.com/{host.REPO}/releases/latest)'


def initial_release_page(tag):
    source, report, part = TAG.fullmatch(tag).groups()
    product = PAGE_TEXT['report' if report else 'compiler']
    if part:
        root = tag.removesuffix('-part-' + part)
        body = f'Find modules and shard downloads in the [root release](https://github.com/{host.REPO}/releases/tag/{root}).'
        return f'{product} · Part {part} · {source[:8]}', body + ' ' + truth_link()
    purpose = ('Tools use this report to read verification results by module.' if report else
               'CI uses this cache to restore compiled Lean modules.')
    return f'{product} · {source[:8]}', purpose + ' Available after index verification. ' + truth_link()


def release_page(index, checkout_version=None, *, text=PAGE_TEXT):
    source = index['source']
    tag = index['version']
    repo = 'https://github.com/' + host.REPO
    shards = index['shards']
    current = []
    historical = Counter()
    version = checkout_version or ''
    for name, row in sorted(shards.items()):
        owner = row['version']
        if owner == tag or owner.startswith(tag + '-part-'):
            current.append(row)
        else:
            historical[owner] += 1
        # Historical indexes can address assets by their original mathlib commit.
        filename = row['key'] if 'assembly' in row else row['asset']
        prefix = filename.removesuffix('-report').removesuffix('-' + name + '.tar.gz')
        if re.fullmatch(r'v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?', prefix):
            version = prefix

    product = text['report' if index.get('kind') == 'report' else 'compiler']
    title = product + (f' · mathlib {version}' if version else '') + ' · ' + source[:8]
    index_url = f'{repo}/releases/download/{tag}/{INDEX}'
    source_link = f'[{text["source"].format(sha=source[:8])}]({repo}/tree/{source})'
    lines = [f'{truth_link(text)} · [{text["index"]}]({index_url}) · {source_link}', '',
             text['summary'].format(targets=len(index['targets']), shards=len(shards), current=len(current),
                                    historical=sum(historical.values()))]
    if current:
        lines.extend(['', text['downloads'], '', text['files'], '| --- | ---: | ---: |'])
        for row in current[:32]:
            asset = row['asset']
            url = f'{repo}/releases/download/{row["version"]}/{quote(asset)}'
            lines.append(f'| [{asset}]({url}) | {len(row["members"]):,} | {row["bytes"] / 1024**2:,.2f} MiB |')
        if len(current) > 32:
            lines.extend(['', text['more_files'].format(count=len(current) - 32, url=index_url)])
    if historical:
        lines.extend(['', text['sources'], '', text['reused'], '| --- | ---: |'])
        for owner, count in historical.most_common(16):
            parts = TAG.fullmatch(owner)
            label = parts[1][:8] + (f' / part {parts[3]}' if parts[3] else '')
            lines.append(f'| [{label}]({repo}/releases/tag/{owner}) | {count:,} |')
        if len(historical) > 16:
            lines.extend(['', text['more_sources'].format(count=len(historical) - 16, url=index_url)])
    lines.extend(['', text['usage']])
    return title, '\n'.join(lines)


def missing(error):
    try:
        return str(json.loads(error.output)['status']) == '404'
    except (KeyError, TypeError, ValueError):
        return bool(re.search(r'\bHTTP 404\b', error.stderr or ''))


def compiler_assembly(shard, inputs):
    return digest([shard['fingerprint'], sorted(inputs)])


def origin_receipt(row):
    return [row['cache_id'], row['sha256'], row['bytes']]


def assembly_manifest(plan, name, members, receipts):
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


class Remote:
    def __init__(self, root, deadline=None, *, lane=None, lanes=1, kind='compiler', compiler_dag=False):
        matrix = kind != 'compiler' or not compiler_dag
        if lane is not None and (not 0 <= lane < lanes or (matrix and lanes > 256)):
            raise ValueError('invalid module Release lane')
        if kind not in ('compiler', 'report'):
            raise ValueError('invalid module Release kind')
        self.kind = kind
        self.suffix = '-report' if kind == 'report' else ''
        self.verified_label = VERIFIED_REPORT_INDEX if kind == 'report' else VERIFIED_INDEX
        self.marker = MARKER + self.suffix
        self.lane = lane
        self.lanes = lanes
        self.root = root
        self.deadline = deadline if deadline is not None else host.operation_deadline()
        self.http = GitHubHTTP(self.deadline)
        self.inventory = {}
        self.release_pages = {}
        self.assembly_origins = {}
        self.unit_lookup_available = True

    def accepts_tag(self, tag):
        match = TAG.fullmatch(tag)
        return match is not None and (match[2] or '') == self.suffix

    def version(self, source):
        return PREFIX + source + self.suffix

    def publication_sources(self):
        """Yield matching publication sources in protected dev first-parent order."""
        endpoint = 'https://github.com/' + host.REPO + '.git'
        prefix = 'refs/tags/' + PREFIX
        refs = host.checked_run(['git', '-c', 'protocol.version=2', 'ls-remote', '--tags',
                                 endpoint, prefix + '*'], self.deadline).stdout
        sources = set()
        for line in refs.split('\n'):
            target, _, ref = line.partition('\t')
            match = re.fullmatch(prefix + '([0-9a-f]{40})' + self.suffix + r'(\^\{\})?', ref)
            if match:
                # A peeled ref identifies an annotated tag, even if the tag object's ID matches the name.
                if match[2] or target != match[1]:
                    raise ValueError('module tag differs from its claimed source')
                sources.add(target)
        if not sources:
            return
        branch = json.loads(host.gh(self.deadline, 'api', 'repos/' + host.REPO + '/branches/dev'))
        tip = branch['commit']['sha']
        if not branch['protected'] or not re.fullmatch('[0-9a-f]{40}', tip):
            raise ValueError('module discovery requires protected dev')
        with tempfile.TemporaryDirectory() as history:
            def git(*args):
                return host.checked_run(['git', '-C', history, *args], self.deadline).stdout
            git('init', '--bare', '--quiet')
            depth = 128
            while sources:
                git('fetch', '--quiet', '--no-tags', '--filter=tree:0', f'--depth={depth}', endpoint, tip)
                parents = git('rev-list', '--first-parent', tip).splitlines()
                for source in parents:
                    if source in sources:
                        sources.remove(source)
                        yield source
                shallow = Path(history, 'shallow')
                if not shallow.exists() or parents[-1] not in shallow.read_text().splitlines():
                    break
                depth *= 2

    def current(self):
        return next((source for source in self.publication_sources()
                     if self.index_accepted(self.version(source))), None)

    def marker_source(self):
        try:
            ref = json.loads(host.gh(self.deadline, 'api', 'repos/' + host.REPO + '/git/ref/' + self.marker))
        except host.GitHubCommandError as error:
            if missing(error):
                return None
            raise
        source = ref['object']['sha']
        if ref['ref'] != 'refs/' + self.marker or not re.fullmatch('[0-9a-f]{40}', source):
            raise ValueError('invalid published module cache ref')
        return source

    def api(self, path, method='GET', **fields):
        return self.http.api(path, method=method, payload=json_body(fields) if fields else None,
                             headers={'Content-Type': 'application/json'} if fields else None)

    def catalog_release(self, tag):
        path = 'releases/tags/' + tag
        for attempt in range(4):
            try:
                return self.api(path)
            except host.GitHubCommandError as error:
                transient = re.match(r'HTTP (500|502|503|504):', error.stderr or '')
                if self.kind != 'compiler' or not transient or attempt == 3:
                    raise
                delay = 2 ** attempt
                if host.remaining(self.deadline) <= delay:
                    raise
                print(f'Retrying GET {path} in {delay}s after HTTP {transient[1]}.', file=sys.stderr, flush=True)
                time.sleep(delay)

    def catalog(self, tag, *, refresh=False, create=False, published_only=False, writing=False):
        if not self.accepts_tag(tag):
            raise ValueError('invalid module cache release tag')
        if tag in self.inventory and not refresh and (self.inventory[tag] or not create):
            return self.inventory[tag]
        try:
            release = self.catalog_release(tag)
        except host.GitHubCommandError as error:
            if not missing(error):
                raise
            if not create:
                self.inventory[tag] = None
                return None
            try:
                title, body = initial_release_page(tag)
                release = self.api('releases', 'POST', tag_name=tag, name=title, body=body, prerelease=False,
                                   target_commitish=TAG.fullmatch(tag)[1], make_latest='false')
            except host.GitHubCommandError as create_error:
                # A concurrent publisher can win the create. If the tag still
                # does not exist, preserve GitHub's reason for rejecting it.
                try:
                    release = self.catalog_release(tag)
                except host.GitHubCommandError as read_error:
                    if missing(read_error):
                        create_error.add_note(f'No release for {tag} after the failed create request.')
                        raise create_error from read_error
                    raise
        if release['tag_name'] != tag:
            raise ValueError('unexpected module Release: ' + tag)
        regular = not release['draft'] and not release.get('prerelease')
        if not regular:
            self.inventory.pop(tag, None)
            if published_only:
                return None
            if create or writing or release['draft']:
                raise ValueError('unexpected module Release: ' + tag)
        assets = {row['name']: row for row in release['assets']}
        self.release_pages[tag] = release.get('name'), release.get('body')
        entry = release['id'], assets
        if regular:
            self.inventory[tag] = entry
        return entry

    def present(self, index):
        tag = index['version']
        release, _ = self.catalog(tag, writing=True)
        version = None
        if (self.root / 'lake-manifest.json').is_file():
            revision, checkout_version = publication_mathlib(self.root)
            if revision == index['mathlib']:
                version = checkout_version
        stored = self.release_pages[tag]
        if stored[0] and stored[0].startswith(('Lean 编译缓存 · ', 'Lean 模块报告 · ')):
            legacy_title, legacy_body = release_page(index, version, text=LEGACY_PAGE_TEXT)
            without_navigation = legacy_body.removeprefix(truth_link(LEGACY_PAGE_TEXT) + ' · ')
            if stored in ((legacy_title, legacy_body), (legacy_title, without_navigation)):
                return
        title, body = release_page(index, version)
        if stored != (title, body):
            updated = self.api(f'releases/{release}', 'PATCH', name=title, body=body)
            if (updated['name'], updated['body']) != (title, body):
                raise ValueError('module Release page update failed: ' + tag)
            self.release_pages[tag] = title, body

    @cache
    def tags(self, current, base):
        """Search unfinished versions up to the most recent completed base, including overflow tags."""
        seen = [current]
        query = """query($owner:String!,$name:String!,$cursor:String) {
          repository(owner:$owner,name:$name) {
            refs(refPrefix:"refs/tags/",query:"lean-modules-",first:100,after:$cursor,
                 orderBy:{field:TAG_COMMIT_DATE,direction:DESC}) {
              nodes{name} pageInfo{endCursor hasNextPage}
            }
          }
        }"""
        owner, name = host.REPO.split('/')
        values = ['-f', 'owner=' + owner, '-f', 'name=' + name]
        cursor = []
        while True:
            response = host.gh(self.deadline, 'api', 'graphql', '-f', 'query=' + query, *values, *cursor)
            refs = json.loads(response)['data']['repository']['refs']
            for row in refs['nodes']:
                tag = row['name']
                if tag == base:
                    return tuple(seen)
                if self.accepts_tag(tag) and tag not in seen:
                    seen.append(tag)
            if not refs['pageInfo']['hasNextPage']:
                return tuple(seen)
            cursor = ['-f', 'cursor=' + refs['pageInfo']['endCursor']]

    def candidates(self, plan, *, include_units=False):
        # Current-version writes by sibling jobs may have happened since planning.
        tags = [plan['version']] if plan.get('source_only') else list(self.tags(plan['version'], plan.get('base_version')))
        prefix = 'tags/' + plan['version'] + '-part-'
        for row in self.api('git/matching-refs/' + prefix):
            tag = row['ref'].removeprefix('refs/tags/')
            if self.accepts_tag(tag) and tag.startswith(plan['version'] + '-part-') and tag not in tags:
                tags.append(tag)
        for tag in tags:
            part = TAG.fullmatch(tag)[3]
            if part and int(part) >= UNIT_PART_START and not include_units:
                continue
            entry = self.catalog(tag, refresh=tag.startswith(plan['version']))
            if entry:
                yield tag, entry[1]

    def actions(self, operation, key, digest, path):
        if os.environ.get('LEAN_MODULE_ACTIONS_CACHE') != '1':
            return False
        cmd = ['node', self.root / '.github/actions/lean-cache-shards/run.mjs',
               'module-' + operation, key, digest, path.resolve()]
        try:
            result = subprocess.run(cmd, cwd=self.root, timeout=host.remaining(self.deadline), check=False)
        except (OSError, subprocess.TimeoutExpired) as error:
            print(f'Actions cache {operation} unavailable for {key}: {error}', file=sys.stderr)
            return False
        if result.returncode and (operation == 'put' or result.returncode != 4):
            print(f'Actions cache {operation} unavailable for {key} (exit {result.returncode})', file=sys.stderr)
        return result.returncode == 0

    def compiler_cache(self, operation, kind, *args):
        cmd = ['node', self.root / '.github/actions/lean-cache-shards/run.mjs',
               'compiler-cache-' + operation, kind, *args]
        # Listing may need to wait for GitHub's rate-limit reset across pages.
        timeout = host.remaining(self.deadline)
        if operation == 'lookup':
            timeout = min(timeout, 8)
        elif operation != 'list':
            timeout = min(timeout, 1800, 120 + int(args[2]) / 524288)
        if operation == 'get' and (runner_temp := os.environ.get('RUNNER_TEMP')):
            # A killed Node process cannot remove its SDK download/extraction files.
            # Share the installed SDK while keeping this GET's temporary files private.
            sdk = Path(runner_temp).resolve() / 'lean-actions-sdk'
            sdk.mkdir(exist_ok=True)
            with tempfile.TemporaryDirectory(dir=runner_temp) as scratch:
                (Path(scratch) / 'lean-actions-sdk').symlink_to(sdk, target_is_directory=True)
                result = subprocess.run(cmd, cwd=self.root, timeout=timeout,
                                        env=dict(os.environ, RUNNER_TEMP=scratch, TMPDIR=scratch))
        else:
            result = subprocess.run(cmd, cwd=self.root, timeout=timeout)
        if result.returncode == 4 and operation in ('get', 'lookup'):
            return False
        result.check_returncode()
        return True

    def lookup_compiler_unit(self, cache_id):
        if not self.unit_lookup_available:
            return None
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / 'address.json'
            try:
                if not self.compiler_cache('lookup', 'unit', cache_id, path):
                    return None
            except subprocess.SubprocessError as error:
                self.unit_lookup_available = False
                print(f'Continuing this worker without compiler checkpoint lookups: {error}', file=sys.stderr)
                return None
            address = read(path)
        if (not isinstance(address, dict) or not valid_digest(address.get('sha256'))
                or type(address.get('bytes')) is not int or address['bytes'] <= 0):
            raise ValueError('invalid compiler cache address')
        return dict(version=ACTIONS_CACHE, sha256=address['sha256'], bytes=address['bytes'])

    def cache_entries(self, kind):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / 'entries.json'
            self.compiler_cache('list', kind, path.resolve())
            entries = read(path)
        if not isinstance(entries, list):
            raise ValueError('invalid compiler cache inventory')
        rows = {}
        for entry in entries:
            key, sha, size = entry['id'], entry['sha256'], entry['bytes']
            if not valid_digest(key) or not valid_digest(sha) or type(size) is not int or size <= 0:
                raise ValueError('invalid compiler cache address')
            if kind == 'catalog' and (key != sha or size > MAX_INDEX):
                raise ValueError('invalid compiler cache catalog')
            # Multiple verified builds may have different archive bytes for the same inputs.
            rows.setdefault(key, dict(version=ACTIONS_CACHE, sha256=sha, bytes=size))
        return rows

    def get_compiler_cache(self, kind, key, row, path):
        for attempt in range(2):
            with tempfile.TemporaryDirectory(dir=path.parent) as stage:
                payload = Path(stage) / 'payload'
                try:
                    found = self.compiler_cache('get', kind, key, row['sha256'], str(row['bytes']), payload.resolve())
                except subprocess.TimeoutExpired:
                    if attempt:
                        raise
                    host.remaining(self.deadline)
                    print(f'Compiler cache GET timed out for {key}, retrying once', file=sys.stderr, flush=True)
                    continue
                if not found:
                    raise CompilerCacheMiss(key)
                if payload.stat().st_size != row['bytes'] or host.archive_sha(payload, self.deadline) != row['sha256']:
                    raise ValueError('compiler cache payload differs from its address: ' + key)
                payload.replace(path)
                return

    def fetch(self, tag, asset, path, *, report_digest=None):
        digest = (asset.get('digest') or '').removeprefix('sha256:')
        if asset.get('state') != 'uploaded' or not valid_digest(digest):
            raise ValueError('incomplete Release asset: ' + asset['name'])
        with path.open('wb') as output:
            for block in self.http.asset(asset, tag):
                output.write(block)
        config = os.environ.get('TRURETURING_REPORT_READBACK_ROOT')
        if report_digest is not None and config:
            result = subprocess.run(
                ['mise', '-C', config, 'exec', 'http:chrono-host-release', '--', 'chrono-host-release',
                 'verify-release-readback', CANDIDATE, report_digest, str(path.resolve())],
                input=json_body(asset), stdout=subprocess.PIPE, check=True,
                timeout=None if self.deadline is None else host.remaining(self.deadline))
            if result.stdout != (report_digest + '\n').encode('ascii'):
                raise ValueError('unexpected report index digest from chrono-host-release')
            return result.stdout[:-1].decode('ascii')
        if path.stat().st_size != asset['size']:
            raise ValueError('Release asset readback differs from metadata')
        actual = host.archive_sha(path, self.deadline)
        if actual != digest:
            raise ValueError('Release asset readback differs from metadata')
        return actual

    def confirmed(self, rows):
        config = os.environ.get('TRURETURING_CACHE_INVENTORY_ROOT')
        if config and (Path(config) / '.config/mise/conf.d/cache-inventory.toml').is_file():
            catalogs = {}
            for tag in sorted({row['version'] for row in rows.values()}):
                entry = self.catalog(tag)
                catalogs[tag] = list(entry[1].values()) if entry else []
            result = subprocess.run(
                ['mise', '-C', config, 'exec', 'http:trureturing-cache-inventory',
                 'http:chrono-host-release', '--', 'trureturing-cache-inventory'],
                input=json_body({'rows': rows, 'catalogs': catalogs}), stdout=subprocess.PIPE,
                check=True, timeout=None if self.deadline is None else host.remaining(self.deadline))
            return json.loads(result.stdout)
        confirmed = {}
        for name, row in rows.items():
            catalog = self.catalog(row['version'])
            asset = catalog[1].get(row['asset']) if catalog else None
            if (asset and asset['state'] == 'uploaded' and asset['size'] == row['bytes']
                    and asset['digest'] == 'sha256:' + row['sha256']):
                confirmed[name] = row
        return confirmed

    def download(self, row, path):
        digest = row['sha256']
        if row['version'] == ACTIONS_CACHE:
            if not UNIT_ASSET.fullmatch(row['asset']) or row['asset'] != f'compiler-unit-{row["fingerprint"]}.tar.gz':
                raise ValueError('invalid compiler cache unit identity')
            self.get_compiler_cache('unit', row.get('cache_id', row['fingerprint']), row, path)
            return 'actions-cache'
        if (self.actions('get', row['key'], digest, path) and path.is_file()
                and path.stat().st_size == row['bytes'] and host.archive_sha(path, self.deadline) == digest):
            return 'actions-cache'
        entry = self.catalog(row['version'])
        asset = entry[1].get(row['asset']) if entry else None
        if (not asset or asset['size'] != row['bytes'] or asset['digest'] != 'sha256:' + digest
                or asset.get('state') != 'uploaded'):
            raise ValueError('versioned shard metadata differs from index: ' + row['asset'])
        self.fetch(row['version'], asset, path)
        return 'github-release'

    def compiler_evidence(self, rows, modules):
        """Load import traces once per selected archive, including sources with no published evidence."""
        from lean_module_shards import archive_imports, valid_record

        complete = {}
        pending = {}
        for key, row in rows.items():
            sha = row['sha256']
            names = modules.keys() & row['members']
            evidence = row.get('compiler_evidence')
            if isinstance(evidence, dict) and evidence.get('archive') == sha:
                records = evidence.get('modules')
                if (isinstance(records, dict) and names <= records.keys()
                        and all(records[n] is None or valid_record(records[n]) for n in names)):
                    complete[key] = row
                    continue
            pending.setdefault(sha, []).append((key, row, names))

        if not pending:
            return complete

        def load(entries):
            selected = {name for _, _, names in entries for name in names}
            row = entries[0][1]
            with tempfile.TemporaryDirectory() as temp:
                archive = Path(temp) / 'shard.tar.gz'
                try:
                    self.download(row, archive)
                except CompilerCacheMiss:
                    # A discovered Actions-only unit can disappear before planning finishes.
                    return {}
                records = archive_imports(archive, row, modules, selected, root=self.root)
            if records.keys() != selected:
                raise ValueError('incomplete compiler import evidence: ' + row['asset'])
            loaded = {}
            for key, entry, names in entries:
                evidence = {'archive': entry['sha256'], 'modules': {n: records[n] for n in names}}
                loaded[key] = dict(entry, compiler_evidence=evidence)
            return loaded

        # Limit the number of live archive copies. Each copy is deleted after its traces are read.
        with ThreadPoolExecutor(max_workers=4) as pool:
            for loaded in pool.map(load, pending.values()):
                complete.update(loaded)
        return complete

    def has_upload_reservation(self, release, name):
        # The release document can omit a starter which still reserves the name.
        states = []
        page = 1
        while True:
            rows = self.api(f'releases/{release}/assets?per_page=100&page={page}')
            states.extend(row['state'] for row in rows if row['name'] == name)
            if len(rows) < 100:
                return states == ['starter']
            page += 1

    def stage(self, version, name, path, digest, *, compiler_shard=False):
        if UNIT_ASSET.fullmatch(name) or UNIT_CATALOG.fullmatch(name):
            raise ValueError('temporary compiler units belong in Actions cache')
        primary_metadata = name in (INDEX, CANDIDATE, LAYOUT, PROMOTED, COMPILER_PLAN)
        worker_asset = self.kind == 'compiler' and self.lane is not None and not primary_metadata
        publisher('compiler-worker' if worker_asset else self.kind)
        stager = os.environ.get('TRURETURING_COMPILER_SHARD_STAGER') if compiler_shard else None
        # The planner owns the shared Release. Each worker alone creates its overflow parts.
        first_overflow = 2 + (self.lane or 0)
        stop = min(first_overflow + 9998 * self.lanes, UNIT_PART_START)
        parts = chain((1,), range(first_overflow, stop, self.lanes))
        for part in parts:
            tag = version if part == 1 else f'{version}-part-{part}'
            catalog = self.catalog(tag, create=self.lane is None or part != 1, writing=True)
            if catalog is None:
                raise ValueError('planner did not prepare module Release: ' + tag)
            release, assets = catalog
            existing = assets.get(name)
            if not existing and not primary_metadata and len(assets) >= CAPACITY:
                continue
            if not existing:
                try:
                    if stager:
                        result = host.checked_run([stager, 'stage-release-asset', host.REPO,
                                                   str(release), name, digest, str(path)], self.deadline)
                        existing = json.loads(result.stdout)
                    else:
                        params = urlencode(dict(name=name, label=self.verified_label) if name == INDEX
                                           else dict(name=name))
                        url = f'https://uploads.github.com/repos/{host.REPO}/releases/{release}/assets?{params}'
                        with self.http.request(url, method='POST', path=path) as response:
                            existing = json.load(response)
                except host.GitHubCommandError:
                    _, assets = self.catalog(tag, refresh=True)
                    existing = assets.get(name)
                    if not existing and not primary_metadata and len(assets) >= CAPACITY:
                        continue
                    if stager:
                        # The component already reconciled this write. Only the planner can select another part.
                        if (existing and existing['state'] == 'starter') or (
                                not existing and self.has_upload_reservation(release, name)):
                            continue
                        raise
                    if not existing:
                        raise
            if existing['state'] == 'starter':
                if not primary_metadata:
                    continue
                # The exclusive planner and finalizer can recover their own interrupted reservations.
                if existing['size'] or existing['name'] != name:
                    raise ValueError('invalid incomplete module Release metadata: ' + name)
                url = f'https://api.github.com/repos/{host.REPO}/releases/assets/{existing["id"]}'
                with self.http.request(url, method='DELETE'):
                    pass
                assets.pop(name)
                return self.stage(version, name, path, digest)
            if (existing['state'] != 'uploaded' or existing['digest'] != 'sha256:' + digest
                    or existing['size'] != path.stat().st_size):
                raise ValueError('immutable Release asset conflicts: ' + name)
            assets[name] = existing
            return tag, existing
        raise ValueError('module Release asset capacity exhausted')

    def latest(self, version=None):
        if version is None:
            source = self.current()
            if source is None:
                return None
            version = self.version(source)
        if not self.accepts_tag(version) or TAG.fullmatch(version)[3]:
            raise ValueError('invalid module cache version')
        return self.read_index(version, INDEX)

    def read_index(self, version, name):
        catalog = self.catalog(version)
        asset = catalog[1].get(name) if catalog else None
        if not asset or asset['state'] != 'uploaded' or not 0 < asset['size'] <= MAX_INDEX:
            raise ValueError('missing complete module version index: ' + version)
        with tempfile.TemporaryDirectory() as stage:
            path = Path(stage) / INDEX
            digest = (asset.get('digest') or '').removeprefix('sha256:')
            key = 'lean-module-index-' + version.removeprefix(PREFIX)
            if not (valid_digest(digest) and self.actions('get', key, digest, path) and path.is_file()
                    and path.stat().st_size == asset['size'] and host.archive_sha(path, self.deadline) == digest):
                self.fetch(version, asset, path)
            data = read(path)
        if (data['schema'] != 'lean-module-shards-v1' or data['version'] != version
                or data['source'] != TAG.fullmatch(version)[1]
                or data.get('kind', 'compiler') != self.kind):
            raise ValueError('module index identity differs from its version')
        return data

    def index_accepted(self, version):
        catalog = self.catalog(version, refresh=True, published_only=True)
        assets = catalog[1] if catalog else {}
        index = assets.get(INDEX)
        if not index or index['state'] != 'uploaded':
            return False
        if not 0 < index['size'] <= MAX_INDEX or not valid_digest((index.get('digest') or '').removeprefix('sha256:')):
            raise ValueError('invalid module index metadata')
        if self.kind == 'compiler' and index.get('label') == VERIFIED_INDEX:
            return True
        promotion = assets.get(PROMOTED)
        if promotion and promotion['state'] == 'uploaded':
            evidence = json_body({'index_digest': index['digest'], 'version': version})
            if promotion['digest'] != 'sha256:' + hashlib.sha256(evidence).hexdigest():
                raise ValueError('module promotion differs from release index')
            return True
        return index.get('label') == self.verified_label or self.marker_source() == TAG.fullmatch(version)[1]

    def published(self, version):
        """Read a promoted source after the rolling marker has already advanced."""
        if not self.accepts_tag(version) or TAG.fullmatch(version)[3]:
            raise ValueError('invalid requested publication version')
        if not self.index_accepted(version):
            return None
        self.require_source_tag(version)
        return self.latest(version)

    def require_source_tag(self, version):
        ref = self.api('git/ref/tags/' + version)['object']
        if ref['type'] != 'commit' or ref['sha'] != TAG.fullmatch(version)[1]:
            raise ValueError('module tag differs from its claimed source')

    def matches_checkpoint(self, tag, asset, fingerprint):
        if asset.get('label'):
            return asset['label'] == fingerprint
        # RFC 1952 FNAME follows the ten-byte fixed header in archives produced by pack_shard.
        size = 10 + 64 + 1
        if asset['size'] < size:
            return False
        header = b''.join(self.http.asset(asset, tag, 0, size))
        return header[:4] == b'\x1f\x8b\x08\x08' and header[10:] == fingerprint.encode('ascii') + b'\0'

    def partials(self, plan):
        expected = {}
        for name, row in plan['shards'].items():
            expected[row['asset']] = (name, row)
            if self.kind == 'report' or 'assembly' in row:
                continue
            legacy_key = plan['mathlib'] + '-' + name
            expected.setdefault(legacy_key + '.tar.gz', (name, dict(row, key=legacy_key, asset=legacy_key + '.tar.gz')))
        result = {}
        owned_reports = {}
        conflicting_reports = set()
        version = plan['version']
        for tag, assets in self.candidates(plan):
            owned_report = self.kind == 'report' and (tag == version or tag.startswith(version + '-part-'))
            for name in expected.keys() & assets.keys():
                shard, row = expected[name]
                asset = assets[name]
                digest = (asset.get('digest') or '').removeprefix('sha256:')
                if (asset.get('state') != 'uploaded' or not valid_digest(digest)
                        or asset['size'] <= 0 or not self.matches_checkpoint(tag, asset, row['fingerprint'])):
                    continue
                candidate = {**row, 'sha256': digest, 'bytes': asset['size'], 'version': tag}
                if owned_report and owned_reports.setdefault(shard, candidate)['sha256'] != digest:
                    raise ValueError('conflicting partials for module shard: ' + shard)
                if result.setdefault(shard, candidate)['sha256'] != digest:
                    if self.kind != 'report':
                        raise ValueError('conflicting partials for module shard: ' + shard)
                    conflicting_reports.add(shard)
        # Only an archive bound to this publication resolves a disagreement across sources.
        for shard in sorted(conflicting_reports):
            candidate = owned_reports.get(shard)
            if candidate is None:
                raise ValueError('conflicting partials for module shard: ' + shard)
            self.require_source_tag(candidate['version'])
            result[shard] = candidate
        return result

    def save(self, plan, name, path, row):
        if not self.accepts_tag(plan['version']) or plan['shards'][name]['fingerprint'] != row['fingerprint']:
            raise ValueError('shard does not belong to its plan')
        if plan['shards'][name].get('assembly') != row.get('assembly') or (
                'assembly' in row and (row['asset'] != plan['shards'][name]['asset']
                                       or row['asset'] != assembly_row(row, row['assembly'])['asset'])):
            raise ValueError('compiler shard assembly differs from plan')
        if path.stat().st_size != row['bytes'] or host.archive_sha(path, self.deadline) != row['sha256']:
            raise ValueError('local shard differs from its advertised payload')
        if match := UNIT_ASSET.fullmatch(row['asset']):
            if self.kind != 'compiler' or match[1] != name or name != row['fingerprint']:
                raise ValueError('invalid compiler unit identity')
            publisher('compiler-worker')
            cache_id = row.get('cache_id', name)
            self.compiler_cache('put', 'unit', cache_id, row['sha256'], str(row['bytes']), path.resolve())
            return dict(row, version=ACTIONS_CACHE)
        tag, _ = self.stage(plan['version'], row['asset'], path, row['sha256'],
                            compiler_shard=self.kind == 'compiler')
        self.actions('put', row['key'], row['sha256'], path)
        return {**row, 'version': tag}

    def compiler_seeds(self, plan):
        from lean_module_dag import recovery_index
        catalogs, assets = [], {}
        for key, row in self.cache_entries('unit').items():
            asset = dict(digest='sha256:' + row['sha256'], size=row['bytes'], state='uploaded')
            assets[f'compiler-unit-{key}.tar.gz'] = ACTIONS_CACHE, asset
        if assets:
            with tempfile.TemporaryDirectory() as temp:
                path = Path(temp) / 'catalog.json'
                # Actions lists caches in creation order. An interrupted recent
                # plan gets the first choice of candidates for its matching inputs.
                for key, row in reversed(self.cache_entries('catalog').items()):
                    try:
                        self.get_compiler_cache('catalog', key, row, path)
                    except CompilerCacheMiss:
                        continue
                    catalogs.append(read(path))
        for tag, entries in self.candidates(dict(plan, source_only=False), include_units=True):
            for name, asset in entries.items():
                if UNIT_ASSET.fullmatch(name) and asset['state'] == 'uploaded':
                    assets.setdefault(name, (tag, asset))
                if UNIT_CATALOG.fullmatch(name) and asset['state'] == 'uploaded':
                    if not 0 < asset['size'] <= MAX_INDEX or name[15:-5] != asset['digest'].removeprefix('sha256:'):
                        raise ValueError('invalid compiler unit catalog')
                    with tempfile.TemporaryDirectory() as temporary:
                        path = Path(temporary) / 'catalog.json'
                        self.fetch(tag, asset, path)
                        catalogs.append(read(path))
        return recovery_index(plan, catalogs, assets)

    def save_compiler_catalog(self, version, catalog):
        if self.kind != 'compiler' or not self.accepts_tag(version):
            raise ValueError('invalid compiler catalog version')
        publisher('compiler')
        data = json_body(catalog)
        if len(data) > MAX_INDEX:
            raise ValueError('compiler unit catalog exceeds release metadata limit')
        sha = hashlib.sha256(data).hexdigest()
        with tempfile.TemporaryDirectory() as stage:
            path = Path(stage) / 'catalog.json'
            path.write_bytes(data)
            self.compiler_cache('put', 'catalog', sha, sha, str(len(data)), path.resolve())

    def compiler_receipts(self, plan):
        from lean_module_dag import unit_row
        units = plan.get('compiler_dag', {}).get('units', {})
        if not units:
            return {}
        entries = self.cache_entries('unit')
        if plan['compiler_dag'].get('coherent'):
            cached = select_receipts(plan, entries, [])
            if cached.keys() == units.keys():
                return cached
            return select_receipts(plan, entries, self.physical_checkpoints(plan))
        # Early plans reserved groups of Release parts. Reconcile those addresses
        # once per coordinator startup, including interrupted-upload overflow.
        historical = {}
        for key in units.keys() - entries.keys():
            unit = units[key]
            if 'part' in unit:
                historical.setdefault(unit['part'], {})[unit['asset']] = key
        if historical:
            for tag, assets in self.candidates(dict(plan, source_only=True), include_units=True):
                part = TAG.fullmatch(tag)[3]
                if part is None:
                    continue
                for offset in range(8):
                    expected = historical.get(int(part) - offset, {})
                    for name in expected.keys() & assets.keys():
                        asset = assets[name]
                        sha = (asset.get('digest') or '').removeprefix('sha256:')
                        if asset['state'] == 'uploaded' and valid_digest(sha) and asset['size'] > 0:
                            entries.setdefault(expected[name], dict(version=tag, sha256=sha, bytes=asset['size']))
        return {key: dict(unit_row(key, units[key]['members']), **entries[key]) for key in units.keys() & entries.keys()}

    def physical_checkpoints(self, plan):
        candidates = [(tag, asset) for tag, rows in self.candidates(dict(plan, source_only=True))
                      for asset in rows.values() if asset['name'].startswith('compiler-shard-')
                      and asset['state'] == 'uploaded']

        def checked(candidate):
            tag, asset = candidate
            sha = (asset.get('digest') or '').removeprefix('sha256:')
            if not valid_digest(sha) or asset['size'] <= 0:
                raise ValueError('invalid physical compiler checkpoint address')
            if sha not in self.assembly_origins:
                self.assembly_origins[sha] = read_origin(self.http, asset, tag)
            return physical_row(plan, self.assembly_origins[sha], tag, asset['name'], sha, asset['size'])

        with ThreadPoolExecutor(max_workers=4) as pool:
            return list(pool.map(checked, candidates))

    def staged_index(self, version):
        if not self.accepts_tag(version) or TAG.fullmatch(version)[3]:
            raise ValueError('invalid staged module version')
        catalog = self.catalog(version, refresh=True)
        assets = catalog[1] if catalog else {}
        for name in (CANDIDATE, INDEX):
            asset = assets.get(name)
            if asset and asset['state'] == 'uploaded':
                index = self.read_index(version, name)
                output = os.environ.get('GITHUB_OUTPUT')
                if output:
                    digest = asset['digest'].removeprefix('sha256:')
                    if not valid_digest(digest):
                        raise ValueError('invalid candidate index digest')
                    with open(output, 'a') as stream:
                        print('candidate_sha256=' + digest, file=stream)
                return index
        return None

    def publication_layout(self, version, name=LAYOUT):
        catalog = self.catalog(version)
        asset = catalog[1].get(name) if catalog else None
        if not asset or (asset['state'] == 'starter' and asset['size'] == 0):
            return None
        if not 0 < asset['size'] <= MAX_INDEX:
            raise ValueError('invalid module publication layout size')
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / name
            self.fetch(version, asset, path)
            return read(path)

    def save_publication_layout(self, version, layout, name=LAYOUT):
        data = json_body(layout)
        if len(data) > MAX_INDEX:
            raise ValueError('invalid module publication layout size')
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / name
            path.write_bytes(data)
            self.stage(version, name, path, hashlib.sha256(data).hexdigest())

    def splits(self, plan):
        result = {}
        expected = {}
        for group, row in plan['shards'].items():
            expected[split_filename(group, row['fingerprint'], row.get('assembly'))] = (group, True)
            if 'assembly' not in row:
                expected['split-' + row['fingerprint'] + '.json'] = (group, False)
        for tag, assets in self.candidates(plan):
            for filename in sorted(expected.keys() & assets.keys(), key=lambda key: not expected[key][1]):
                group, qualified = expected[filename]
                if group in result:
                    continue
                asset = assets[filename]
                fingerprint = plan['shards'][group]['fingerprint']
                if asset.get('state') != 'uploaded' or not 0 < asset['size'] <= MAX_INDEX:
                    continue
                with tempfile.TemporaryDirectory() as temp:
                    path = Path(temp) / filename
                    self.fetch(tag, asset, path)
                    split = read(path)
                contents = [name for members in split['layout'].values() for name in members]
                if (split['fingerprint'] != fingerprint or split.get('assembly') != plan['shards'][group].get('assembly')
                        or sorted(contents) != sorted(plan['shards'][group]['members'])):
                    raise ValueError('split members differ from planned shard')
                if split['group'] != group:
                    owner = split['group']
                    if qualified or not all(n == owner or n.startswith(owner + '.') for n in contents):
                        raise ValueError('split group differs from its address')
                    # Historical filenames identified members only. A new boundary may own the same members.
                    continue
                result[group] = split['layout']
        return result

    def save_split(self, plan, group, layout):
        row = plan['shards'][group]
        fingerprint = row['fingerprint']
        split = {'group': group, 'fingerprint': fingerprint, 'layout': layout}
        if 'assembly' in row:
            split['assembly'] = row['assembly']
        data = json_body(split)
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / 'split.json'
            path.write_bytes(data)
            name = split_filename(group, fingerprint, row.get('assembly'))
            self.stage(plan['version'], name, path, hashlib.sha256(data).hexdigest())

    def clear_label(self, asset, fingerprint, size, digest):
        if (not asset or asset.get('label') != fingerprint or asset.get('state') != 'uploaded'
                or asset.get('size') != size or asset.get('digest') != 'sha256:' + digest):
            return
        updated = self.api(f'releases/assets/{asset["id"]}', 'PATCH', label='')
        if (updated.get('label') or any(updated[k] != asset[k] for k in ('id', 'name', 'size', 'digest', 'state'))):
            raise ValueError('Release asset metadata differs after clearing label: ' + asset['name'])
        asset.update(updated)

    def clear_indexed_labels(self, index, *, local_only=False):
        version = index['version']
        local_tags = {version}
        for row in index['shards'].values():
            tag = row['version']
            if tag == version or tag.startswith(version + '-part-'):
                local_tags.add(tag)
            elif local_only:
                continue
            catalog = self.catalog(tag)
            if catalog:
                self.clear_label(catalog[1].get(row['asset']), row['fingerprint'], row['bytes'], row['sha256'])
        for tag in local_tags:
            catalog = self.catalog(tag)
            if not catalog:
                continue
            for name, asset in catalog[1].items():
                fingerprint = asset.get('label')
                if not valid_digest(fingerprint) or name != 'split-' + fingerprint + '.json':
                    continue
                if asset.get('state') != 'uploaded' or not 0 < asset['size'] <= MAX_INDEX:
                    continue
                with tempfile.TemporaryDirectory() as temp:
                    path = Path(temp) / 'split.json'
                    self.fetch(tag, asset, path)
                    split = read(path)
                layout = split.get('layout', {})
                if (split.get('fingerprint') != fingerprint or not layout
                        or any(k not in index['shards'] or index['shards'][k]['members'] != v
                               for k, v in layout.items())):
                    continue
                from lean_module_cache import shard_fingerprint
                members = [n for part in layout.values() for n in part]
                if shard_fingerprint(index['mathlib'], index['targets'], members) == fingerprint:
                    self.clear_label(asset, fingerprint, asset['size'], asset['digest'][7:])
        catalog = self.catalog(version)
        if catalog:
            data = json_body(index)
            digest = hashlib.sha256(data).hexdigest()
            self.clear_label(catalog[1].get(INDEX), digest, len(data), digest)

    def stage_index(self, index):
        publisher(self.kind)
        source = index['source']
        if index['version'] != self.version(source) or not re.fullmatch('[0-9a-f]{40}', source):
            raise ValueError('invalid module version for publication')
        self.inventory.clear()
        if self.confirmed(index['shards']).keys() != index['shards'].keys():
            raise ValueError('complete module index references an unavailable shard')
        data = json_body(index)
        digest = hashlib.sha256(data).hexdigest()
        with tempfile.TemporaryDirectory() as stage:
            path = Path(stage) / INDEX
            path.write_bytes(data)
            version, asset = self.stage(index['version'], CANDIDATE, path, digest)
            readback = Path(stage) / 'readback'
            verified = self.fetch(version, asset, readback, report_digest=digest if self.kind == 'report' else None)
            key = 'lean-module-index-' + source + self.suffix
            self.actions('put', key, verified, readback)
            if self.kind == 'report' and (output := os.environ.get('GITHUB_OUTPUT')):
                with open(output, 'a') as stream:
                    print('report_sha256=' + verified, file=stream)

    def publish(self, index):
        self.stage_index(index)
        self.promote(index['version'])

    def promote(self, version):
        publisher(self.kind)
        index = self.staged_index(version)
        if index is None:
            raise ValueError('complete staged module index unavailable: ' + version)
        source = index['source']
        data = json_body(index)
        digest = hashlib.sha256(data).hexdigest()
        expected = os.environ.get(f'LEAN_{self.kind.upper()}_VERIFIED_INDEX_SHA256')
        if expected != digest:
            raise ValueError(f'{self.kind} publication requires the verified index digest')
        if self.kind == 'report':
            self.require_source_tag(version)
            if index.get('compiler_version') != PREFIX + source:
                raise ValueError('report index differs from its compiler source')
            current = self.current()
            if current and current != source:
                comparison = self.api(f'compare/{current}...{source}?per_page=1')
                if comparison['merge_base_commit']['sha'] not in (current, source):
                    raise ValueError('divergent report publication')
        if self.confirmed(index['shards']).keys() != index['shards'].keys():
            raise ValueError('staged module index references an unavailable shard')
        self.present(index)
        self.clear_indexed_labels(index)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, INDEX)
            path.write_bytes(data)
            tag, asset = self.stage(version, INDEX, path, digest)
            self.fetch(tag, asset, path)
            if asset.get('label') != self.verified_label:
                # A previous publisher staged these exact bytes under the final name.
                updated = self.api(f'releases/assets/{asset["id"]}', 'PATCH', label=self.verified_label)
                if updated['label'] != self.verified_label or updated['digest'] != asset['digest']:
                    raise ValueError(f'{self.kind} acceptance label update did not persist')
        return 'published'
