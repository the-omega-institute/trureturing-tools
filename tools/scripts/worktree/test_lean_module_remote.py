"""Versioned module Release assets, mutable Actions keys, retries and independent readback."""

from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import io
import json
import subprocess
from pathlib import Path
import tempfile
from threading import Barrier
import unittest
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

import lean_module_cache as cache
import lean_module_remote as transport


class PublicationDiscovery(unittest.TestCase):
    def setUp(self):
        origin = tempfile.TemporaryDirectory()
        self.addCleanup(origin.cleanup)
        self.origin = Path(origin.name)
        self.git('init', '--bare', '--quiet')
        tree = self.git('mktree', input='')
        self.base = self.git('commit-tree', tree, '-m', 'base')
        self.main = self.git('commit-tree', tree, '-p', self.base, '-m', 'main')
        self.side = self.git('commit-tree', tree, '-p', self.base, '-m', 'side')
        self.tip = self.git('commit-tree', tree, '-p', self.main, '-p', self.side, '-m', 'merge')
        self.git('update-ref', 'refs/heads/dev', self.tip)
        self.deadline = transport.host.operation_deadline()
        self.endpoint = 'https://github.com/fixture/cache.git'
        self.query = ['git', '-c', 'protocol.version=2', 'ls-remote', '--tags',
                      self.endpoint, 'refs/tags/lean-modules-*']
        checked_run = transport.host.checked_run

        def local_git(command, deadline):
            self.assertIs(deadline, self.deadline)
            return checked_run([self.origin.as_uri() if arg == self.endpoint else arg for arg in command], deadline)

        self.enterContext(patch.object(transport.host, 'REPO', 'fixture/cache'))
        self.run_git = self.enterContext(patch.object(transport.host, 'checked_run', side_effect=local_git))
        self.gh = self.enterContext(patch.object(transport.host, 'gh', return_value=json.dumps(
            dict(protected=True, commit=dict(sha=self.tip)))))

    def git(self, *args, input=None):
        return subprocess.run(['git', '-C', self.origin, '-c', 'user.name=Fixture',
                               '-c', 'user.email=fixture@example.invalid', *args],
                              input=input, text=True, check=True, capture_output=True).stdout.strip()

    def tag(self, source, suffix='', target=None):
        self.git('update-ref', 'refs/tags/lean-modules-' + source + suffix, target or source)

    def assert_one_tag_query(self):
        self.assertEqual([(self.query, self.deadline)], [call.args for call in self.run_git.call_args_list
                                                       if 'ls-remote' in call.args[0]])

    def test_empty_and_other_names_skip_dev_lookup(self):
        remote = transport.Remote(self.origin, self.deadline)
        self.assertIsNone(remote.current())
        self.assert_one_tag_query()
        self.run_git.reset_mock()

        self.tag(self.tip, '-report', self.base)
        self.tag(self.tip, '-part-2', self.base)
        self.git('update-ref', 'refs/tags/unrelated', self.tip)
        self.assertIsNone(remote.current())
        self.assert_one_tag_query()
        self.gh.assert_not_called()

    def test_current_checks_compiler_and_report_tags_in_dev_first_parent_order(self):
        for source in (self.tip, self.side, self.main, self.base):
            self.tag(source)
        for source in (self.tip, self.side, self.base):
            self.tag(source, '-report')

        for kind, accepted, checked in (('compiler', self.main, [self.tip, self.main]),
                                        ('report', self.base, [self.tip, self.base])):
            with self.subTest(kind=kind):
                self.run_git.reset_mock()
                self.gh.reset_mock()
                remote = transport.Remote(self.origin, self.deadline, kind=kind)
                with patch.object(remote, 'index_accepted', side_effect=lambda tag: tag == remote.version(accepted)) as index:
                    self.assertEqual(accepted, remote.current())
                self.assertEqual([remote.version(sha) for sha in checked],
                                 [call.args[0] for call in index.call_args_list])
                self.assert_one_tag_query()
                self.gh.assert_called_once_with(self.deadline, 'api', 'repos/fixture/cache/branches/dev')

    def test_matching_tag_with_wrong_target_is_rejected(self):
        self.tag(self.tip, target=self.base)
        remote = transport.Remote(self.origin, self.deadline)
        with self.assertRaisesRegex(ValueError, 'module tag differs from its claimed source'):
            remote.current()
        self.assert_one_tag_query()
        self.gh.assert_not_called()

    def test_annotated_tag_is_rejected_even_when_its_object_id_matches_the_name(self):
        self.git('-c', 'tag.gpgSign=false', 'tag', '-am', 'annotation', 'annotated', self.tip)
        self.tag(self.git('rev-parse', 'refs/tags/annotated'), '-report')
        remote = transport.Remote(self.origin, self.deadline, kind='report')
        with self.assertRaisesRegex(ValueError, 'module tag differs from its claimed source'):
            remote.current()
        self.assert_one_tag_query()
        self.gh.assert_not_called()


class Service:
    def __init__(self):
        self.releases = {}
        self.creates = Counter()
        self.files = {}
        self.ref = None
        self.patches = []
        self.uploads = 0
        self.reads = []
        self.page_updates = []

    def api(self, path, **args):
        body = json.loads(args['payload']) if args.get('payload') else {}
        if path.startswith('releases/tags/'):
            tag = path.split('/')[-1]
            if tag not in self.releases:
                raise transport.host.GitHubCommandError(1, ['gh'], stderr='HTTP 404: missing')
            return self.releases[tag]
        if path == 'releases':
            tag = body['tag_name']
            self.creates[tag] += 1
            release = {**body, 'id': len(self.releases) + 1, 'draft': False, 'assets': []}
            self.releases[tag] = release
            return release
        if path.startswith('releases/assets/'):
            assert args['method'] == 'PATCH' and body.get('label') in ('', transport.VERIFIED_INDEX, transport.VERIFIED_REPORT_INDEX)
            asset_id = int(path.split('/')[-1])
            asset = next(a for r in self.releases.values() for a in r['assets'] if a['id'] == asset_id)
            asset.update(body)
            self.patches.append(asset_id)
            return asset
        if path.startswith('releases/') and args['method'] == 'PATCH':
            rid = int(path.split('/')[1])
            release = next(r for r in self.releases.values() if r['id'] == rid)
            release.update(body)
            self.page_updates.append(rid)
            return release
        if path.startswith('releases/'):
            rid = int(path.split('/')[1])
            assets = next(r['assets'] for r in self.releases.values() if r['id'] == rid)
            page = int(parse_qs(urlsplit(path).query)['page'][0])
            return assets[(page-1)*100:page*100]
        if path.startswith('git/ref/tags/'):
            source = transport.TAG.fullmatch(path.split('/')[-1])[1]
            return {'object': {'type': 'commit', 'sha': source}}
        if path.startswith('git/matching-refs/tags/'):
            prefix = path.removeprefix('git/matching-refs/tags/')
            return [{'ref': 'refs/tags/' + tag} for tag in self.releases if tag.startswith(prefix)]
        if path.startswith('git/refs'):
            self.ref = body['sha']
            return {}
        if path.startswith('compare/'):
            return {'merge_base_commit': {'sha': self.ref}}
        raise ValueError(path)

    def request(self, url, *, method='GET', path=None, headers=None, accept=None, authenticate=True, redirect=False, payload=None):
        if method == 'HEAD' and '/releases/download/' in url:
            assert not authenticate and redirect
            tag, name = urlsplit(url).path.split('/')[-2:]
            if (tag, name) not in self.files:
                raise transport.host.GitHubCommandError(1, ['HEAD'], stderr='HTTP 404: missing')
            response = io.BytesIO(b'')
            response.status = 302
            return response
        if '/releases/expanded_assets/' in url:
            assert method == 'GET' and not authenticate and accept == 'text/html'
            tag = urlsplit(url).path.split('/')[-1]
            assets = self.releases.get(tag, {}).get('assets', [])
            body = ''.join(f'<li><a href="/{transport.host.REPO}/releases/download/{tag}/{a["name"]}"></a>'
                           f'<clipboard-copy value="{a["digest"]}"></clipboard-copy></li>'
                           for a in assets if a['state'] == 'uploaded').encode()
            etag = '"' + hashlib.sha256(body).hexdigest() + '"'
            if headers.get('If-None-Match') == etag:
                raise transport.host.GitHubCommandError(1, ['GET'], stderr='HTTP 304: ')
            response = io.BytesIO(gzip.compress(body))
            response.headers = {'ETag': etag, 'Content-Encoding': 'gzip'}
            return response
        if method == 'DELETE':
            asset_id = int(urlsplit(url).path.split('/')[-1])
            for tag, release in self.releases.items():
                for asset in release['assets']:
                    if asset['id'] == asset_id:
                        release['assets'].remove(asset)
                        self.files.pop((tag, asset['name']), None)
                        return io.BytesIO(b'')
            raise AssertionError('missing asset to delete')
        params = parse_qs(urlsplit(url).query)
        rid = int(urlsplit(url).path.split('/')[-2])
        tag, release = next((tag, r) for tag, r in self.releases.items() if r['id'] == rid)
        payload = path.read_bytes()
        name = params['name'][0]
        if any(a['name'] == name for a in release['assets']):
            raise transport.host.GitHubCommandError(1, ['gh'], stderr='HTTP 422: already_exists')
        if 'label' in params:
            expected = transport.VERIFIED_REPORT_INDEX if tag.endswith('-report') else transport.VERIFIED_INDEX
            assert name == transport.INDEX and params['label'] == [expected]
        asset = {'name': name, 'label': params.get('label', [None])[0], 'digest': 'sha256:' + hashlib.sha256(payload).hexdigest(),
                 'id': self.uploads + 1, 'size': len(payload), 'state': 'uploaded'}
        self.files[tag, name] = payload
        release['assets'].append(asset)
        self.uploads += 1
        return io.BytesIO(json.dumps(asset).encode())

    def asset(self, asset, tag, offset=0, length=None):
        self.reads.append((asset['name'], offset, length))
        data = self.files[tag, asset['name']]
        yield data[offset:offset+length] if length is not None else data[offset:]


