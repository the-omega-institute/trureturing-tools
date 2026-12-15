"""Namespace layout and transport of scoped Lake compiler artifacts."""

import copy
from dataclasses import replace
import errno
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import zipfile

sys.path.append(str(Path("tools/scripts/worktree").resolve()))

from lean_artifact_inventory import Module, PROJECT_BUILD, compiler_path, plugin_outputs
from lean_module_shards import (ARTIFACT_HASH_READER, CLONE_FALLBACK_ERRORS, DEFAULT_CAPACITY, archive_imports,
                                artifact_hash_reader, compiler_cloner, inspector_publication, lookup_shard, mismatched_imports,
                                open_confined_artifact, pack_shard,
                                plan_shards, report_fact_path, report_paths, restore_shard, stage_artifact)


class NamespaceLayout(unittest.TestCase):
    def test_split_stability_single_oversize_and_explicit_owner(self):
        sizes = {'D5.Foo': 1, 'D5.Foo.Big': 20, 'D5.Foo.Big.Small': 2,
                 'D5.Foobar': 3, 'D5.Else': 1, 'D5.Leaf.Only': 15}
        layout = plan_shards(sizes, 8)
        self.assertEqual(layout, {'D5': ['D5.Else', 'D5.Foobar'], 'D5.Foo': ['D5.Foo'],
                                  'D5.Foo.Big': ['D5.Foo.Big'], 'D5.Foo.Big.Small': ['D5.Foo.Big.Small'],
                                  'D5.Leaf.Only': ['D5.Leaf.Only']})
        owners = {n: shard for shard, names in layout.items() for n in names}
        for name, owner in owners.items():
            self.assertEqual(lookup_shard(name, owners, layout), owner)
        self.assertEqual(plan_shards(dict(reversed(sizes.items())), 8), layout)
        reduced = plan_shards({name: 1 for name in sizes}, 8, previous=layout)
        self.assertEqual(reduced, layout)
        layout['D5'].append('External.Small')
        owners['External.Small'] = 'D5'
        self.assertEqual(lookup_shard('External.Small', owners, layout), 'D5')
        with self.assertRaisesRegex(ValueError, 'disagrees'):
            lookup_shard('D5.Foo.Big', dict(owners, **{'D5.Foo.Big': 'D5'}), layout)

    def test_default_capacity_splits_large_groups_and_keeps_indivisible_modules(self):
        self.assertEqual(DEFAULT_CAPACITY, 256 * 1024**2)
        sizes = {'D5.A': 150 * 1024**2, 'D5.B': 110 * 1024**2, 'Reg.Large': 300 * 1024**2}
        self.assertEqual(plan_shards(sizes), {'D5': ['D5.B'], 'D5.A': ['D5.A'], 'Reg.Large': ['Reg.Large']})

    def test_two_small_siblings_share_one_named_shard(self):
        self.assertEqual(plan_shards({'Math.A': 1, 'Math.B': 1}, 2), {'Math': ['Math.A', 'Math.B']})


