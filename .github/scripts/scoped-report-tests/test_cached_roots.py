import hashlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import sys

sys.path.insert(0, str(Path.cwd() / "tools/lean-inspector"))
import cached_roots as cache
import materials
import publication
import scoped


class RootFactsTest(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.build = Path(temporary.name)
        self.graph = {'Shared': [], 'Left': ['Shared'], 'Right': ['Shared'], 'Root': ['Left', 'Right']}
        self.keys = {n: hashlib.sha256(n.encode()).hexdigest() for n in self.graph}
        self.rows = {}
        for name, deps in self.graph.items():
            path = self.build / 'lean-inspector/modules' / (name + '.zip')
            path.parent.mkdir(parents=True, exist_ok=True)
            value = ('statement-v1(' + name + ')').encode()
            key = 'ns(n0,4:test)'
            address, statement = materials.material_identities(io.BytesIO(value), name + '.lean', 'theorem', key)
            row = dict(module=name, source_path=name + '.lean', imports=deps,
                       source_sha256='sha256:' + self.keys[name], declarations=[
                           dict(kind='theorem', name_key=key, name='test', type_sha256=address, statement_id=statement,
                                axioms=['sorryAx'] if name == 'Shared' else [], include_in_statement=True)])
            report = materials.canonical_json(dict(modules=[row], schema=materials.REPORT_SCHEMA))
            origin = dict(module=name, report_sha256=hashlib.sha256(report).hexdigest(), inspector_executable_sha256='1'*64,
                          producer_sources_sha256='2'*64, input_projection=dict(module=name,
                          schema='stratalint-judge-input-projection-v1', inputs=[]))
            packed = io.BytesIO()
            with zipfile.ZipFile(packed, 'w', compression=zipfile.ZIP_DEFLATED) as z:
                z.writestr('sha256/' + address[7:], value)
            with zipfile.ZipFile(path, 'w') as z:
                z.writestr(publication.RAW, report)
                z.writestr(publication.RAW + '.provenance.json', materials.canonical_json(origin))
                z.writestr(publication.RAW + '.materials.zip', packed.getvalue())
            self.rows[name] = row
            self.assertTrue(cache.compose(self.build, name, self.keys[name], {p: self.keys[p] for p in deps}))
        self.scope = dict(modules=list(self.rows.values()), dependencies=list(self.rows.values()))

    def test_root_hit_without_parent_archives_and_exact_ancestor_diagnostics(self):
        for name in ('Shared', 'Left', 'Right'):
            cache.module_zip(self.build, name).unlink()
            cache.facts_path(self.build, name).unlink()
        with patch.object(cache, 'read', wraps=cache.read) as reader:
            facts, hits = cache.frontier(self.build, ['Root'], self.scope, [], self.keys)
            self.assertEqual([c.args[1] for c in reader.call_args_list], ['Root'])
            self.assertEqual(hits, ['Root'])
        rows = [cache.expand(facts[n]) for n in sorted(facts)]
        self.assertEqual(rows, [self.rows[n] for n in sorted(self.rows)])
        report = self.build / 'report.json'
        report.write_bytes(materials.canonical_json(dict(schema=scoped.FACT_SCHEMA, modules=rows)))
        archive = publication.member(report, '.materials.zip')
        cache.write_materials(archive, {'Root': cache.module_zip(self.build, 'Root')}, facts,
                              cache.named_materials(facts, ['Root']))
        trusted = {n: f['origin']['report_sha256'] for n, f in facts.items()}
        with patch.object(materials, 'material_identities', side_effect=AssertionError('unexpected identity calculation')):
            self.assertEqual(list(publication.validated_rows(report, archive, schema=scoped.FACT_SCHEMA,
                                 trusted=trusted, required=['Root'])), rows)
        self.assertEqual(len(zipfile.ZipFile(archive).namelist()), 1)
        rows[-1]['declarations'][0]['axioms'] = []
        report.write_bytes(materials.canonical_json(dict(schema=scoped.FACT_SCHEMA, modules=rows)))
        with self.assertRaisesRegex(ValueError, 'differs from protected module'):
            list(publication.validated_rows(report, archive, schema=scoped.FACT_SCHEMA, trusted=trusted))

    def test_miss_expands_only_to_cached_parents_and_stale_parent_blocks_publication(self):
        keys = dict(self.keys, Root='0' * 64)
        with patch.object(cache, 'read', wraps=cache.read) as reader:
            facts, hits = cache.frontier(self.build, ['Root'], self.scope, [], keys)
        self.assertEqual(set(hits), {'Left', 'Right'})
        self.assertEqual(set(facts), {'Left', 'Right', 'Shared'})
        self.assertCountEqual([c.args[1] for c in reader.call_args_list], ['Root', 'Left', 'Right'])
        self.assertFalse(cache.compose(self.build, 'Root', keys['Root'], {'Left': 'f' * 64}))
        self.assertFalse(cache.available(self.build, 'Root', keys['Root']))

if __name__ == '__main__':
    unittest.main()