class VersionedShards(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.service = Service()
        self.ci = {}
        self.hits = []
        self.remote = transport.Remote(self.root)
        self.remote.http = self.service
        self.remote.marker_source = lambda: self.service.ref
        self.remote.publication_sources = lambda: (match[1] for tag in sorted(self.service.releases, reverse=True)
                                                if (match := transport.TAG.fullmatch(tag))
                                                and not (match[2] or match[3]))
        publish = self.remote.publish
        def verified_publish(index):
            digest = hashlib.sha256(transport.json_body(index)).hexdigest()
            with patch.dict(transport.os.environ, {'LEAN_COMPILER_VERIFIED_INDEX_SHA256':digest}):
                publish(index)
        self.remote.publish = verified_publish
        self.remote.tags = lambda current, base: [current, *(t for t in self.service.releases if t != current)]
        def actions(operation, key, digest, path):
            if operation == 'put':
                self.ci[key] = path.read_bytes()
                return True
            if key in self.ci:
                self.hits.append(key)
                path.write_bytes(self.ci[key])
                return True
            return False
        self.remote.actions = actions
        self.checkpoints = {}
        def compiler_cache(operation, kind, *args):
            if operation == 'list':
                args[0].write_text(json.dumps([dict(id=k, sha256=d, bytes=b) for t, k, d, b in self.checkpoints
                                               if t == kind]))
                return True
            key, sha, size, path = args
            address = kind, key, sha, int(size)
            if operation == 'put':
                self.checkpoints[address] = path.read_bytes()
                return True
            if address in self.checkpoints:
                path.write_bytes(self.checkpoints[address])
                return True
            return False
        self.remote.compiler_cache = compiler_cache
        guard = patch.object(transport, 'publisher', return_value=dict(run='9', attempt='1'))
        guard.start()
        self.addCleanup(guard.stop)

    def test_download_reports_the_transport_delivering_the_verified_bytes(self):
        row = self.save(self.plan('a' * 40), b'bytes')
        target = self.root / 'download'
        self.assertEqual(self.remote.download(row, target), 'actions-cache')
        self.ci[row['key']] = b'wrong'
        self.assertEqual(self.remote.download(row, target), 'github-release')
        self.assertEqual(gzip.decompress(target.read_bytes()), b'bytes')

    def test_pinned_compiler_plan_is_reused_before_analyzing_the_checkout(self):
        import lean_module_cache as cache

        source = 'a' * 40
        version = transport.PREFIX + source
        plan = dict(schema=cache.SCHEMA, kind='compiler', source=source, version=version,
                    lanes=[[0]], shards={}, compiler_dag={'units': {}})
        output = self.root / 'compiler-plan.json'
        argv = ['lean_module_cache', 'plan', '--kind', 'compiler', '--compiler-dag',
                '--prepare-release', '--output', str(output)]
        with patch.object(cache.sys, 'argv', argv), patch.object(cache.compiler, 'checkout', return_value=source), \
                patch.object(transport, 'Remote', return_value=self.remote), \
                patch.object(cache, 'plan_publication', side_effect=[plan, AssertionError('re-analyzed pinned source')]) as analyze:
            self.assertEqual(cache.run(), 0)
            first = output.read_bytes()
            output.unlink()
            self.assertEqual(cache.run(), 0)
            self.assertEqual(output.read_bytes(), first)
        analyze.assert_called_once()
        self.assertIn((version, transport.COMPILER_PLAN), self.service.files)

    def plan(self, source, name='Small', fingerprint='c'):
        version = transport.PREFIX + source
        key = 'abcd-' + name
        row = {'key': key, 'members': [name], 'fingerprint': fingerprint*64, 'asset': key+'.tar.gz'}
        return {'schema':'lean-module-shards-v1', 'source':source, 'shards':{name:row},
                'version':version, 'mathlib':'abcd', 'targets':{name:{'shard':name}}}

    def save(self, plan, content, *, legacy=False):
        name = next(iter(plan['shards']))
        row = plan['shards'][name]
        path = self.root / row['asset']
        with path.open('wb') as out, gzip.GzipFile(fileobj=out, filename='' if legacy else row['fingerprint'],
                                                   mode='wb', mtime=0) as archive:
            archive.write(content)
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        saved = self.remote.save(plan, name, path, {**row, 'bytes': path.stat().st_size, 'sha256': digest})
        if legacy:
            self.service.releases[saved['version']]['assets'][-1]['label'] = row['fingerprint']
            self.remote.inventory.clear()
        return saved

    def test_child_workflow_authority_is_scoped_to_compiler_workers(self):
        from lean_generation_checkpoints import publisher
        repo = transport.host.REPO
        env = dict(GITHUB_REPOSITORY=repo, GITHUB_REF='refs/heads/dev', GITHUB_REF_PROTECTED='true',
                   GITHUB_WORKFLOW_REF=f'{repo}/.github/workflows/ci-lean-generation-compile.yml@refs/heads/dev',
                   GITHUB_EVENT_NAME='workflow_dispatch', STRATALINT_CACHE_WRITES='true',
                   GITHUB_RUN_ID='7', GITHUB_RUN_ATTEMPT='1')
        with patch.dict(transport.os.environ, env):
            self.assertEqual(publisher('compiler-worker'), dict(run='7', attempt='1'))
            for kind in ('compiler', 'report'):
                with self.assertRaises(ValueError):
                    publisher(kind)
            with patch.dict(transport.os.environ, GITHUB_EVENT_NAME='push'), self.assertRaises(ValueError):
                publisher('compiler-worker')

    def test_pinned_compiler_upload_recovers_space_and_publishes_its_observed_shard(self):
        version = self.remote.version('a' * 40)
        plan = self.plan('a' * 40)
        attempts = []

        def stage(command, deadline):
            program, operation, repo, rid, name, digest, path = command
            self.assertEqual((program, operation, repo), ('pinned-stage', 'stage-release-asset', transport.host.REPO))
            self.assertEqual(deadline, self.remote.deadline)
            self.assertEqual(digest, hashlib.sha256(Path(path).read_bytes()).hexdigest())
            attempts.append(rid)
            if len(attempts) == 1:
                # A different worker consumed the last slot since this lane read the catalog.
                self.service.releases[version]['assets'].append({'name': 'peer-shard', 'state': 'uploaded'})
                raise transport.host.GitHubCommandError(1, command, stderr='asset missing')
            url = f'https://uploads.github.com/repos/{repo}/releases/{rid}/assets?name={name}'
            return subprocess.CompletedProcess(command, 0, self.service.request(url, method='POST', path=Path(path)).read())

        with patch.dict(transport.os.environ, TRURETURING_COMPILER_SHARD_STAGER='pinned-stage'), \
             patch.object(transport.host, 'checked_run', side_effect=stage), patch.object(transport, 'CAPACITY', 1):
            saved = self.save(plan, b'compiler payload')
            self.assertEqual(self.save(plan, b'compiler payload'), saved)
            self.assertEqual(attempts, ['1', '2'])
            self.assertEqual(saved['version'], version + '-part-2')
            index = {**plan, 'shards': {'Small': saved}}
            self.remote.publish(index)
            self.assertEqual(self.remote.latest(), index)

    def test_compiler_component_rejection_does_not_accept_conflicting_catalog_or_write_cache(self):
        plan = self.plan('a' * 40)

        def reject(command, deadline):
            name = plan['shards']['Small']['asset']
            self.service.releases[plan['version']]['assets'].append(
                {'name': name, 'state': 'uploaded', 'digest': 'sha256:' + '0'*64, 'size': 1})
            raise transport.host.GitHubCommandError(1, command, stderr='immutable release asset identity differs')

        with patch.dict(transport.os.environ, TRURETURING_COMPILER_SHARD_STAGER='pinned-stage'), \
             patch.object(transport.host, 'checked_run', side_effect=reject), \
             self.assertRaisesRegex(transport.host.GitHubCommandError, 'identity differs'):
            self.save(plan, b'compiler payload')
        self.assertFalse(self.ci)
        self.assertFalse(self.service.files)

    def test_shard_and_split_checkpoints_follow_selected_compiler_outputs(self):
        original = self.plan('a' * 40)
        old = self.save(original, b'original')
        expected = original['shards']['Small']

        def assembled(identity):
            return dict(original, shards={'Small': transport.assembly_row(expected, identity * 64)})

        first, second = assembled('a'), assembled('b')
        self.assertEqual(self.remote.partials(first), {})
        first_row = self.save(first, b'first')
        self.remote.save_split(first, 'Small', {'Small': ['Small']})
        self.assertEqual(self.remote.partials(second), {})
        self.assertEqual(self.remote.splits(second), {})
        second_row = self.save(second, b'second')
        self.assertEqual(len({r['key'] for r in (old, first_row, second_row)}), 1)
        self.assertEqual(len({r['asset'] for r in (old, first_row, second_row)}), 3)
        self.assertEqual(self.remote.partials(first)['Small'], first_row)
        self.assertEqual(self.remote.partials(second)['Small'], second_row)
        self.assertEqual(self.remote.splits(first), {'Small': {'Small': ['Small']}})
        self.ci.clear()
        for row, contents in ((old, b'original'), (first_row, b'first'), (second_row, b'second')):
            path = self.root / 'consumer'
            self.remote.download(row, path)
            self.assertEqual(gzip.decompress(path.read_bytes()), contents)

    def test_persisted_import_evidence_reuses_only_the_same_archive(self):
        source = self.plan('a' * 40)
        row = self.save(source, b'first')
        modules = {'Small': object()}
        record = {'Small': None}
        with patch('lean_module_shards.archive_imports', return_value=record) as scan:
            known = self.remote.compiler_evidence({'a': row, 'b': row}, modules)
            self.assertEqual(scan.call_count, 1)
            self.assertEqual(known['a']['compiler_evidence'], {'archive': row['sha256'], 'modules': record})
            self.assertEqual(known, self.remote.compiler_evidence(known, modules))
            self.assertEqual(scan.call_count, 1)
            next_row = self.save(self.plan('b' * 40), b'second')
            inherited = dict(next_row, compiler_evidence=known['a']['compiler_evidence'])
            result = self.remote.compiler_evidence({'new': inherited}, modules)
            self.assertEqual(result['new']['compiler_evidence']['archive'], next_row['sha256'])
            self.assertEqual(scan.call_count, 2)

    def test_split_physical_shards_recover_evicted_unit_and_unlock_matching_child(self):
        from lean_artifact_inventory import Module, PROJECT_BUILD
        from lean_module_remote import checked_physical
        from lean_module_dag import receipt_cache_id, unit_key, unit_row
        plan = self.plan('a' * 40)
        plan.update(mathlib_version='v1', inherited={}, shards={}, targets={})
        units, logical, deps = {}, {}, []
        for names in (['X.A', 'Y.A'], ['B']):
            inputs = {n: n for n in names}
            key = unit_key(plan['mathlib'], inputs, 'context')
            unit = dict(unit_row(key, names), context='context', deps=deps)
            units[key] = unit
            for n in names:
                plan['targets'][n] = {'key': n, 'shard': n}
                plan['shards'][n] = cache.shard_row(plan['mathlib'], 'v1', plan['targets'], n, [n], kind='compiler')
            cache_id = receipt_cache_id(key, unit, logical)
            payload = ('unit ' + names[0]).encode()
            sha = hashlib.sha256(payload).hexdigest()
            logical[key] = dict(unit_row(key, names), version=transport.ACTIONS_CACHE,
                                cache_id=cache_id, sha256=sha, bytes=len(payload))
            self.checkpoints['unit', cache_id, sha, len(payload)] = payload
            deps = [key]
        a, b = units
        plan['compiler_dag'] = dict(coherent=True, units=units, seeds={'owners': {}, 'rows': {}})
        address = logical[a]
        del self.checkpoints['unit', address['cache_id'], address['sha256'], address['bytes']]
        self.assertEqual(self.remote.compiler_receipts(plan), {})
        prepared = cache.assembly_plan(plan, logical)
        (self.root / PROJECT_BUILD).mkdir(parents=True)
        data = self.root / PROJECT_BUILD / 'out'
        data.write_bytes(transport.os.urandom(1024 * 1024))
        for i, group in enumerate(('X.A', 'Y.A')):
            shard = prepared['shards'][group]
            module = Module('trureturing', Path(group + '.lean'), Path('.'))
            with patch('lean_module_shards.checked_shard_files', return_value=({group: {Path('out')}}, {})):
                cache.measured_archives(self.root, {group: module}, group, [group], self.root,
                                        dict(prepared, kind='compiler', capacity=10**7), receipts=logical)
            path = self.root / (group + '.tar.gz')
            row = dict(shard, bytes=path.stat().st_size, sha256=hashlib.sha256(path.read_bytes()).hexdigest())
            self.remote.save(prepared, group, path, row)
            if i == 0:
                self.assertEqual(self.remote.compiler_receipts(plan), {})  # only half its members were assembled
        recovered = self.remote.compiler_receipts(plan)
        self.assertEqual(recovered[b], logical[b])
        copies = recovered[a].pop('physical')
        self.assertEqual(recovered[a], logical[a])
        self.assertEqual(checked_physical(plan, a, recovered[a], copies), copies)
        self.assertEqual({s['members'][0] for s in copies}, {'X.A', 'Y.A'})
        self.assertEqual(sum(length for _, _, length in self.service.reads), 2 * 32768)
        self.assertEqual(self.service.uploads, 2)
        with self.assertRaisesRegex(ValueError, 'incomplete'):
            checked_physical(plan, a, recovered[a], copies[:1])
        with self.assertRaisesRegex(ValueError, 'differs'):
            checked_physical(plan, a, dict(recovered[a], cache_id='0' * 64), copies)

    def test_units_and_catalogs_use_only_actions_and_recover_surviving_members(self):
        from lean_module_dag import unit_key, unit_row
        plan = self.plan('a' * 40)
        inputs = {'Small': 'compiler1', 'Other': 'compiler2'}
        key = unit_key(plan['mathlib'], inputs)
        row = unit_row(key, inputs)
        plan.update(shards={key: row}, lanes=[[]], targets={'Small': {'key': 'compiler1'}})
        self.remote.save_compiler_catalog(plan['version'], dict(mathlib=plan['mathlib'], units={key: inputs}))
        path = self.root / 'unit.tar.gz'
        with path.open('wb') as raw, gzip.GzipFile(fileobj=raw, filename=key, mode='wb', mtime=0) as archive:
            archive.write(b'checkpoint')
        sha = hashlib.sha256(path.read_bytes()).hexdigest()
        self.assertEqual(self.remote.compiler_receipts(dict(plan, compiler_dag={'units':{key:row}})), {})
        done = self.remote.save(plan, key, path, dict(row, sha256=sha, bytes=path.stat().st_size))
        self.assertEqual(done['version'], transport.ACTIONS_CACHE)
        old_row = dict(row, part=transport.UNIT_PART_START)
        old = self.remote.save(dict(plan, shards={key: old_row}), key, path,
                               dict(old_row, sha256=sha, bytes=path.stat().st_size))
        self.assertEqual(old['version'], transport.ACTIONS_CACHE)
        for filename in (row['asset'], 'compiler-units-' + sha + '.json'):
            with self.assertRaisesRegex(ValueError, 'Actions cache'):
                self.remote.stage(plan['version'], filename, path, sha)
        self.assertEqual(self.service.releases, {})
        self.assertEqual(self.ci, {})
        self.assertEqual(self.remote.compiler_receipts(dict(plan, compiler_dag={'units':{key:row}})), {key: done})
        output = self.root / 'copy.gz'
        self.remote.download(done, output)
        self.assertEqual(output.read_bytes(), path.read_bytes())
        later = dict(plan, version=transport.PREFIX+'b'*40)
        recovered = self.remote.compiler_seeds(later)
        self.assertEqual(set(recovered['targets']), {'Small'})
        self.assertEqual(recovered['shards'][key]['members'], ['Other', 'Small'])
        addr = 'unit', key, sha, path.stat().st_size
        self.checkpoints[addr] = b'bad'
        with self.assertRaisesRegex(ValueError, 'differs'):
            self.remote.download(done, output)
        self.checkpoints.pop(addr)
        with self.assertRaises(transport.CompilerCacheMiss):
            self.remote.download(done, output)
        self.assertEqual(self.remote.compiler_seeds(later)['targets'], {})
        self.checkpoints[addr] = path.read_bytes()
        lookup = self.remote.compiler_cache
        def evict_catalog(op, kind, *args):
            return False if (op, kind) == ('get', 'catalog') else lookup(op, kind, *args)
        with patch.object(self.remote, 'compiler_cache', side_effect=evict_catalog):
            self.assertEqual(self.remote.compiler_seeds(later)['targets'], {})

    def test_checkpoint_selection_follows_the_actual_parent_archive_on_restart(self):
        from lean_module_dag import checked_receipts, receipt_cache_id, unit_key, unit_row

        plan = self.plan('a' * 40)
        targets = {n: dict(key=n) for n in ('A', 'B', 'C')}
        units = {}
        previous = []
        for name in targets:
            inputs = {name: targets[name]['key']}
            key = unit_key(plan['mathlib'], inputs, name)
            units[key] = dict(unit_row(key, inputs), context=name, deps=previous)
            previous = [key]
        a, b, c = units
        plan.update(targets=targets, shards=units, compiler_dag=dict(coherent=True, units=units))

        def checkpoint(key, selected, payload):
            path = self.root / 'unit.tar.gz'
            path.write_bytes(payload)
            row = dict(unit_row(key, units[key]['members']), bytes=len(payload),
                       sha256=hashlib.sha256(payload).hexdigest(), cache_id=receipt_cache_id(key, units[key], selected))
            return self.remote.save(plan, key, path, row)

        catalog = {key: dict(inputs={n: targets[n]['key'] for n in unit['members']},
                             deps=unit['deps'], context=unit['context']) for key, unit in units.items()}
        self.remote.save_compiler_catalog(plan['version'], dict(format='compiler-checkpoints-v3',
                                                           mathlib=plan['mathlib'], units=catalog))
        first = {a: checkpoint(a, {}, b'first A')}
        first[b] = checkpoint(b, first, b'B from first A')
        first[c] = checkpoint(c, first, b'C from first B')
        self.assertEqual(checked_receipts(plan, self.remote.compiler_receipts(plan)), first)
        old = first[a]
        del self.checkpoints['unit', old['cache_id'], old['sha256'], old['bytes']]
        self.assertEqual(self.remote.compiler_receipts(plan), {})

        selected = {a: checkpoint(a, {}, b'second A')}
        self.assertEqual(self.remote.compiler_receipts(plan), selected)
        with self.assertRaisesRegex(ValueError, 'selected prerequisites'):
            checked_receipts(plan, {**first, **selected})
        selected[b] = checkpoint(b, selected, b'B from first A')
        self.assertEqual(self.remote.compiler_receipts(plan), selected)
        selected[c] = checkpoint(c, selected, b'C from second run')
        self.assertEqual(checked_receipts(plan, self.remote.compiler_receipts(plan)), selected)
        output = self.root / 'consumer'
        self.remote.download(selected[c], output)
        self.assertEqual(output.read_bytes(), b'C from second run')

        later = dict(plan, version=transport.PREFIX + 'b'*40, targets={'B': targets['B']})
        survivors = self.remote.compiler_seeds(later)
        self.assertEqual(set(survivors['targets']), {'B'})
        self.assertEqual(survivors['shards'][b], selected[b])
        self.remote.download(survivors['shards'][b], output)
        self.assertEqual(output.read_bytes(), b'B from first A')

        # A newer interrupted plan regrouped A and B while keeping their inputs.
        inputs = {n: targets[n]['key'] for n in ('A', 'B')}
        newer = unit_key(plan['mathlib'], inputs, 'regrouped')
        unit = dict(unit_row(newer, inputs), context='regrouped', deps=[])
        units[newer] = unit
        self.remote.save_compiler_catalog(plan['version'], dict(format='compiler-checkpoints-v3',
            mathlib=plan['mathlib'], units={newer: dict(inputs=inputs, context=unit['context'], deps=[])}))
        fresh = checkpoint(newer, {}, b'A and B from regrouped plan')
        survivors = self.remote.compiler_seeds(later)
        self.assertEqual(survivors['shards'], {newer: fresh})


    def test_compiler_bridge_distinguishes_eviction_from_service_failure(self):
        remote = transport.Remote(self.root)
        args = ['unit', 'a'*64, 'b'*64, '123', self.root/'unit.gz']
        with patch.object(transport.subprocess, 'run', return_value=subprocess.CompletedProcess([], 4)) as run:
            self.assertFalse(remote.compiler_cache('get', *args))
            self.assertEqual(run.call_args.args[0][2:], ['compiler-cache-get', *args])
            with self.assertRaises(subprocess.CalledProcessError):
                remote.compiler_cache('put', *args)
        with patch.object(transport.subprocess, 'run', return_value=subprocess.CompletedProcess([], 1)):
            with self.assertRaises(subprocess.CalledProcessError):
                remote.compiler_cache('get', *args)

    def test_optional_unit_lookup_is_bounded_and_backs_off_after_service_failure(self):
        remote = transport.Remote(self.root)
        key = 'a' * 64
        addresses = [None, dict(sha256='b' * 64, bytes=42), 'timeout']
        def run(cmd, **kwargs):
            self.assertEqual(cmd[2:5], ['compiler-cache-lookup', 'unit', key])
            self.assertLessEqual(kwargs['timeout'], 8)
            address = addresses.pop(0)
            if address == 'timeout':
                raise subprocess.TimeoutExpired(cmd, 8)
            if address:
                cmd[-1].write_text(json.dumps(address))
            return subprocess.CompletedProcess(cmd, 0 if address else 4)

        with patch.object(transport.subprocess, 'run', side_effect=run) as probe:
            self.assertIsNone(remote.lookup_compiler_unit(key))
            self.assertEqual(remote.lookup_compiler_unit(key), dict(version=transport.ACTIONS_CACHE,
                                                                   sha256='b' * 64, bytes=42))
            self.assertIsNone(remote.lookup_compiler_unit(key))
            self.assertIsNone(remote.lookup_compiler_unit(key))
            self.assertEqual(probe.call_count, 3)

    def test_stalled_compiler_get_retries_with_clean_files_and_remaining_deadline(self):
        remote = transport.Remote(self.root)
        target = self.root / 'compiler.tar.gz'
        target.write_bytes(b'previous')
        content = b'verified unit'
        row = dict(bytes=len(content), sha256=hashlib.sha256(content).hexdigest())
        previous = []

        def download(cmd, *, cwd, timeout, env):
            output, scratch = Path(cmd[-1]), Path(env['RUNNER_TEMP'])
            self.assertEqual((scratch/'lean-actions-sdk').resolve(), (self.root/'lean-actions-sdk').resolve())
            if not previous:
                output.write_bytes(b'partial')
                (scratch/'partial.tar').write_bytes(b'partial')
                previous.extend([output, scratch])
                self.assertEqual(timeout, 100)
                raise subprocess.TimeoutExpired(cmd, timeout)
            self.assertTrue(all(not path.exists() for path in previous))
            self.assertEqual(target.read_bytes(), b'previous')
            self.assertEqual(timeout, 20)
            output.write_bytes(content)
            return subprocess.CompletedProcess(cmd, 0)

        with patch.dict(transport.os.environ, RUNNER_TEMP=str(self.root)), \
                patch.object(transport.subprocess, 'run', side_effect=download) as run, \
                patch.object(transport.host, 'remaining', side_effect=[100, 20, 20, 10, 10, 10]):
            remote.get_compiler_cache('unit', 'a'*64, row, target)
        self.assertEqual(run.call_count, 2)
        self.assertEqual(target.read_bytes(), content)
        self.assertEqual(set(p.name for p in self.root.iterdir() if p.name.startswith('tmp')), set())

    def test_compiler_get_timeout_miss_and_corruption_have_distinct_outcomes(self):
        target = self.root / 'compiler.tar.gz'
        target.write_bytes(b'previous')
        row = dict(bytes=4, sha256=hashlib.sha256(b'good').hexdigest())
        def bad_bytes(_op, _kind, _key, _sha, _size, output):
            output.write_bytes(b'evil')
            return True
        cases = [(False, transport.CompilerCacheMiss, 1),
                 (bad_bytes, ValueError, 1),
                 (subprocess.CalledProcessError(1, 'node'), subprocess.CalledProcessError, 1),
                 (subprocess.TimeoutExpired('node', 2), subprocess.TimeoutExpired, 2)]
        remote = transport.Remote(self.root)
        for answer, error, calls in cases:
            with self.subTest(error=error), patch.object(remote, 'compiler_cache') as request:
                if answer is False:
                    request.return_value = False
                else:
                    request.side_effect = answer
                with self.assertRaises(error):
                    remote.get_compiler_cache('unit', 'a'*64, row, target)
                self.assertEqual(request.call_count, calls)
                self.assertEqual(target.read_bytes(), b'previous')
        with patch.object(remote, 'compiler_cache', side_effect=subprocess.TimeoutExpired('node', 2)) as request, \
                patch.object(transport.host, 'remaining', side_effect=TimeoutError('deadline exhausted')), \
                self.assertRaisesRegex(TimeoutError, 'deadline exhausted'):
            remote.get_compiler_cache('unit', 'a'*64, row, target)
        request.assert_called_once()

    def test_compiler_write_and_inventory_timeouts_are_not_replayed(self):
        remote = transport.Remote(self.root)
        for operation, args in [('put', ('unit', 'a'*64, 'b'*64, '747387', self.root/'unit.gz')),
                                ('list', ('catalog', self.root/'entries.json'))]:
            with self.subTest(operation=operation), patch.object(transport.subprocess, 'run',
                    side_effect=subprocess.TimeoutExpired('node', 2)) as run, self.assertRaises(subprocess.TimeoutExpired):
                remote.compiler_cache(operation, *args)
            run.assert_called_once()

    def test_compiler_inventory_can_wait_for_rate_limit_reset_within_the_operation_deadline(self):
        remote = transport.Remote(self.root)
        with patch.object(transport.host, 'remaining', return_value=720), \
                patch.object(transport.subprocess, 'run', return_value=subprocess.CompletedProcess([], 0)) as run:
            self.assertTrue(remote.compiler_cache('list', 'catalog', self.root/'entries.json'))
            self.assertEqual(run.call_args.kwargs['timeout'], 720)
            for operation in ('get', 'put'):
                self.assertTrue(remote.compiler_cache(operation, 'unit', 'a'*64, 'b'*64, '524288', self.root/'unit.gz'))
                self.assertEqual(run.call_args.kwargs['timeout'], 121)
            with patch.object(transport.host, 'remaining', return_value=30):
                remote.compiler_cache('get', 'unit', 'a'*64, 'b'*64, '524288', self.root/'unit.gz')
                self.assertEqual(run.call_args.kwargs['timeout'], 30)

    def test_catalog_retries_compiler_metadata_before_staging(self):
        tag = self.remote.version('a' * 40)
        self.remote.catalog(tag, create=True)
        failure = transport.host.GitHubCommandError(1, ['GitHub', 'GET'], stderr='HTTP 502: Server Error')
        with patch.object(self.service, 'api', side_effect=[failure, self.service.releases[tag]]) as api, \
                patch.object(transport.time, 'sleep') as wait:
            self.assertEqual(self.remote.catalog(tag, refresh=True)[0], self.service.releases[tag]['id'])
        self.assertEqual([call.args[0] for call in api.call_args_list], ['releases/tags/' + tag] * 2)
        wait.assert_called_once_with(1)

    def test_unpublished_tag_preserves_the_create_error_after_readback(self):
        tag = self.remote.version('a' * 40)
        missing = transport.host.GitHubCommandError(1, ['GitHub', 'GET'], stderr='HTTP 404: missing')
        denied = transport.host.GitHubCommandError(1, ['GitHub', 'POST'], stderr='HTTP 403: cannot create release')
        with patch.object(self.service, 'api', side_effect=[missing, denied, missing]) as api, \
                self.assertRaises(transport.host.GitHubCommandError) as raised:
            self.remote.catalog(tag, create=True)
        self.assertIs(raised.exception, denied)
        self.assertEqual([c.kwargs['method'] for c in api.call_args_list], ['GET', 'POST', 'GET'])

    def test_historical_release_catalog_and_overflow_are_readable(self):
        from lean_module_dag import unit_key, unit_row
        plan = self.plan('a' * 40)
        inputs = {'Small': 'compiler1'}
        key = unit_key(plan['mathlib'], inputs)
        row = dict(unit_row(key, inputs), part=transport.UNIT_PART_START)
        plan.update(shards={key: row}, targets={'Small': {'key': 'compiler1'}})
        catalog = transport.json_body(dict(mathlib=plan['mathlib'], units={key: inputs}))
        sha = hashlib.sha256(catalog).hexdigest()
        part = f'{plan["version"]}-part-{row["part"] + 1}'
        for tag, name, data in ((plan['version'], 'compiler-units-' + sha + '.json', catalog),
                                (part, row['asset'], b'historical unit')):
            self.remote.catalog(tag, create=True)
            asset = dict(name=name, state='uploaded', digest='sha256:' + hashlib.sha256(data).hexdigest(),
                         size=len(data))
            self.service.releases[tag]['assets'].append(asset)
            self.service.files[tag, name] = data
        self.remote.inventory.clear()
        self.assertEqual(self.remote.compiler_receipts(dict(plan, compiler_dag={'units':{key:row}}))[key]['version'], part)
        recovered = self.remote.compiler_seeds(dict(plan, version=transport.PREFIX + 'b'*40))
        self.assertEqual(set(recovered['targets']), {'Small'})
        output = self.root / 'copy.gz'
        self.remote.download(recovered['shards'][key], output)
        self.assertEqual(output.read_bytes(), b'historical unit')

    def test_typed_compiler_preserves_promotion_evidence_for_its_legacy_report_source(self):
        first = self.plan('a' * 40)
        old = dict(first, shards={'Small': self.save(first, b'mixed')})
        self.remote.publish(old)
        self.assertNotIn((old['version'], transport.PROMOTED), self.service.files)
        second = self.plan('b' * 40, fingerprint='e')
        index = dict(second, kind='compiler', combined_report_version=old['version'],
                     shards={'Small': self.save(second, b'compiler')})
        self.remote.publish(index)
        self.assertEqual(self.remote.current(), second['source'])
        self.assertEqual(self.remote.published(old['version']), old)

    def test_verified_candidates_are_accepted_independently_of_publication_order(self):
        older = self.plan('a' * 40)
        old = dict(older, shards={'Small': self.save(older, b'old')})
        self.remote.stage_index(old)
        self.assertEqual(self.remote.staged_index(old['version']), old)
        self.assertNotIn((old['version'], transport.INDEX), self.service.files)
        with self.assertRaisesRegex(ValueError, 'verified index digest'):
            self.remote.promote(old['version'])
        newer = self.plan('b' * 40, fingerprint='e')
        current = dict(newer, shards={'Small': self.save(newer, b'new')})
        self.remote.publish(current)
        self.assertIsNone(self.remote.published(old['version']))
        self.remote.publish(old)
        self.assertEqual(self.remote.published(old['version']), old)
        self.assertEqual(self.remote.latest(), current)
        self.assertIsNone(self.service.ref)

    def test_draft_and_prerelease_do_not_shadow_the_latest_verified_compiler(self):
        old = self.plan('a' * 40)
        self.remote.publish(dict(old, shards={'Small': self.save(old, b'old')}))
        new = self.plan('b' * 40, fingerprint='e')
        new_shard = self.save(new, b'new')
        self.remote.publish(dict(new, shards={'Small': new_shard}))
        release = self.service.releases[new['version']]
        for state in ('draft', 'prerelease'):
            with self.subTest(state=state), patch.dict(release, {state: True}):
                self.assertEqual(self.remote.latest()['source'], old['source'])
                self.assertIsNone(self.remote.published(new['version']))
                with self.assertRaisesRegex(ValueError, 'unexpected module Release'):
                    self.remote.save_publication_layout(new['version'], {})
                if state == 'prerelease':
                    self.ci.clear()
                    archive = self.root / 'historical-shard'
                    self.remote.download(new_shard, archive)
                    self.assertEqual(gzip.decompress(archive.read_bytes()), b'new')

    def test_independent_report_release_and_promotion(self):
        report = transport.Remote(self.root, kind='report')
        report.http = self.service
        report.publication_sources = lambda: sorted((row[1] for tag in self.service.releases
                                                    if (row := transport.TAG.fullmatch(tag)) and row[2]), reverse=True)
        report.marker_source = lambda: None
        report.actions = self.remote.actions
        original_api = report.api
        def api(path, *args, **kwargs):
            if path.startswith('compare/'):
                base, head = path.split('/')[1].partition('?')[0].split('...')
                return {'merge_base_commit': {'sha': min(base, head)}, 'status': 'ahead' if base < head else 'behind'}
            return original_api(path, *args, **kwargs)
        report.api = api
        a = 'a' * 40
        b = 'b' * 40
        def index(source):
            return dict(schema='lean-module-shards-v1', kind='report', source=source, mathlib='abc',
                        version=report.version(source), compiler_version=self.remote.version(source),
                        targets={}, shards={})
        first = index(a)
        self.assertIsNone(report.published(first['version']))
        self.assertFalse(self.remote.accepts_tag(first['version']))
        self.assertFalse(report.accepts_tag(first['compiler_version']))
        def verify(index):
            return patch.dict(transport.os.environ, {'LEAN_REPORT_VERIFIED_INDEX_SHA256':
                                                     hashlib.sha256(transport.json_body(index)).hexdigest()})
        with verify(first):
            report.publish(first)
        self.assertEqual(report.published(first['version']), first)
        second = index(b)
        output = self.root / 'stage-output'
        checksum = hashlib.sha256(transport.json_body(second)).hexdigest()
        config = {'TRURETURING_REPORT_READBACK_ROOT': str(self.root), 'GITHUB_OUTPUT': str(output)}
        def readback(command, **options):
            self.assertEqual(command[:-1], ['mise', '-C', str(self.root), 'exec', 'http:chrono-host-release',
                             '--', 'chrono-host-release', 'verify-release-readback', transport.CANDIDATE, checksum])
            self.assertEqual(json.loads(options['input'])['name'], transport.CANDIDATE)
            self.assertEqual(Path(command[-1]).read_bytes(), transport.json_body(second))
            return subprocess.CompletedProcess(command, 0, (checksum + '\n').encode())
        with patch.dict(transport.os.environ, config), patch.object(subprocess, 'run', side_effect=readback) as reader:
            report.stage_index(second)
            report.stage_index(second)
            self.assertEqual(reader.call_count, 2)
            self.assertEqual(output.read_text().splitlines(), ['report_sha256=' + checksum] * 2)
            output.unlink()
            reader.side_effect = None
            reader.return_value = subprocess.CompletedProcess([], 0, b'wrong\n')
            with self.assertRaisesRegex(ValueError, 'unexpected report index digest'):
                report.stage_index(second)
            self.assertFalse(output.exists())
        self.assertEqual(report.staged_index(second['version']), second)
        self.assertIsNone(report.published(second['version']))
        self.assertIn((second['version'], transport.CANDIDATE), self.service.files)
        self.assertNotIn((second['version'], transport.INDEX), self.service.files)
        self.assertEqual(report.latest(), first)
        def break_metadata(index, **kwargs):
            if index['source'] == b:
                raise OSError('final release metadata failed')
        with self.assertRaisesRegex(ValueError, 'verified index digest'):
            report.promote(second['version'])
        def wrong_tag(path, *args, **kwargs):
            if path == 'git/ref/tags/' + second['version']:
                return {'object': {'type': 'commit', 'sha': a}}
            return api(path, *args, **kwargs)
        with verify(second), patch.object(report, 'api', side_effect=wrong_tag):
            with self.assertRaisesRegex(ValueError, 'tag differs'):
                report.promote(second['version'])
        self.assertNotIn((second['version'], transport.INDEX), self.service.files)
        with verify(second), patch.object(report, 'clear_indexed_labels', side_effect=break_metadata):
            with self.assertRaisesRegex(OSError, 'metadata failed'):
                report.promote(second['version'])
        self.assertIsNone(report.published(second['version']))
        self.assertEqual(report.latest(), first)
        self.assertNotIn((second['version'], transport.INDEX), self.service.files)
        with verify(second):
            report.promote(second['version'])
        self.assertEqual(report.published(first['version']), first)
        self.assertEqual(report.published(second['version']), second)
        with verify(first):
            report.promote(first['version'])
        self.assertEqual(report.latest(), second)
        self.assertIsNone(self.service.ref)
        older = index('0' * 40)
        with verify(older):
            report.publish(older)
        self.assertEqual(report.published(older['version']), older)
        self.assertEqual(report.latest(), second)
        self.assertNotIn((second['version'], transport.PROMOTED), self.service.files)
        legacy = index('1' * 40)
        old_path = self.root / transport.INDEX
        old_data = transport.json_body(legacy)
        old_path.write_bytes(old_data)
        report.stage(legacy['version'], transport.INDEX, old_path, hashlib.sha256(old_data).hexdigest())
        old_asset, = self.service.releases[legacy['version']]['assets']
        old_asset['label'] = ''
        self.assertIsNone(report.published(legacy['version']))
        with verify(legacy):
            report.promote(legacy['version'])
        self.assertEqual(report.published(legacy['version']), legacy)
        self.assertEqual(old_asset['label'], transport.VERIFIED_REPORT_INDEX)

    def marker(self, version, filename, contents):
        path = self.root / filename
        data = transport.json_body(contents)
        path.write_bytes(data)
        self.remote.stage(version, filename, path, hashlib.sha256(data).hexdigest())
        return next(a for a in self.service.releases[version]['assets'] if a['name'] == filename)

    def test_two_versions_stable_key_fallback_and_interrupted_sibling(self):
        plan = self.plan('a'*40)
        self.assertIsNone(self.remote.latest())
        old = self.save(plan, b'old')
        self.assertIsNone(self.remote.latest())
        self.assertEqual(self.remote.partials(plan), {'Small':old})
        self.assertEqual(self.save(plan, b'old'), old)
        self.assertEqual(self.service.uploads, 1)
        first = {**plan, 'shards': {'Small': old}}
        self.remote.publish(first)
        self.assertEqual(self.remote.latest(), first)
        next_plan = self.plan('b'*40, fingerprint='d')
        new = self.save(next_plan, b'updated')
        self.assertNotEqual(old['version'], new['version'])
        restored = self.root / 'restored'
        self.remote.download(old, restored)
        self.assertEqual(gzip.decompress(restored.read_bytes()), b'old')
        self.remote.download(new, restored)
        self.assertEqual(gzip.decompress(restored.read_bytes()), b'updated')
        self.assertEqual(self.remote.latest(), first)
        next_index = {**next_plan, 'shards':{'Small':new}}
        self.remote.publish(next_index)
        self.assertEqual(self.remote.latest(), next_index)
        self.assertEqual(self.remote.latest(first['version']), first)

    def test_overflow_and_cross_run_split_checkpoints(self):
        plan = self.plan('a'*40)
        with patch.object(transport, 'CAPACITY', 1):
            self.remote.save_split(plan, 'Small', {'Small':['Small']})
            shard = self.save(plan, b'payload')
            self.assertEqual(shard['version'], plan['version']+'-part-2')
            later = self.plan('d'*40)
            self.assertEqual(self.remote.splits(later), {'Small':{'Small':['Small']}})
            self.service.reads.clear()
            self.assertEqual(self.remote.partials(later), {'Small':shard})
            self.assertEqual(self.service.reads, [(shard['asset'], 0, 75)])
            self.assertEqual(self.remote.partials(self.plan('e'*40, fingerprint='f')), {})
            index = {**later, 'shards':{'Small':shard}}
            self.remote.publish(index)
            self.assertEqual(self.remote.latest(), index)
            self.assertNotIn((shard['version'], 'index.json'), self.service.files)

    def test_measured_marker_follows_its_owner_when_cold_boundaries_move(self):
        members = [f'D5.A.X{i:03}' for i in range(250)]
        inputs = {n: {'key': n, 'deps': [], 'report_inputs': []} for n in [*members, 'D5.B']}
        fp = cache.shard_fingerprint('abcd', inputs, members)
        layout = {n: [n] for n in members}
        legacy = self.plan('a' * 40)['version']
        self.marker(legacy, 'split-' + fp + '.json', {'group': 'D5', 'fingerprint': fp, 'layout': layout})
        def plan():
            return cache.make_plan('b' * 40, 'abcd', inputs, None, self.remote,
                                   cache.DEFAULT_CAPACITY, 2, mathlib_version='v1')
        initial = plan()
        self.assertEqual(initial['shards']['D5.A']['members'], members)
        self.remote.save_split(initial, 'D5.A', layout)
        self.assertEqual(set(plan()['shards']), {'D5', *members})

        qualified = transport.split_filename('D5.A', fp)
        for field, value in [('group', 'D5'), ('fingerprint', '0' * 64), ('layout', {'D5.A': members[:-1]})]:
            with self.subTest(field=field):
                bad = {'group': 'D5.A', 'fingerprint': fp, 'layout': layout, field: value}
                version = self.plan('c' * 40)['version']
                self.service.releases.pop(version, None)
                self.remote.inventory.clear()
                self.marker(version, qualified, bad)
                with self.assertRaisesRegex(ValueError, 'split (members|group) differ'):
                    self.remote.splits(dict(initial, version=version))

    def test_cold_child_inherits_only_a_confirmed_published_base_shard(self):
        self.remote.tags = lambda current, base: [current]
        def plan(source, inputs, base=None):
            return cache.make_plan(source * 40, 'abcd', inputs, base, self.remote,
                                   cache.DEFAULT_CAPACITY, 2, mathlib_version='v1')
        stable = {'D5.Stable': {'key': 'stable', 'deps': [], 'report_inputs': []}}
        first = plan('a', stable)
        self.save(first, b'stable')
        base = cache.finish(first, self.remote)
        extra = {f'D5.New.X{i:03}': {'key': str(i), 'deps': [], 'report_inputs': []} for i in range(251)}
        inputs = stable | extra
        next_plan = plan('b', inputs, base)
        self.assertEqual(next_plan['inherited'], base['shards'])
        self.assertNotIn('D5', [n for lane in next_plan['lanes'] for n in lane])
        self.service.releases[base['version']]['assets'].remove(next(
            row for row in self.service.releases[base['version']]['assets'] if row['name'] == base['shards']['D5']['asset']))
        self.remote.inventory.clear()
        missing = plan('b', inputs, base)
        self.assertEqual(missing['inherited'], {})
        self.assertIn('D5', [n for lane in missing['lanes'] for n in lane])

    def test_same_source_resumes_immutable_groups_after_the_base_advances(self):
        self.remote.tags = lambda current, base: [current]
        source = 'c' * 40
        inputs = {n: {'key': n, 'deps': [], 'report_inputs': []} for n in
                  [*(f'D5.A.{branch}.X{i:03}' for branch in ('Left', 'Right') for i in range(125)), 'D5.B']}
        def plan(revision, inputs, base, *, capacity=cache.DEFAULT_CAPACITY, prepare=False):
            return cache.make_plan(revision, 'abcd', inputs, base, self.remote, capacity, 2,
                                   mathlib_version='v1', prepare_release=prepare)
        def save(plan, name):
            return self.save(dict(plan, shards={name: plan['shards'][name]}), name.encode())
        # The original published base covers only a different report.
        old = plan('a' * 40, {'Old': {'key': 'old', 'deps': []}}, None)
        save(old, 'Old')
        base = cache.finish(old, self.remote)
        dry = plan(source, inputs, base)
        self.assertNotIn(dry['version'], self.service.releases)
        first = plan(source, inputs, base, prepare=True)
        self.assertEqual(first, dry)
        self.assertEqual(set(first['shards']), {'D5', 'D5.A'})
        self.assertEqual(first['shards']['D5']['members'], ['D5.B'])
        completed = save(first, 'D5')
        # The next published ancestor covers 250 reports with different shard boundaries.
        warm = {n: row for n, row in inputs.items() if n != 'D5.B'}
        newer = plan('b' * 40, warm, base, capacity=125 * cache.DEFAULT_MODULE_BYTES)
        self.assertNotEqual(newer['shards'].keys(), first['shards'].keys())
        for name in newer['shards']:
            save(newer, name)
        advanced = cache.finish(newer, self.remote)
        retry = plan(source, inputs, advanced, prepare=True)
        self.assertEqual(retry['shards'], first['shards'])
        self.assertEqual(retry['inherited'], {'D5': completed})
        self.assertEqual(retry['lanes'], [['D5.A']])
        self.assertEqual(retry['base_version'], base['version'])
        save(retry, 'D5.A')
        index = cache.finish(retry, self.remote)
        self.assertEqual(cache.finish(first, self.remote), index)
        self.assertEqual(self.remote.latest(), index)
        self.assertEqual(index['shards']['D5'], completed)

    def test_identical_planners_share_the_first_layout_and_workers_can_split_it(self):
        source = 'a' * 40
        inputs = {n: {'key': n, 'deps': []} for n in ('D5.A', 'D5.B')}
        start = Barrier(2)
        def prepare(_):
            remote = transport.Remote(self.root)
            remote.http = self.service
            remote.tags = lambda current, base: [current]
            save = remote.save_publication_layout
            def together(version, coordinates):
                start.wait(timeout=5)
                save(version, coordinates)
            remote.save_publication_layout = together
            return cache.make_plan(source, 'abcd', inputs, None, remote, cache.DEFAULT_CAPACITY,
                                   2, mathlib_version='v1', prepare_release=True)
        with ThreadPoolExecutor(max_workers=2) as pool:
            first, second = pool.map(prepare, range(2))
        self.assertEqual(first, second)
        self.assertEqual(self.service.uploads, 1)
        coordinates = self.service.files[first['version'], transport.LAYOUT]
        self.remote.save_split(first, 'D5', {n: [n] for n in inputs})
        retry = cache.make_plan(source, 'abcd', inputs, None, self.remote, cache.DEFAULT_CAPACITY,
                                2, mathlib_version='v1', prepare_release=True)
        self.assertEqual(set(retry['shards']), set(inputs))
        self.assertEqual(self.service.files[first['version'], transport.LAYOUT], coordinates)
        self.assertEqual(self.service.uploads, 2)

    def test_planner_replaces_an_interrupted_layout_reservation(self):
        source = 'a' * 40
        version = transport.PREFIX + source
        self.remote.catalog(version, create=True)
        starter = {'id': 100, 'name': transport.LAYOUT, 'state': 'starter', 'size': 0}
        self.service.releases[version]['assets'].append(starter)
        inputs = {'D5.X': {'key': 'x', 'deps': []}}
        result = cache.make_plan(source, 'abcd', inputs, None, self.remote, cache.DEFAULT_CAPACITY,
                                 2, mathlib_version='v1', prepare_release=True)
        self.assertEqual(result['lanes'], [['D5']])
        assets = self.service.releases[version]['assets']
        self.assertEqual([(a['name'], a['state']) for a in assets], [(transport.LAYOUT, 'uploaded')])
        self.assertIsNone(self.remote.publication_layout(version)['base_version'])

    def test_retry_restores_300_reports_from_the_original_base_or_keeps_an_empty_base(self):
        def plan(source, inputs, base=None, prepare=False):
            return cache.make_plan(source * 40, 'abcd', inputs, base, self.remote, cache.DEFAULT_CAPACITY,
                                   2, mathlib_version='v1', prepare_release=prepare)
        names = [f'D5.X{i:03}' for i in range(300)]
        warm = {n: {'key': n, 'deps': [], 'report_inputs': []} for n in names}
        inputs = warm | {'D5.New': {'key': 'new', 'deps': [], 'report_inputs': []}}
        no_base = plan('e', inputs, prepare=True)
        # The first published base stores the 300 reports together.
        with patch.object(cache, 'MAX_COLD_REPORTS_PER_SHARD', 300):
            before = plan('a', warm)
        self.save(before, b'warm')
        base = cache.finish(before, self.remote)
        original = plan('c', inputs, base, prepare=True)
        self.assertEqual(set(original['shards']), {'D5'})
        different = {'D5.Else': {'key': 'other', 'deps': [], 'report_inputs': []}}
        other = plan('b', different, base)
        self.save(other, b'different')
        newer = cache.finish(other, self.remote)
        retry = plan('c', inputs, newer, prepare=True)
        self.assertEqual((retry['shards'], retry['base_version']), (original['shards'], base['version']))
        modules = {n: cache.inventory.Module('trureturing', Path(*n.split('.')).with_suffix('.lean'), Path('.'))
                   for n in inputs}
        with tempfile.TemporaryDirectory() as dest, patch.object(cache, 'restore_shard',
                side_effect=lambda archive, row, members, *args, **kw: set(members)):
            self.assertEqual(cache.restore_artifacts(self.root, modules, inputs, self.remote.latest(retry['base_version']),
                                                     set(inputs), self.remote, Path(dest), 'compiler'), set(warm))
        empty_retry = plan('e', inputs, newer, prepare=True)
        self.assertEqual(empty_retry['shards'], no_base['shards'])
        self.assertIsNone(empty_retry['base_version'])

    def test_retries_the_staged_index_after_interrupted_promotion_and_a_new_base(self):
        self.remote.tags = lambda current, base: [current]
        def plan(source, inputs, base=None, prepare=False):
            return cache.make_plan(source * 40, 'abcd', inputs, base, self.remote, cache.DEFAULT_CAPACITY,
                                   2, mathlib_version='v1', prepare_release=prepare)
        def save(plan, name):
            return self.save(dict(plan, shards={name: plan['shards'][name]}), name.encode())
        old_inputs = {'D5.X': {'key': 'x', 'deps': []}}
        old = plan('a', old_inputs)
        save(old, 'D5')
        base = cache.finish(old, self.remote)
        inputs = old_inputs | {'Other.Y': {'key': 'y', 'deps': []}}
        # This source predates publication-layout.json. Its staged index is sufficient to resume.
        first = plan('c', inputs, base)
        self.assertEqual(first['inherited'], base['shards'])
        save(first, 'D5')  # An earlier source-local upload has the same payload.
        save(first, 'Other')
        with patch.object(self.remote, 'present', side_effect=InterruptedError('promotion')):
            with self.assertRaisesRegex(InterruptedError, 'promotion'):
                cache.finish(first, self.remote)
        index_bytes = self.service.files[first['version'], transport.CANDIDATE]
        self.assertEqual(self.remote.current(), base['source'])
        newer = plan('b', {'D5.Z': {'key': 'z', 'deps': []}}, base)
        save(newer, 'D5')
        advanced = cache.finish(newer, self.remote)
        self.assertEqual(self.remote.current(), advanced['source'])
        retry = plan('c', inputs, advanced, True)
        self.assertEqual(retry['lanes'], [])
        result = cache.finish(retry, self.remote)
        self.assertEqual(self.remote.current(), first['source'])
        self.assertEqual(transport.json_body(result), index_bytes)
        self.assertEqual(result['shards']['D5'], base['shards']['D5'])

    def test_older_finish_resumes_the_index_staged_by_a_later_plan(self):
        self.remote.tags = lambda current, base: [current]
        def plan(source, inputs, base=None):
            return cache.make_plan(source * 40, 'abcd', inputs, base, self.remote,
                                   cache.DEFAULT_CAPACITY, 2, mathlib_version='v1')
        def save(plan, name):
            return self.save(dict(plan, shards={name: plan['shards'][name]}), name.encode())
        stable = {'D5.X': {'key': 'x', 'deps': []}}
        inputs = stable | {'Other.Y': {'key': 'y', 'deps': []}}
        early = plan('c', inputs)
        save(early, 'D5')
        save(early, 'Other')
        older_base = plan('a', stable)
        save(older_base, 'D5')
        base = cache.finish(older_base, self.remote)
        later = plan('c', inputs, base)
        self.assertEqual(later['inherited']['D5']['version'], base['version'])
        with patch.object(self.remote, 'present', side_effect=InterruptedError('promotion')):
            with self.assertRaisesRegex(InterruptedError, 'promotion'):
                cache.finish(later, self.remote)
        stored = self.service.files[later['version'], transport.CANDIDATE]
        staged = json.loads(stored)
        for changed in (dict(staged, source='d' * 40),
                        dict(staged, targets={**staged['targets'], 'D5.X': dict(staged['targets']['D5.X'], key='other')}),
                        dict(staged, shards={})):
            with patch.object(self.remote, 'staged_index', return_value=changed):
                with self.assertRaisesRegex(ValueError, 'staged module'):
                    cache.finish(early, self.remote)
        self.assertEqual(self.remote.current(), older_base['source'])
        result = cache.finish(early, self.remote)
        self.assertEqual(transport.json_body(result), stored)
        self.assertEqual(self.remote.latest(), result)
        self.assertEqual(self.remote.current(), early['source'])

    def test_retry_keeps_the_original_address_of_an_unpublished_sibling_shard(self):
        inputs = {'D5.X': {'key': 'x', 'deps': []}}
        def plan(source, base=None, prepare=False):
            return cache.make_plan(source * 40, 'abcd', inputs, base, self.remote, cache.DEFAULT_CAPACITY,
                                   2, mathlib_version='v1', prepare_release=prepare)
        sibling = plan('a')
        adopted = self.save(sibling, b'first sibling')
        original = plan('c', prepare=True)
        self.assertEqual(original['lanes'], [])
        self.assertEqual(original['inherited'], {'D5': adopted})
        newer = plan('b')
        newer_row = self.save(newer, b'newer sibling')
        advanced = {**newer, 'shards': {'D5': newer_row}}
        self.remote.publish(advanced)
        retry = plan('c', advanced, prepare=True)
        self.assertEqual(retry['inherited'], original['inherited'])
        self.assertEqual(cache.finish(retry, self.remote)['shards'], {'D5': adopted})

    def test_planner_owns_primary_and_parallel_workers_own_sparse_overflow(self):
        version = transport.PREFIX + 'a' * 40
        payload = self.root / 'payload'
        payload.write_bytes(b'payload')
        digest = hashlib.sha256(payload.read_bytes()).hexdigest()

        def worker(lane):
            remote = transport.Remote(self.root, lane=lane, lanes=4)
            remote.http = self.service
            return remote

        with self.assertRaisesRegex(ValueError, 'planner did not prepare'):
            worker(1).stage(version, 'early', payload, digest)
        self.assertFalse(self.service.creates)
        self.remote.catalog(version, create=True)
        start = Barrier(2)

        def upload_primary(lane):
            start.wait(timeout=5)
            return worker(lane).stage(version, str(lane), payload, digest)[0]

        def overflow(lane):
            remote = worker(lane)
            start.wait(timeout=5)
            return [remote.stage(version, f'{lane}-{n}', payload, digest)[0] for n in range(2)]

        with ThreadPoolExecutor(max_workers=2) as pool:
            self.assertEqual(list(pool.map(upload_primary, (1, 3))), [version, version])
            with patch.object(transport, 'CAPACITY', 1):
                parts = list(pool.map(overflow, (1, 3)))
        self.assertEqual(parts, [[f'{version}-part-{n}' for n in seq] for seq in [(3, 7), (5, 9)]])
        self.assertEqual(self.service.creates, {tag: 1 for tag in [version, *parts[0], *parts[1]]})
        for release in self.service.releases.values():
            self.assertIs(release['prerelease'], False)
            self.assertEqual(release['make_latest'], 'false')
        self.remote.tags = lambda current, base: [current]
        self.assertEqual(set(dict(self.remote.candidates({'version': version}))), set(self.service.creates))

    def test_unfinished_raw_revision_checkpoint_keeps_its_download_address(self):
        old = self.plan('a'*40, name='D5.S0')
        old['mathlib'] = '1'*40
        previous = old['shards']['D5.S0']
        previous['key'] = old['mathlib'] + '-D5.S0'
        previous['asset'] = previous['key'] + '.tar.gz'
        saved = self.save(old, b'compiled', legacy=True)
        new = {**old, 'source': 'b'*40, 'version': transport.PREFIX + 'b'*40,
               'shards': {'D5.S0': dict(previous, key='v4.35.0-D5.S0.tar.gz', asset='v4.35.0-D5.S0.tar.gz')}}
        found = self.remote.partials(new)['D5.S0']
        self.assertEqual(found, saved)
        self.assertEqual(self.service.reads, [])
        self.assertEqual(self.service.uploads, 1)
        output = self.root / 'consumer'
        self.remote.download(found, output)
        self.assertEqual(gzip.decompress(output.read_bytes()), b'compiled')

    def test_completed_legacy_shard_inherits_and_downloads_after_its_label_is_cleared(self):
        plan = self.plan('a'*40)
        row = self.save(plan, b'legacy', legacy=True)
        index = {**plan, 'shards': {'Small': row}}
        self.remote.publish(index)
        for asset in self.service.releases[plan['version']]['assets']:
            asset['label'] = ''
        self.service.reads.clear()
        self.assertEqual(self.remote.confirmed(index['shards']), index['shards'])
        self.assertEqual(self.service.reads, [])
        self.ci.clear()
        self.remote.download(row, self.root/'restored')
        self.assertEqual(gzip.decompress((self.root/'restored').read_bytes()), b'legacy')
        self.remote.publish(index)
        self.assertEqual(self.service.uploads, 3)
        self.assertEqual(self.remote.latest(), index)

    def test_split_migration_binds_the_layout_to_the_complete_index(self):
        from lean_module_cache import shard_fingerprint
        plan = self.plan('a'*40, name='D5')
        members = ['D5.A', 'D5.B']
        plan['targets'] = {n: {'key': n, 'shard': n} for n in members}
        fingerprint = shard_fingerprint(plan['mathlib'], plan['targets'], members)
        plan['shards']['D5'].update(fingerprint=fingerprint, members=members)
        asset = self.marker(plan['version'], 'split-' + fingerprint + '.json', {
            'group': 'D5', 'fingerprint': fingerprint, 'layout': {n: [n] for n in members},
        })
        asset['label'] = fingerprint
        rows = {}
        for n in members:
            expected = self.plan(plan['source'], name=n)
            rows[n] = self.save(expected, n.encode())
        index = {**plan, 'shards': rows}
        self.remote.inventory.clear()
        self.remote.publish(index)
        self.assertEqual(self.service.patches, [asset['id']])
        self.assertEqual(self.remote.splits(plan), {'D5': {n: [n] for n in members}})
        self.remote.publish(index)
        self.assertEqual(self.service.patches, [asset['id']])

    def test_legacy_staged_index_only_becomes_visible_after_matching_verification(self):
        plan = self.plan('a' * 40)
        index = dict(plan, shards={'Small': self.save(plan, b'old')})
        asset = self.marker(plan['version'], transport.INDEX, index)
        asset['label'] = ''
        self.assertIsNone(self.remote.published(plan['version']))
        self.assertEqual(self.remote.staged_index(plan['version']), index)
        self.remote.stage_index(index)
        digest = hashlib.sha256(transport.json_body(index)).hexdigest()
        with patch.dict(transport.os.environ, {'LEAN_COMPILER_VERIFIED_INDEX_SHA256':digest}):
            self.remote.promote(plan['version'])
            self.remote.promote(plan['version'])
        self.assertEqual(self.service.patches, [asset['id']])
        self.assertEqual(self.remote.latest(), index)
        self.assertIsNone(self.service.ref)
        asset['digest'] = 'sha256:' + 'f' * 64
        with self.assertRaisesRegex(ValueError, 'immutable Release asset conflicts'):
            self.remote.publish(index)

    def test_cache_failure_preserves_release_checkpoint_and_index(self):
        plan = self.plan('a'*40)
        self.remote.actions = transport.Remote.actions.__get__(self.remote)
        with patch.dict(transport.os.environ, {'LEAN_MODULE_ACTIONS_CACHE':'1'}), \
                patch.object(transport.subprocess, 'run', side_effect=OSError('cache offline')), \
                patch.object(transport.sys, 'stderr', new_callable=io.StringIO) as warnings:
            row = self.save(plan, b'payload')
            self.assertEqual(self.service.uploads, 1)
            self.assertEqual(self.save(plan, b'payload'), row)
            self.assertEqual(self.service.uploads, 1)
            index = {**plan, 'shards':{'Small':row}}
            self.remote.publish(index)
            self.assertEqual(self.service.uploads, 3)
            self.assertEqual(self.remote.latest(), index)
            self.remote.download(row, self.root/'response')
            self.assertEqual(gzip.decompress((self.root/'response').read_bytes()), b'payload')
            self.assertIn('cache offline', warnings.getvalue())
            self.remote.publish(index)
            self.assertEqual(self.service.uploads, 3)
            with self.assertRaisesRegex(ValueError, 'local shard'):
                self.remote.save(plan, 'Small', self.root/'response', {**row, 'sha256':'0'*64})

    def test_removed_shard_cannot_be_inherited_in_a_new_version(self):
        plan = self.plan('a'*40)
        row = self.save(plan, b'payload')
        self.assertEqual(self.remote.confirmed({'Small': row}), {'Small': row})
        self.service.releases[plan['version']]['assets'].clear()
        fresh = self.plan('b'*40)
        with self.assertRaisesRegex(ValueError, 'unavailable shard'):
            self.remote.publish({**fresh, 'shards': {'Small': row}})
        self.assertIsNone(self.service.ref)

    def test_release_page_requests_for_both_products(self):
        source = 'a' * 40
        for kind, product in [('compiler', 'Lean compilation cache'), ('report', 'Lean module report')]:
            with self.subTest(kind=kind):
                remote = transport.Remote(self.root, kind=kind)
                remote.http = Service()
                tag = remote.version(source)
                part = tag + '-part-2'
                repo = 'https://github.com/' + transport.host.REPO
                latest = repo + '/releases/latest'
                index = dict(kind=kind, version=tag, source=source, targets={}, shards={})
                with patch.object(remote.http, 'api', wraps=remote.http.api) as api:
                    for version, expected_title in [(tag, f'{product} · aaaaaaaa'),
                                                    (part, f'{product} · Part 2 · aaaaaaaa')]:
                        remote.catalog(version, create=True)
                        page = remote.http.releases[version]
                        self.assertEqual(page['name'], expected_title)
                        self.assertEqual(page['body'].count(latest), 1)
                    self.assertIn('Available after index verification', remote.http.releases[tag]['body'])
                    self.assertIn(f'{repo}/releases/tag/{tag})', remote.http.releases[part]['body'])
                    remote.present(index)
                    remote.present(index)
                    self.assertEqual(remote.http.releases[tag]['body'].splitlines()[0].count(latest), 1)

                requests = []
                for call in api.call_args_list:
                    payload = json.loads(call.kwargs['payload'] or '{}')
                    fields = {k: v for k, v in payload.items() if k not in ('name', 'body')}
                    requests.append((call.args[0], call.kwargs['method'], fields))
                common = dict(prerelease=False, target_commitish=source, make_latest='false')
                self.assertEqual(requests, [
                    ('releases/tags/' + tag, 'GET', {}), ('releases', 'POST', dict(common, tag_name=tag)),
                    ('releases/tags/' + part, 'GET', {}), ('releases', 'POST', dict(common, tag_name=part)),
                    ('releases/1', 'PATCH', {}),
                ])
                page = remote.http.releases[tag]
                self.assertEqual(page['name'], f'{product} · aaaaaaaa')
                self.assertNotRegex(page['body'], r'[一-鿿]')
                legacy_title = 'Lean 模块报告' if kind == 'report' else 'Lean 编译缓存'
                legacy_body = (f'[下载完整索引（index.json）]({repo}/releases/download/{tag}/index.json) · '
                               f'[查看源码（aaaaaaaa）]({repo}/tree/{source})\n\n'
                               '覆盖 **0** 个模块，共 **0** 个分片。本版发布 **0** 个，复用历史分片 **0** 个。\n\n'
                               '按模块下载时，在索引中查 `targets[模块].shard`，再用 `shards[分片].version` 和 `.asset` 定位文件。')
                for prefix in ('', f'[下载最新 Truth 与 DAG]({latest}) · '):
                    page.update(name=legacy_title + ' · aaaaaaaa', body=prefix + legacy_body)
                    remote.catalog(tag, refresh=True)
                    remote.present(index)
                    self.assertEqual(remote.http.page_updates, [page['id']])
                page['body'] += ' stale'
                remote.catalog(tag, refresh=True)
                remote.present(index)
                self.assertEqual(remote.http.page_updates, [page['id'], page['id']])
                self.assertEqual(page['name'], f'{product} · aaaaaaaa')

    def test_release_page_links_to_local_overflow_and_inherited_shards(self):
        source = 'a'*40
        tag = transport.PREFIX + source
        old = transport.PREFIX + 'b'*40
        sites = {'A': tag, 'B': tag + '-part-2', 'C': old}
        index = {'version': tag, 'source': source, 'targets': dict.fromkeys(sites),
                 'shards': {n: {'version': v, 'asset': f'v4.35.0-{n}.tar.gz', 'members': [n], 'bytes': 1024**2}
                            for n, v in sites.items()}}
        self.remote.catalog(tag, create=True)
        self.remote.present(index)
        release = self.service.releases[tag]
        self.assertIn('mathlib v4.35.0', release['name'])
        for link in (f'{tag}/index.json', f'{tag}/v4.35.0-A.tar.gz', f'{tag}-part-2/v4.35.0-B.tar.gz',
                     f'/releases/tag/{old}'):
            self.assertIn(link, release['body'])
        self.assertIn('publishes **2** and reuses **1**', release['body'])
        self.remote.present(index)
        self.assertEqual(self.service.page_updates, [release['id']])
        for row in index['shards'].values():
            row['version'] = old
        self.remote.present(index)
        self.assertIn('publishes **0**', release['body'])
        self.assertNotIn('### Downloads for this release', release['body'])

    def test_release_page_names_mathlib_for_legacy_only_index(self):
        plan = self.plan('a'*40)
        self.remote.catalog(plan['version'], create=True)
        revision = 'a'*40
        manifest = {'packages': [{'name': 'mathlib', 'inputRev': 'v4.35.0', 'rev': revision}]}
        (self.root/'lake-manifest.json').write_text(json.dumps(manifest))
        self.remote.present(dict(plan, mathlib=revision, shards={}))
        self.assertIn('mathlib v4.35.0', self.service.releases[plan['version']]['name'])
        self.remote.present(dict(plan, mathlib='d'*40, shards={}))
        self.assertNotIn('v4.35.0', self.service.releases[plan['version']]['name'])

    def test_manifest_readback_failure_blocks_advance(self):
        plan = self.plan('a'*40)
        row = self.save(plan, b'payload')
        index = {**plan, 'shards':{'Small':row}}
        with patch.object(self.service, 'asset', return_value=[b'incorrect']):
            with self.assertRaisesRegex(ValueError, 'readback'):
                self.remote.publish(index)
        self.assertIsNone(self.service.ref)


if __name__ == '__main__':
    unittest.main()