class LakeSeedTransport(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.build = self.root / PROJECT_BUILD
        self.name = 'D5.A'
        self.module = Module('trureturing', Path('D5/A.lean'), Path('.'))
        self.paired = replace(self.module, extra_builds=(Path('omega-strict'), Path('omega-common')))
        self.archive = self.root / 'seed.tar.gz'
        self.fingerprint = 'c' * 64
        self.hash_reader = self.enterContext(patch('lean_module_shards.subprocess.run', side_effect=self.read_hashes))
        self.requests = []

    def read_hashes(self, command, *, cwd, input, **options):
        self.assertEqual(command, ['lean', '--run', str(ARTIFACT_HASH_READER)])
        self.assertEqual(cwd, self.root)
        request = json.loads(input)
        self.requests.append(request)
        return subprocess.CompletedProcess(command, 0, ''.join(self.artifact_hash(Path(p).read_bytes()) + '\n'
                                                               for p in request['files']), '')

    def artifact_hash(self, data):
        return hashlib.sha256(data).hexdigest()[:16]

    def artifact_state(self, path):
        info = path.stat()
        return (path.read_bytes(), info.st_dev, info.st_ino, info.st_mode, info.st_nlink,
                info.st_uid, info.st_gid, info.st_size, info.st_mtime_ns, info.st_ctime_ns)

    def require_cloning(self):
        clone = compiler_cloner()
        if clone is None:
            self.skipTest('native file cloning is unavailable')
        probe = self.root / 'clone-source'
        target = self.root / 'clone-target'
        probe.write_bytes(b'clone support probe')
        try:
            with open_confined_artifact(probe) as fd:
                clone(fd, target)
        except OSError as error:
            if error.errno not in CLONE_FALLBACK_ERRORS:
                raise
            self.skipTest(f'native file cloning is unavailable on the fixture filesystem: {error}')
        self.assertNotEqual(probe.stat().st_ino, target.stat().st_ino)

    def write_outputs(self, module, *, native=False, olean=None):
        descriptors = {}
        for location, suffix in [('lib/lean', 'olean'), ('lib/lean', 'ilean'), ('ir', 'c'),
                                 *([('ir', 'bc')] if native else [])]:
            path = self.build / compiler_path(self.name, module, location, suffix)
            path.parent.mkdir(parents=True, exist_ok=True)
            data = olean if suffix == 'olean' and olean is not None else f'{module.build}/{suffix}'.encode()
            path.write_bytes(data)
            digest = self.artifact_hash(data)
            path.with_name(path.name + '.hash').write_text(digest)
            descriptors[suffix] = digest + '.' + suffix
        outputs = dict(o=[descriptors['olean']], i=descriptors['ilean'], c=descriptors['c'])
        if native:
            outputs['b'] = descriptors['bc']
        trace = self.build / compiler_path(self.name, module, 'lib/lean', 'trace')
        trace.write_text(json.dumps(dict(outputs=outputs, depHash='0' * 16)))

    def restore(self, descriptor, destination, module=None):
        return restore_shard(self.archive, descriptor, [self.name], {self.name: module or self.module}, destination,
                             root=self.root, kind='compiler', lake_seeds={self.name})

    def test_paired_shard_installs_only_verified_official_files(self):
        for build in (self.module.build, *self.paired.extra_builds):
            self.write_outputs(replace(self.module, build=build))
        report = self.build / report_paths(self.name)[0]
        report.parent.mkdir(parents=True)
        for path in report_paths(self.name):
            (self.build / path).write_bytes(b'old report material')
        with patch('lean_module_shards.verify_report', return_value=self.build / report_paths(self.name)[2]):
            descriptor = pack_shard(self.root, {self.name: replace(self.paired, report=True)}, [self.name],
                                    self.archive, self.fingerprint)
        self.requests.clear()
        dest = self.root / 'consumer'
        self.assertEqual(self.restore(descriptor, dest, replace(self.module, report=True)), {self.name})
        official = {path.relative_to(self.build) for directory in ('lib', 'ir')
                    for path in (self.build / directory).rglob('*') if path.is_file()}
        self.assertEqual({path.relative_to(dest) for path in dest.rglob('*') if path.is_file()}, official)
        self.assertEqual(len(self.requests), 1)
        self.assertEqual([Path(p).name for p in self.requests[0]['traces']], ['A.trace'])
        self.assertCountEqual([Path(p).name for p in self.requests[0]['files']], ['A.olean', 'A.ilean', 'A.c'])
        with self.assertRaisesRegex(ValueError, 'module build path differs'):
            restore_shard(self.archive, descriptor, [self.name], {self.name: self.module}, self.root / 'exact',
                          kind='compiler')
        local = self.root / 'local'
        conflict = local / compiler_path(self.name, self.module, 'lib/lean', 'olean')
        conflict.parent.mkdir(parents=True)
        conflict.write_bytes(b'local')
        self.assertEqual(self.restore(descriptor, local), set())
        self.assertEqual(list(local.rglob('A.*')), [conflict])

    def test_bad_checksum_or_trace_and_incompatible_layout_install_nothing(self):
        self.write_outputs(self.module)
        (self.build / compiler_path(self.name, self.module, 'lib/lean', 'olean')).write_bytes(b'tampered')
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        dest = self.root / 'fresh'
        for changes, error in (({'sha256': '0' * 64}, 'length or checksum'),
                               ({}, 'artifact differs from its Lake trace')):
            with self.subTest(error=error):
                with self.assertRaisesRegex(ValueError, error):
                    self.restore(dict(descriptor, **changes), dest)
                self.assertFalse(dest.exists())
        self.assertEqual(self.restore(descriptor, dest, replace(self.module, build=Path('reg'))), set())
        self.assertFalse(dest.exists())

    def test_unsupported_clone_stages_all_artifacts_and_verifies_private_files(self):
        self.write_outputs(self.module)
        modules = {self.name: self.module}
        descriptor = pack_shard(self.root, modules, modules, self.archive, self.fingerprint, kind='compiler')
        olean = compiler_path(self.name, self.module, 'lib/lean', 'olean')
        present = {olean, olean.with_suffix('.olean.hash'), olean.with_suffix('.trace')}
        paths = {p.relative_to(self.build) for p in self.build.rglob('*') if p.is_file()}
        for lake_seeds in (set(), {self.name}):
            with self.subTest(lake_seeds=lake_seeds):
                dest = self.root / ('seed' if lake_seeds else 'exact')
                for path in present:
                    (dest / path).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(self.build / path, dest / path)
                inode = (dest / olean).stat().st_ino
                unsupported = OSError(errno.ENOTSUP, 'cloning unavailable')
                with patch('lean_module_shards.stage_artifact', wraps=stage_artifact) as stage, \
                     patch('lean_module_shards.compiler_cloner') as cloner, \
                     patch('lean_module_shards.tarfile.open', wraps=tarfile.open) as open_tar:
                    cloner.return_value.side_effect = unsupported
                    self.assertEqual(restore_shard(self.archive, descriptor, modules, modules, dest,
                                                   root=self.root, kind='compiler', lake_seeds=lake_seeds), set(modules))
                    self.assertEqual(cloner.return_value.call_count, len(present))
                    open_tar.assert_called_once()
                staged = {Path(call.args[1].name): call.args[2] for call in stage.call_args_list}
                self.assertEqual(staged.keys(), paths)
                self.assertEqual((dest / olean).stat().st_ino, inode)
                for path in paths:
                    self.assertEqual((dest / path).read_bytes(), (self.build / path).read_bytes())
                if lake_seeds:
                    request = self.requests[-1]
                    self.assertCountEqual(request['files'], [str(staged[path]) for path in paths
                                                           if path.suffix in ('.olean', '.ilean', '.c')])
                    self.assertEqual(request['traces'], [str(staged[olean.with_suffix('.trace')])])

    def test_same_size_conflicts_verify_published_bytes_and_install_nothing(self):
        self.require_cloning()
        self.write_outputs(self.module)
        modules = {self.name: self.module}
        descriptor = pack_shard(self.root, modules, modules, self.archive, self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        olean = compiler_path(self.name, self.module, 'lib/lean', 'olean')
        ilean = compiler_path(self.name, self.module, 'lib/lean', 'ilean')
        c_output = compiler_path(self.name, self.module, 'ir', 'c')
        conflicts = {}
        for path in (olean, ilean):
            live = dest / path
            live.parent.mkdir(parents=True, exist_ok=True)
            conflicts[path] = b'x' * (self.build / path).stat().st_size
            live.write_bytes(conflicts[path])
        trace = olean.with_suffix('.trace')
        for path in (c_output, trace):
            (dest / path).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(self.build / path, dest / path)
        with patch('lean_module_shards.stage_artifact', wraps=stage_artifact) as stage, \
             patch('lean_module_shards.tarfile.open', wraps=tarfile.open) as open_tar:
            self.assertEqual(self.restore(descriptor, dest), set())
        staged = {Path(call.args[1].name): call.args[2] for call in stage.call_args_list}
        self.assertEqual(staged.keys(), {p.relative_to(self.build) for p in self.build.rglob('*') if p.is_file()}
                         - {c_output, trace})
        self.assertEqual(open_tar.call_count, 2)
        self.assertIs(open_tar.call_args_list[0].kwargs['fileobj'], open_tar.call_args_list[1].kwargs['fileobj'])
        first_bundle = stage.call_args_list[0].args[0]
        self.assertCountEqual([Path(call.args[1].name) for call in stage.call_args_list
                               if call.args[0] is not first_bundle], conflicts)
        private_stage = staged[olean].parents[len(olean.parts) - 1]
        self.assertCountEqual(self.requests[-1]['files'], [str(private_stage / path) for path in (olean, ilean, c_output)])
        self.assertEqual(self.requests[-1]['traces'], [str(private_stage / trace)])
        for path, data in conflicts.items():
            self.assertEqual((dest / path).read_bytes(), data)
            self.assertNotIn(str(dest / path), self.requests[-1]['files'])
        self.assertEqual({p.relative_to(dest) for p in dest.rglob('*') if p.is_file()},
                         conflicts.keys() | {c_output, trace})

    def test_cloned_artifact_replacement_after_verification_prevents_install(self):
        self.require_cloning()
        self.write_outputs(self.module)
        modules = {self.name: self.module}
        descriptor = pack_shard(self.root, modules, modules, self.archive, self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        olean = compiler_path(self.name, self.module, 'lib/lean', 'olean')
        live = dest / olean
        live.parent.mkdir(parents=True)
        shutil.copyfile(self.build / olean, live)
        replacement = self.root / 'replacement'
        shutil.copyfile(live, replacement)

        def replace_after_hashing(command, **options):
            result = self.read_hashes(command, **options)
            staged_olean = next(Path(path) for path in self.requests[-1]['files'] if Path(path).suffix == '.olean')
            self.assertNotIn(dest, staged_olean.parents)
            self.assertNotEqual(staged_olean.stat().st_ino, live.stat().st_ino)
            replacement.replace(live)
            return result

        self.hash_reader.side_effect = replace_after_hashing
        with self.assertRaisesRegex(ValueError, 'local compiler artifact changed during restore'):
            self.restore(descriptor, dest)
        self.assertEqual({p for p in dest.rglob('*') if p.is_file()}, {live})
        self.assertEqual(live.read_bytes(), (self.build / olean).read_bytes())

    def test_install_failure_rolls_back_with_matching_live_artifacts(self):
        self.write_outputs(self.module)
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        olean = compiler_path(self.name, self.module, 'lib/lean', 'olean')
        live = dest / olean
        live.parent.mkdir(parents=True)
        shutil.copyfile(self.build / olean, live)
        original = self.artifact_state(live)
        before = set(self.root.iterdir())
        link = os.link
        installed = []

        def fail_after_first_link(source, target):
            self.assertIn(dest, target.parents)
            self.assertNotIn(dest, source.parents)
            if installed:
                raise OSError('install interrupted')
            link(source, target)
            installed.append(target)

        with patch('lean_cache_release.os.link', side_effect=fail_after_first_link):
            with self.assertRaisesRegex(OSError, 'install interrupted'):
                self.restore(descriptor, dest)
        self.assertEqual(len(installed), 1)
        self.assertEqual({p for p in dest.rglob('*') if p.is_file()}, {live})
        self.assertEqual(self.artifact_state(live), original)
        self.assertEqual(set(self.root.iterdir()), before)

    def test_compiler_disk_floor_precedes_extraction(self):
        self.write_outputs(self.module)
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        space = SimpleNamespace(free=1024**2 - 1)
        with patch.dict(os.environ, {'LEAN_CACHE_COMPILER_RESTORE_MIN_FREE_MIB': '1'}), \
             patch('lean_module_shards.shutil.disk_usage', return_value=space), \
             patch('lean_module_shards.tarfile.open') as extract:
            with self.assertRaises(OSError) as error:
                self.restore(descriptor, dest)
        self.assertEqual(error.exception.errno, errno.ENOSPC)
        extract.assert_not_called()
        self.assertFalse(dest.exists())

    def test_archive_replaced_by_fifo_at_open_is_rejected(self):
        self.write_outputs(self.module)
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        open_file = os.open

        def replace_at_open(path, flags, *args, **kwargs):
            if Path(path) == self.archive:
                self.assertTrue(flags & os.O_NONBLOCK)
                self.assertTrue(flags & os.O_NOFOLLOW)
                self.archive.unlink()
                os.mkfifo(self.archive)
            return open_file(path, flags, *args, **kwargs)

        with patch('lean_module_shards.os.open', side_effect=replace_at_open), \
             patch('lean_module_shards.tarfile.open') as extract:
            with self.assertRaisesRegex(ValueError, 'shard length or checksum mismatch'):
                self.restore(descriptor, dest)
        extract.assert_not_called()
        self.assertFalse(dest.exists())

    def test_compiler_disk_floor_charges_rounded_expanded_entries_before_writing(self):
        block = os.statvfs(self.root).f_frsize
        olean = b'x' * (64 * block)
        self.write_outputs(self.module, olean=olean)
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        self.assertLess(descriptor['bytes'], len(olean))
        dest = self.root / 'consumer'
        before = set(self.root.iterdir())
        # Four files precede the olean, each using one block. Its write falls one byte short.
        space = SimpleNamespace(free=1024**2 + 4 * block + len(olean) - 1)
        with patch.dict(os.environ, {'LEAN_CACHE_COMPILER_RESTORE_MIN_FREE_MIB': '1'}), \
             patch('lean_module_shards.shutil.disk_usage', return_value=space), \
             patch('lean_module_shards.stage_artifact', wraps=stage_artifact) as stage:
            with self.assertRaises(OSError) as error:
                self.restore(descriptor, dest)
        self.assertEqual(error.exception.errno, errno.ENOSPC)
        self.assertEqual([Path(call.args[1].name).name for call in stage.call_args_list],
                         ['A.c', 'A.c.hash', 'A.ilean', 'A.ilean.hash'])
        self.assertEqual(set(self.root.iterdir()), before)

    def test_matching_compiler_artifacts_use_no_staging_budget_with_local_diagnostics(self):
        self.require_cloning()
        block = os.statvfs(self.root).f_frsize
        self.write_outputs(self.module, olean=b'x' * (2 * 1024**2 + 1))
        for build in self.paired.extra_builds:
            self.write_outputs(replace(self.module, build=build))
        olean = compiler_path(self.name, self.module, 'lib/lean', 'olean')
        trace = olean.with_suffix('.trace')
        published_trace = json.loads((self.build / trace).read_bytes())
        published_trace.update(schemaVersion='2025-09-10', inputs=[], synthetic=True,
                               log=[dict(level='info', message='producer checkout')])
        (self.build / trace).write_text(json.dumps(published_trace))
        modules = {self.name: self.paired}
        descriptor = pack_shard(self.root, modules, modules, self.archive, self.fingerprint, kind='compiler')
        dest = self.root / 'consumer'
        matching = {olean, olean.with_suffix('.olean.hash'), compiler_path(self.name, self.module, 'ir', 'c')}
        for path in matching:
            (dest / path).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(self.build / path, dest / path)
        local_trace = dict(published_trace, log=[dict(level='info', message='consumer checkout')])
        (dest / trace).write_text(json.dumps(local_trace))
        self.assertNotEqual((dest / trace).read_bytes(), (self.build / trace).read_bytes())
        self.assertEqual((dest / trace).stat().st_size, (self.build / trace).stat().st_size)
        existing = {path: self.artifact_state(dest / path) for path in matching | {trace}}
        missing = {p.relative_to(self.build): p.stat().st_size
                   for p in self.build.rglob('*') if p.is_file() and p.relative_to(self.build) not in existing}
        expected_staging = missing | {trace: (self.build / trace).stat().st_size}
        budget = sum((size + block - 1) // block * block for size in expected_staging.values())
        space = SimpleNamespace(free=1024**2 + budget)
        with patch.dict(os.environ, {'LEAN_CACHE_COMPILER_RESTORE_MIN_FREE_MIB': '1'}), \
             patch('lean_module_shards.shutil.disk_usage', return_value=space), \
             patch('lean_module_shards.stage_artifact', wraps=stage_artifact) as stage:
            self.assertEqual(restore_shard(self.archive, descriptor, modules, modules, dest,
                                           root=self.root, kind='compiler'), {self.name})
        self.assertCountEqual([(Path(call.args[1].name), call.args[1].size) for call in stage.call_args_list],
                              expected_staging.items())
        self.assertEqual(Path(stage.call_args_list[-1].args[1].name), trace)
        self.assertEqual({path: self.artifact_state(dest / path) for path in existing}, existing)
        for path in missing:
            self.assertEqual((dest / path).read_bytes(), (self.build / path).read_bytes())

    def test_bitcode_and_archived_plugin_facets_remain_for_lake(self):
        self.write_outputs(self.module, native=True)
        descriptor = pack_shard(self.root, {self.name: self.module}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        dest = self.root / 'fresh'
        self.assertEqual(self.restore(descriptor, dest), set())
        self.assertFalse(dest.exists())
        self.hash_reader.assert_not_called()

        bitcode = self.build / compiler_path(self.name, self.module, 'ir', 'bc')
        bitcode.unlink()
        bitcode.with_name(bitcode.name + '.hash').unlink()
        self.write_outputs(self.module)
        plugin = replace(self.module, plugin_input=True)
        output, = plugin_outputs(self.name, plugin)
        path = self.build / output
        path.write_bytes(b'old native object')
        digest = self.artifact_hash(path.read_bytes())
        path.with_name(path.name + '.hash').write_text(digest)
        path.with_name(path.name + '.trace').write_text(json.dumps({'outputs': digest + '.o'}))
        descriptor = pack_shard(self.root, {self.name: plugin}, [self.name], self.archive,
                                self.fingerprint, kind='compiler')
        self.hash_reader.reset_mock()
        self.assertEqual(self.restore(descriptor, dest), set())
        self.assertFalse(dest.exists())
        self.hash_reader.assert_not_called()


class ShardCompilerTransport(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        shutil.copyfile(Path(__file__).resolve().parents[3] / 'lean-toolchain', self.root / 'lean-toolchain')
        (self.root / 'lakefile.toml').write_text('name = "ns_fixture"\n[[lean_lib]]\nname = "Demo"\n')
        (self.root / 'Demo').mkdir()
        self.modules = {}
        for name in ('A', 'B'):
            source = Path('Demo', name + '.lean')
            (self.root / source).write_text('def Demo.value' + name + ' : Nat := 3\n')
            self.modules['Demo.' + name] = Module('ns_fixture', source, Path('.'))
        subprocess.run(['lake', 'build', '+Demo.A:leanArts', '+Demo.B:leanArts'], cwd=self.root, check=True,
                       stdout=subprocess.DEVNULL)
        self.build = self.root / PROJECT_BUILD
        path = self.build / 'lean-inspector/modules/Demo.A.zip'
        path.parent.mkdir(parents=True)
        path.write_bytes(b'excluded report')
        self.archive = self.root / 'rev-Demo.tar.gz'
        self.descriptor = pack_shard(self.root, self.modules, self.modules, self.archive, 'c'*64)

    def test_real_compiler_archives_are_stable_scoped_and_full(self):
        again = self.root / 'second.tar.gz'
        self.assertEqual(pack_shard(self.root, self.modules, reversed(self.modules), again, 'c'*64), self.descriptor)
        self.assertEqual(self.archive.read_bytes(), again.read_bytes())
        with self.archive.open('rb') as archive:
            header = archive.read(75)
        self.assertEqual(header[:4], b'\x1f\x8b\x08\x08')
        self.assertEqual(header[10:], b'c'*64 + b'\0')
        with tarfile.open(self.archive) as bundle:
            self.assertFalse(any('lean-inspector' in p for p in bundle.getnames()))
        for names in (['Demo.A'], ['Demo.B'], list(self.modules)):
            dest = self.root / ('consumer-' + ''.join(names))
            active = {n: self.modules[n] for n in names}
            self.assertEqual(restore_shard(self.archive, self.descriptor, names, active, dest), set(names))
            self.assertFalse((dest / 'lean-inspector').exists())
            self.assertEqual({p.stem for p in (dest / 'lib/lean/Demo').glob('*.olean')}, {n[-1] for n in names})
            for artifact in dest.rglob('*'):
                if artifact.is_file():
                    self.assertEqual(artifact.read_bytes(), (self.build / artifact.relative_to(dest)).read_bytes())
        self.assertTrue(all(self.descriptor['module_sizes'][n] > 0 for n in self.modules))

    def prepare_report(self, name, *, broken_material=False, utility=None):
        module = self.modules[name]
        public = inspector_publication()
        material = b'Type'
        type_id, statement_id = public.materials.material_identities(
            io.BytesIO(material), module.source.as_posix(), 'def', name)
        row = dict(module=name, source_path=module.source.as_posix(),
                   source_sha256='sha256:' + public.digest(self.root / module.source), imports=[],
                   declarations=[dict(axioms=[], include_in_statement=True, kind='def', name=name,
                                      name_key=name, statement_id=statement_id, type_sha256=type_id)])
        if utility:
            row['utility_refutation'] = dict(claim_gid=utility['claimGid'], claim_source_path=utility['claimSourcePath'],
                                             claim_source_sha256=utility['claimSourceSha256'], result_gid=utility['resultGid'],
                                             is_closed_negation=True)
        input_zip = self.root / (name + ".zip")
        with tempfile.TemporaryDirectory(dir=self.root) as directory:
            report = Path(directory) / public.RAW
            report.write_bytes(public.materials.canonical_json(dict(modules=[row], schema=public.materials.REPORT_SCHEMA)))
            with zipfile.ZipFile(public.member(report, '.materials.zip'), 'w') as materials:
                materials.writestr('sha256/' + type_id[7:], b'wrong' if broken_material else material)
            public.write_origin(report, name, dict(inspector_executable_sha256='a'*64, producer_sources_sha256='b'*64),
                                dict(schema='stratalint-judge-input-projection-v1', module=name, inputs=[]))
            public.zip_files(input_zip, [(public.RAW + suffix, public.member(report, suffix))
                                       for suffix in ('', '.materials.zip', '.provenance.json')])
        inputs = self.build / 'lean-inspector/inputs'
        inputs.mkdir(parents=True, exist_ok=True)
        record = dict(utilities=[utility] if utility else [], claims=[utility['claimModule']] if utility else [],
                      source_path=module.source.as_posix())
        (inputs / (name + '.json')).write_bytes(public.materials.canonical_json(record))
        (inputs.parent / 'report-format').write_text(public.selection.REPORT_FORMAT + '\n')
        # Exercise the same Lake artifact primitive used by the Inspector's report facet.
        config = self.root / 'reports.lean'
        config.write_text('''import Lake
open Lake DSL
package ns_fixture
lean_lib MODULE_NAMESPACE
module_facet report (mod : Module) : System.FilePath := withCurrPackage mod.pkg do
  let input := mod.pkg.dir / s!"{mod.name}.zip"
  let file := mod.pkg.buildDir / "lean-inspector/modules" / s!"{mod.name}.zip"
  let sources ← inputBinFile mod.leanFile
  let utility ← inputBinFile (mod.pkg.buildDir / "lean-inspector/inputs" / s!"{mod.name}.json")
  let format ← inputBinFile (mod.pkg.buildDir / "lean-inspector/report-format")
  let exports ← mod.exportInfo.fetch
  let zip ← inputBinFile input
  (Job.nil.mix sources |>.mix utility |>.add exports |>.add zip |>.add format).mapM fun _ => do
    let info ← exports.await
    addTrace (info.allArtsTrace.mix info.legacyTransTrace)
    addTrace zip.getTrace
    addTrace format.getTrace
    let _ ← buildArtifactUnlessUpToDate file (do
      IO.FS.createDirAll file.parent.get!
      IO.FS.writeBinFile file (← IO.FS.readBinFile input)) (ext := "zip") (restore := true)
    return file
'''.replace('MODULE_NAMESPACE', name.partition('.')[0]))
        subprocess.run(['lake', '-f', config.name, '--no-cache', 'build', '+' + name + ':report'],
                       cwd=self.root, check=True, stdout=subprocess.DEVNULL)
        self.modules[name] = replace(module, report=True, report_utility=utility)

    def test_optional_candidate_skips_an_old_layout_while_restoring_eligible_siblings(self):
        modules = dict(self.modules)
        modules['Demo.A'] = replace(modules['Demo.A'], build=Path('relocated'))
        dest = self.root / 'consumer' / PROJECT_BUILD
        with self.assertRaisesRegex(ValueError, 'build path differs'):
            restore_shard(self.archive, self.descriptor, modules, modules, dest, root=self.root, kind='compiler')
        restored = restore_shard(self.archive, self.descriptor, modules, modules, dest, root=self.root,
                                 kind='compiler', candidate_layouts=True)
        self.assertEqual(restored, set(modules) - {'Demo.A'})
        self.assertFalse((dest / 'lib/lean/Demo/A.olean').exists())
        self.assertTrue((dest / 'lib/lean/Demo/B.olean').is_file())

    def test_optional_candidate_rebuilds_a_member_missing_its_old_hash_sidecar(self):
        omitted = 'lib/lean/Demo/A.olean.hash'
        partial = self.root / 'partial.tar.gz'
        with tarfile.open(self.archive) as source, tarfile.open(partial, 'w:gz') as target:
            for info in source:
                if info.name == omitted:
                    continue
                stream = source.extractfile(info)
                if info.name == 'shard-members.json':
                    manifest = json.load(stream)
                    manifest['Demo.A']['paths'].remove(omitted)
                    data = json.dumps(manifest).encode()
                    info.size = len(data)
                    stream = io.BytesIO(data)
                target.addfile(info, stream)
        descriptor = dict(self.descriptor, bytes=partial.stat().st_size,
                          sha256=hashlib.sha256(partial.read_bytes()).hexdigest())
        dest = self.root / 'consumer' / PROJECT_BUILD
        with self.assertRaisesRegex(ValueError, 'missing compiler output hash'):
            restore_shard(partial, descriptor, self.modules, self.modules, dest, root=self.root, kind='compiler')
        restored = restore_shard(partial, descriptor, self.modules, self.modules, dest, root=self.root,
                                 kind='compiler', candidate_layouts=True)
        self.assertEqual(restored, {'Demo.B'})
        self.assertFalse((dest / 'lib/lean/Demo/A.olean').exists())

    def test_module_reports_restore_together_with_the_requested_compiler_files(self):
        name = 'Demo.A'
        self.prepare_report(name)
        self.prepare_report('Demo.B')
        with self.assertRaisesRegex(ValueError, 'report inventory differs'):
            restore_shard(self.archive, self.descriptor, [name], self.modules, self.root / 'legacy', root=self.root)
        self.descriptor = pack_shard(self.root, self.modules, self.modules, self.archive, 'c'*64)
        consumer = self.root / 'consumer'
        dest = consumer / PROJECT_BUILD
        archive, sidecar, trace = report_paths(name)
        # A matching warm Lake trace can record a different producer checkout path.
        (dest / trace).parent.mkdir(parents=True)
        local_trace = json.loads((self.build / trace).read_bytes())
        local_trace = json.loads(json.dumps(local_trace).replace(str(self.root.resolve()), str(consumer.resolve())))
        (dest / trace).write_text(json.dumps(local_trace))
        self.assertEqual(restore_shard(self.archive, self.descriptor, [name], self.modules, dest, root=self.root), {name})
        self.assertEqual(json.loads((dest / trace).read_bytes()), local_trace)
        for path in (archive, sidecar):
            self.assertEqual((dest / path).read_bytes(), (self.build / path).read_bytes())
        self.assertFalse((dest / report_paths('Demo.B')[0]).exists())
        self.assertTrue((dest / 'lib/lean/Demo/A.olean').is_file())
        for path in (Path('lean-toolchain'), Path('reports.lean'), Path(name + '.zip'), self.modules[name].source,
                     PROJECT_BUILD / 'lean-inspector' / 'report-format',
                     PROJECT_BUILD / 'lean-inspector' / 'inputs' / (name + '.json')):
            (consumer / path).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(self.root / path, consumer / path)
        subprocess.run(['lake', '-f', 'reports.lean', '--no-cache', '--no-build', 'build', '+' + name + ':report'],
                       cwd=consumer, check=True, stdout=subprocess.DEVNULL)

        conflict = self.root / 'conflict'
        (conflict / archive).parent.mkdir(parents=True)
        (conflict / archive).write_bytes(b'local report')
        self.assertEqual(restore_shard(self.archive, self.descriptor, [name], self.modules, conflict, root=self.root), set())
        self.assertEqual((conflict / archive).read_bytes(), b'local report')
        self.assertFalse((conflict / 'lib/lean/Demo/A.olean').exists())

    def test_protected_report_unit_installs_only_requested_facts_without_reopening_statements(self):
        names = ['Demo.A', 'Demo.B']
        for name in names:
            self.prepare_report(name)
            facts = self.build / report_fact_path(name)
            facts.parent.mkdir(exist_ok=True, parents=True)
            facts.write_bytes(gzip.compress(json.dumps({'module': name}).encode(), mtime=0))
        descriptor = pack_shard(self.root, self.modules, names, self.archive, 'd' * 64,
                                kind='report', report_facts=names)
        dest = self.root / 'consumer' / PROJECT_BUILD
        with patch('lean_module_shards.verify_backend_hashes', side_effect=AssertionError('rechecked report')):
            self.assertEqual(restore_shard(self.archive, descriptor, ['Demo.A'], self.modules, dest,
                                           root=self.root, kind='report', trusted_report_cache=True), {'Demo.A'})
            self.assertEqual(json.loads(gzip.decompress((dest / report_fact_path('Demo.A')).read_bytes())),
                             {'module': 'Demo.A'})
            self.assertFalse((dest / report_fact_path('Demo.B')).exists())
            with self.assertRaises(ValueError):
                restore_shard(self.archive, dict(descriptor, sha256='0' * 64), ['Demo.A'], self.modules, dest,
                              root=self.root, kind='report', trusted_report_cache=True)

    def test_protected_report_cache_checks_existing_facts_and_local_traces(self):
        name = 'Demo.A'
        self.prepare_report(name)
        facts = report_fact_path(name)
        (self.build / facts).parent.mkdir(parents=True)
        (self.build / facts).write_bytes(gzip.compress(b'{}', mtime=0))
        descriptor = pack_shard(self.root, self.modules, [name], self.archive, 'd' * 64,
                                kind='report', report_facts=[name])
        dest = self.root / 'consumer' / PROJECT_BUILD

        def restore(**options):
            return restore_shard(self.archive, descriptor, [name], self.modules, dest,
                                 root=self.root, kind='report', trusted_report_cache=True, **options)

        with self.assertRaisesRegex(ValueError, 'exact Report archive'):
            restore(report_candidates=[name])
        (dest / facts).parent.mkdir(parents=True)
        (dest / facts).write_bytes(b'local')
        self.assertEqual(restore(), set())
        self.assertEqual((dest / facts).read_bytes(), b'local')
        self.assertFalse((dest / report_paths(name)[0]).exists())
        (dest / facts).unlink()
        (dest / facts).symlink_to(self.build / facts)
        with self.assertRaisesRegex(ValueError, 'unsafe local'):
            restore()
        (dest / facts).unlink()

        trace = report_paths(name)[2]
        (dest / trace).parent.mkdir(parents=True)
        document = json.loads((self.build / trace).read_bytes())
        (dest / trace).write_text(json.dumps(dict(document, inputs='malformed')))
        self.assertEqual(restore(), set())
        self.assertFalse((dest / facts).exists())
        (dest / trace).write_text(json.dumps(document, indent=2))
        self.assertEqual(restore(), {name})
        self.assertEqual((dest / facts).read_bytes(), (self.build / facts).read_bytes())

    def test_legacy_report_triplet_restores_without_facts(self):
        name = 'Demo.A'
        self.prepare_report(name)
        descriptor = pack_shard(self.root, self.modules, [name], self.archive, 'd' * 64, kind='report')
        dest = self.root / 'consumer' / PROJECT_BUILD
        self.assertEqual(restore_shard(self.archive, descriptor, [name], self.modules, dest, root=self.root,
                                       kind='report', trusted_report_cache=True), {name})
        self.assertFalse((dest / report_fact_path(name)).exists())
        with self.assertRaisesRegex(ValueError, 'Report facts must belong'):
            pack_shard(self.root, self.modules, [name], self.archive, 'd' * 64, kind='report', report_facts=['Demo.B'])
        with self.assertRaisesRegex(ValueError, 'missing or unsafe Report facts'):
            pack_shard(self.root, self.modules, [name], self.archive, 'd' * 64, kind='report', report_facts=[name])

    def test_cross_key_reports_are_scoped_authenticated_candidates(self):
        import lean_module_cache as cache

        names = set(self.modules)
        for name in names:
            self.prepare_report(name)
        proof_dir = self.build / 'lean-inspector/judge-inputs'
        proof_dir.mkdir(parents=True)
        def proof(name):
            projection = dict(module=name, schema='stratalint-judge-input-projection-v1', inputs=[])
            return dict(algorithm='stratalint-judge-input-types-v2', module=name, compiler_inputs='1' * 16,
                        projection=projection)
        for name in names:
            (proof_dir / (name + '.json.classification.json')).write_text(json.dumps(proof(name)))
        descriptor = pack_shard(self.root, self.modules, names, self.archive, 'a' * 64, kind='report')
        index = dict(kind='report', schema=cache.SCHEMA, source='revision', shards={'Demo': descriptor},
                     targets={n: dict(key='old', shard='Demo') for n in names})
        targets = {name: dict(key='old' if name == 'Demo.A' else 'new', deps=[], report_inputs=[name])
                   for name in names}
        dest = self.root / 'consumer'
        downloads = []

        class Reader:
            def download(_, row, archive):
                downloads.append(row['sha256'])
                shutil.copyfile(self.archive, archive)

        def restore(driver, roots):
            with patch.dict(os.environ, STRATALINT_SCOPED_REPORT_DRIVER=driver), \
                    patch.object(cache, 'checkout_targets', return_value=(self.modules, targets)):
                return cache.restore(self.root, index, roots, None, dest, kind='report',
                                     report_index=index, report_remote=Reader())

        canonical = dest / report_paths('Demo.B')[0]
        canonical.parent.mkdir(parents=True)
        canonical.write_bytes(b'previous hot report')
        candidate = dest / 'lean-inspector/report-candidates/Demo.B.zip'
        self.assertEqual(restore('lake', ['Demo.B'])['restored'], 0)
        self.assertFalse(downloads)
        self.assertFalse(candidate.exists())
        result = restore('direct', sorted(names))
        self.assertEqual(result, dict(requested=2, restored=1, reports_requested=2,
                                      reports_restored=1, source='revision'))
        self.assertEqual(downloads, [descriptor['sha256']])
        self.assertEqual(candidate.read_bytes(), (self.build / report_paths('Demo.B')[0]).read_bytes())
        for suffix in ('.hash', '.trace'):
            self.assertTrue(Path(str(candidate) + suffix).is_file())
        self.assertEqual(canonical.read_bytes(), b'previous hot report')
        self.assertFalse(candidate.with_name('Demo.A.zip').exists())
        for name in names:
            evidence = candidate.with_name(name + '.classification.json')
            self.assertEqual(json.loads(evidence.read_bytes()), proof(name))
        snapshot = candidate.read_bytes()
        descriptor['sha256'] = '0' * 64
        with self.assertRaisesRegex(ValueError, 'checksum'):
            restore('direct', ['Demo.B'])
        self.assertEqual(candidate.read_bytes(), snapshot)
        self.assertEqual(canonical.read_bytes(), b'previous hot report')

    def test_compiler_only_restore_leaves_stale_reports_out_of_the_requested_outputs(self):
        names = ['Demo.A', 'Demo.B']
        for name in names:
            self.prepare_report(name)
        descriptor = pack_shard(self.root, self.modules, names, self.archive, 'c'*64)
        for local, report_eligible in ((False, True), (True, True), (True, False)):
            with self.subTest(local=local, report_eligible=report_eligible):
                dest = self.root / f'consumer-{local}-{report_eligible}'
                expected = {}
                if local:
                    for path in report_paths('Demo.A'):
                        (dest / path).parent.mkdir(parents=True, exist_ok=True)
                        expected[path] = ('previous local ' + path.name).encode()
                        (dest / path).write_bytes(expected[path])
                modules = dict(self.modules)
                modules['Demo.A'] = replace(modules['Demo.A'], report=report_eligible,
                                            conditional_backends=True, extra_builds=(Path('omega-strict'),))
                installed = restore_shard(self.archive, descriptor, names, modules, dest, root=self.root,
                                          compiler_only=['Demo.A'])
                self.assertEqual(modules['Demo.A'].extra_builds, ())
                self.assertEqual(modules['Demo.A'].report, report_eligible)
                self.assertEqual(installed, set(names))
                for name in names:
                    self.assertTrue((dest / f'lib/lean/Demo/{name[-1]}.olean').is_file())
                for path in report_paths('Demo.A'):
                    self.assertEqual((dest / path).read_bytes() if (dest / path).exists() else None,
                                     expected.get(path))
                for path in report_paths('Demo.B'):
                    self.assertEqual((dest / path).read_bytes(), (self.build / path).read_bytes())

    def test_separate_archives_and_historical_combined_archive_restore_each_kind(self):
        name = 'Demo.A'
        self.prepare_report(name)
        reports = set(report_paths(name))
        combined = self.root / 'combined.tar.gz'
        previous = pack_shard(self.root, self.modules, [name], combined, 'a' * 64)
        self.assertNotIn('artifact_kind', previous)
        archives = {}
        for kind in ('compiler', 'report'):
            path = self.root / (kind + '.tar.gz')
            row = pack_shard(self.root, self.modules, [name], path, 'b' * 64, kind=kind)
            self.assertEqual(row['artifact_kind'], kind)
            with tarfile.open(path) as bundle:
                files = {Path(p) for p in bundle.getnames()[1:]}
            if kind == 'report':
                self.assertEqual(files, reports)
            else:
                self.assertIn(Path('lib/lean/Demo/A.olean'), files)
                self.assertTrue(files.isdisjoint(reports))
            for archived, descriptor in ((path, row), (combined, previous)):
                dest = self.root / (kind + '-' + archived.stem)
                self.assertEqual(restore_shard(archived, descriptor, [name], self.modules, dest,
                                               root=self.root, kind=kind), {name})
                restored = {p.relative_to(dest) for p in dest.rglob('*') if p.is_file()}
                self.assertEqual(restored, files)
            archives[kind] = path, row

        dest = self.root / 'independent-consumer'
        for kind in ('report', 'compiler', 'report'):
            path, row = archives[kind]
            self.assertEqual(restore_shard(path, row, [name], self.modules, dest,
                                           root=self.root, kind=kind), {name})
        self.assertTrue((dest / 'lib/lean/Demo/A.olean').is_file())
        self.assertTrue(all((dest / p).is_file() for p in reports))

    def test_shared_reader_recovers_after_rejecting_a_trace(self):
        self.prepare_report('Demo.A')
        archive, sidecar, trace = (self.build / path for path in report_paths('Demo.A'))
        damaged = self.root / 'damaged.trace'
        damaged.write_text('{')
        request = dict(files=[str(archive)], traces=[str(trace)], localTraces=[str(damaged), str(trace)])
        expected = [sidecar.read_text(), 'invalid', 'valid']
        with artifact_hash_reader(self.root) as read:
            self.assertEqual(read(request), expected)
            with self.assertRaisesRegex(ValueError, 'trace verification failed'):
                read(dict(request, traces=[str(damaged)]))
            self.assertEqual(read(request), expected)

    def test_report_only_transport_requires_verified_report_without_compiler_files(self):
        name = 'Demo.A'
        self.prepare_report(name)
        module = replace(self.modules[name], conditional_backends=True, extra_builds=(Path('omega-strict'),))
        self.modules[name] = module
        shutil.rmtree(self.build / 'lib')
        archive = self.root / 'report.tar.gz'
        row = pack_shard(self.root, self.modules, [name], archive, 'a' * 64, kind='report')
        dest = self.root / 'restore'
        self.assertEqual(restore_shard(archive, row, [name], self.modules, dest, root=self.root,
                                       kind='report'), {name})
        self.assertEqual(self.modules[name], module)
        with self.assertRaisesRegex(ValueError, 'cannot restore'):
            restore_shard(archive, row, [name], self.modules, dest, kind='compiler')
        for path in report_paths(name):
            self.assertEqual((dest / path).read_bytes(), (self.build / path).read_bytes())
        self.assertFalse((dest / 'lib').exists())

        (self.build / report_paths(name)[1]).unlink()
        with self.assertRaisesRegex(ValueError, 'missing module report'):
            pack_shard(self.root, self.modules, [name], archive, 'a' * 64, kind='report')
        self.assertEqual(inspector_publication().digest(archive), row['sha256'])
        with self.assertRaisesRegex(ValueError, 'module without a report'):
            pack_shard(self.root, self.modules, ['Demo.B'], archive, 'a' * 64, kind='report')

    def test_current_claim_source_is_required_for_report_reuse(self):
        name = 'Demo.A'
        claim = self.modules['Demo.B'].source
        utility = dict(modulePath='Demo/A.lean', resultModule=name, resultGid='result', resultSelector='valueA',
                       claimGid='claim', claimModule='Demo.B', claimSelector='valueB', claimSourcePath=claim.as_posix(),
                       claimSourceSha256='sha256:' + inspector_publication().digest(self.root / claim))
        self.prepare_report(name, utility=utility)
        descriptor = pack_shard(self.root, self.modules, [name], self.archive, 'c'*64)
        for differing in (None, dict(utility, resultGid='wrong'), dict(utility, resultModule='Demo.B')):
            with self.subTest(utility=differing), self.assertRaisesRegex(ValueError, 'utility'):
                modules = {name: replace(self.modules[name], report_utility=differing)}
                restore_shard(self.archive, descriptor, [name], modules, self.root / 'unused', root=self.root)
        with (self.root / claim).open('a') as source:
            source.write('-- changed claim only\n')
        for action in (lambda: pack_shard(self.root, self.modules, [name], self.root / 'stale.tar.gz', 'c'*64),
                       lambda: restore_shard(self.archive, descriptor, [name], self.modules, self.root / 'unused', root=self.root)):
            with self.assertRaisesRegex(ValueError, 'stale or unsafe report utility claim'):
                action()
        self.assertFalse((self.root / 'unused').exists())

    def test_invalid_report_traces_and_compiler_fallback_with_local_report_conflict(self):
        name = 'Demo.A'
        self.prepare_report(name)
        descriptor = pack_shard(self.root, self.modules, [name], self.archive, 'c'*64)
        relative = report_paths(name)[2]
        path = self.build / relative
        native_trace = json.loads(path.read_bytes())
        for field, value in [('inputs', 'malformed'), ('inputs', [['source', False]]), ('log', [None]),
                             ('schemaVersion', 'unknown'), ('depHash', '0'*16)]:
            with self.subTest(field=field, value=value):
                broken = dict(native_trace, **{field: value})
                path.write_text(json.dumps(broken))
                with self.assertRaisesRegex(ValueError, 'Lake artifact or report trace'):
                    pack_shard(self.root, self.modules, [name], self.root/'bad.tar.gz', 'c'*64)
        path.write_text(json.dumps(dict(native_trace, synthetic=True, inputs=[])))
        pack_shard(self.root, self.modules, [name], self.root/'synthetic.tar.gz', 'd'*64)
        duplicate = '{"inputs":false,' + json.dumps(native_trace)[1:]
        path.write_text(duplicate)
        with self.assertRaisesRegex(ValueError, 'duplicate JSON field'):
            pack_shard(self.root, self.modules, [name], self.root/'duplicate.tar.gz', 'c'*64)
        path.write_text(json.dumps(native_trace))
        for label, invalid_live in [('malformed', json.dumps(dict(native_trace, inputs='malformed'))),
                                    ('duplicate', duplicate)]:
            with self.subTest(local=label):
                dest = self.root / label
                (dest / relative).parent.mkdir(parents=True)
                (dest / relative).write_text(invalid_live)
                hits = set()
                self.assertEqual(restore_shard(self.archive, descriptor, [name], self.modules, dest,
                                               root=self.root, compiler_hits=hits), set())
                self.assertEqual(hits, {name})
                self.assertTrue((dest/'lib/lean/Demo/A.olean').is_file())
                self.assertEqual((dest / relative).read_text(), invalid_live)
                self.assertFalse((dest / report_paths(name)[0]).exists())
                self.assertFalse((dest / report_paths(name)[1]).exists())

    def test_crossed_missing_unsafe_and_corrupt_report_material(self):
        name = 'Demo.A'
        self.prepare_report(name)
        self.prepare_report('Demo.B')
        descriptor = pack_shard(self.root, self.modules, [name], self.archive, 'c'*64)
        archive, _, trace = report_paths(name)
        rejected = self.root / 'rejected.tar.gz'
        # Substitute all three artifacts from a different, internally consistent module.
        for left, right in zip(report_paths(name), report_paths('Demo.B'), strict=True):
            shutil.copyfile(self.build / right, self.build / left)
        with self.assertRaisesRegex(ValueError, 'current module or source'):
            pack_shard(self.root, self.modules, [name], rejected, 'c'*64)
        with (self.root / self.modules[name].source).open('a') as source:
            source.write('-- different current bytes\n')
        with self.assertRaisesRegex(ValueError, 'current module or source'):
            restore_shard(self.archive, descriptor, [name], self.modules, self.root / 'fresh', root=self.root)
        self.assertFalse((self.root / 'fresh').exists())

        self.prepare_report(name, broken_material=True)
        with self.assertRaisesRegex(ValueError, 'material or declaration identity mismatch'):
            pack_shard(self.root, self.modules, [name], rejected, 'c'*64)
        (self.build / trace).unlink()
        with self.assertRaisesRegex(ValueError, 'missing module report'):
            pack_shard(self.root, self.modules, [name], rejected, 'c'*64)
        (self.build / trace).symlink_to(self.build / archive)
        with self.assertRaisesRegex(ValueError, 'unsafe compiler artifact'):
            pack_shard(self.root, self.modules, [name], rejected, 'c'*64)
        self.assertFalse(rejected.exists())

    def test_conflicting_module_is_skipped_and_malformed_input_cannot_install(self):
        dest = self.root / 'consumer'
        existing = dest / 'lib/lean/Demo/A.olean'
        existing.parent.mkdir(parents=True)
        existing.write_bytes(b'local')
        self.assertEqual(restore_shard(self.archive, self.descriptor, self.modules, self.modules, dest), {'Demo.B'})
        self.assertEqual(existing.read_bytes(), b'local')
        self.assertFalse(existing.with_suffix('.ilean').exists())
        self.assertTrue(existing.with_name('B.olean').is_file())
        for patch in ({'members': ['Demo.A']}, {'sha256': '0' * 64}):
            fresh = self.root / 'fresh'
            with self.assertRaises(ValueError):
                restore_shard(self.archive, {**self.descriptor, **patch}, ['Demo.A'], self.modules, fresh)
            self.assertFalse(fresh.exists())


class ImportEvidence(unittest.TestCase):
    def test_native_legacy_and_module_facets_across_archives(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            pin = Path(__file__).resolve().parents[3] / 'lean-toolchain'
            shutil.copyfile(pin, root / 'lean-toolchain')
            (root / 'lakefile.toml').write_text('name = "test"\n[[lean_lib]]\nname = "Demo"\n')
            (root / 'Demo').mkdir()
            sources = {'Legacy': 'def x := 1',
                       'A': 'module\npublic def a := 1',
                       'Public': 'module\npublic import Demo.A',
                       'Meta': 'module\nmeta import Demo.A',
                       'All': 'module\nimport all Demo.A',
                       'LegacyClient': 'import Demo.Legacy\nimport Demo.A'}
            modules = {}
            graph = {}
            for suffix, code in sources.items():
                name = 'Demo.' + suffix
                path = Path('Demo', suffix + '.lean')
                (root / path).write_text(code + '\n')
                modules[name] = Module('test', path, Path('.'))
                graph[name] = set()
            for name in ('Demo.Public', 'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'):
                graph[name].add('Demo.A')
            graph['Demo.LegacyClient'].add('Demo.Legacy')
            subprocess.run(['lake', 'build', *('+' + n + ':leanArts' for n in modules)],
                           cwd=root, check=True, stdout=subprocess.DEVNULL)
            def evidence(members, label):
                path = root / (label + '.tar.gz')
                row = pack_shard(root, modules, members, path, 'a' * 64, kind='compiler')
                return archive_imports(path, dict(row, asset=path.name), modules, members, root=root)
            producers = {'Demo.Legacy', 'Demo.A'}
            records = evidence(modules.keys() - producers, 'clients') | evidence(producers, 'producers')
            self.assertEqual(mismatched_imports(records, graph), (set(), set()))
            self.assertEqual(len(records['Demo.A']['parts']), 5)
            edited = copy.deepcopy(records)
            # A private facet is used by import all and by a legacy consumer of a modern module.
            edited['Demo.A']['parts'][2] = '0' * 16
            self.assertEqual(mismatched_imports(edited, graph), ({'Demo.All', 'Demo.LegacyClient'}, set()))
            # Replace A's real bytes with a different compiled version, retaining all four consumers.
            (root / 'Demo/A.lean').write_text('module\npublic def a := 2\n')
            subprocess.run(['lake', 'build', '+Demo.A:leanArts'], cwd=root, check=True, stdout=subprocess.DEVNULL)
            records.update(evidence({'Demo.A'}, 'changed'))
            self.assertEqual(mismatched_imports(records, graph),
                             ({'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'}, set()))
            # The body changed; the public-only client still sees the same interface.
            self.assertEqual(records['Demo.A']['parts'][0], edited['Demo.A']['parts'][0])
            # Old archives with no trace need a native check, even for consumers in another shard.
            records['Demo.A'] = None
            self.assertEqual(mismatched_imports(records, graph),
                             (set(), {'Demo.A', 'Demo.Public', 'Demo.Meta', 'Demo.All', 'Demo.LegacyClient'}))
            # Do not let a matching trace conceal changed bytes in a historical compiler archive.
            (root / PROJECT_BUILD / 'lib/lean/Demo/A.olean').write_bytes(b'other version')
            partial = evidence(producers, 'broken')
            self.assertIsNone(partial['Demo.A'])
            self.assertIsNotNone(partial['Demo.Legacy'])


if __name__ == '__main__':
    unittest.main()
