#!/usr/bin/env python3
"""Measure the scoped report on a pinned consumer checkout on GitHub-hosted ARM."""
import argparse
from collections import Counter
from contextlib import contextmanager, nullcontext
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
import zipfile

TOOLS = Path.cwd() / 'tools'
sys.path[:0] = [str(TOOLS / 'scripts/worktree'), str(TOOLS / 'scripts/workflow'), str(TOOLS / 'lean-inspector')]
import ci_pr_lean
import lean_module_cache as cache
import native
import publication as public
from lean_module_shards import report_paths

# SHA256 of the sorted extracted_module_names (LF after each name) in the original current job.
CASES = {
    218: ('854c1eac3911ec9a2e0a4dfd5da2082a1a50b90a', 'dee7c04aa66268434d6f0eaf0038e180b85e3d0f112354d71e549b13b8c35132'),
    219: ('9ecf1146bd2c24d35006b7901810539f5bb0e84e', '3565d9c164ff06e58b7bc80725f8e2607c0ac111be54ea52fa30f13793a42dd3'),
    373: ('10e12f3e6aaba35d74ffe07bdd32586b50397dd2', 'b98310c285d4a9b42ff02534bf534508daf574e97cf8e43cc2a7e2718b2bfbe1'),
}
SCENARIOS = ('local', 'remote', 'partial', 'cold')
CONFIGS = [('lake', 1), ('direct', 1), ('direct', 2)]
HISTORICAL_SHA = 'a2d75f29ea362eb61e56ac2d3fc2c39ba13e1953'
BUDGETS = {218: (30, 60, 90, 180), 219: (30, 60, 90, 180), 373: (45, 90, 150, 300)}
ROOT = Path.cwd()
BUILD = ROOT / '.lake/build'
STATE = native.state(ROOT)
FILENAME = 'scoped-lean-report.json'


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_bytes())


def save(path, value):
    path.write_text(json.dumps(value, sort_keys=True) + '\n')


def names_hash(names):
    return hashlib.sha256(('\n'.join(sorted(names)) + '\n').encode()).hexdigest()


def pinned(scope):
    sha = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
    require(sha == CASES[scope][0], 'incorrect historical checkout ' + sha)
    pin = read(ROOT / 'Meta/tools-release.json')
    require((TOOLS / '.release-sha256').read_text().strip() == pin['sha256'], 'installed tools differ from pin')


def historical():
    return read(ROOT / 'Meta/tools-release.json')['source_sha'] == HISTORICAL_SHA


def prepare(area):
    # Split only the benchmark preparation. The host runs the normal writer
    # once around the same discovery, target graph and program verification.
    import build_inputs
    import scoped
    roots = scoped.parse_targets((area / 'targets').read_text())
    with tempfile.TemporaryDirectory(dir=area) as directory:
        temporary = Path(directory)
        entry = scoped.Entry(ROOT, temporary, temporary, driver='lake')
        entry.provision()
        scope, _ = entry.discover(roots, writer_owned=True)
        before = time.monotonic()
        common = list(build_inputs.FACET_PROGRAMS)
        extra = sorted(set(build_inputs.TOOLS) - set(common))
        require(extra == ['leanInspector/reportWorkspace'], 'report preparation targets changed')
        subprocess.run(entry.lake_workspace('--log-level=error', 'build', *common,
                       *scoped.preparation_targets(scope)), env=entry.environment, check=True)
        common_seconds = time.monotonic() - before
        reader = STATE / 'producer/bin/reportWorkspace'
        def stamp():
            if reader.is_file():
                info = reader.stat()
                return (info.st_ino, info.st_ctime_ns, info.st_size)
            return None
        before_reader = stamp()
        start = time.monotonic()
        subprocess.run(entry.lake_workspace('--log-level=info', 'build', *extra),
                       env=entry.environment, check=True)
        built = time.monotonic()
        after_reader = stamp()
        require(after_reader is not None, 'preparation did not produce reportWorkspace')
        build_inputs.prepare_server(environment=entry.environment)
        save(area / 'report-prepare.json', dict(common_target_seconds=common_seconds,
            extra_targets=extra, extra_build_seconds=built - start,
            workspace_readers_rebuilt=int(before_reader != after_reader),
            program_verifications=1, program_verification_seconds=time.monotonic() - built))


def plan(area, scope):
    pinned(scope)
    base = subprocess.check_output(['git', 'rev-parse', 'HEAD^1'], text=True).strip()
    changed = area / 'changed'
    subprocess.run([sys.executable, 'tools/scripts/workflow/ci_contract.py',
                    '--base', base, '--head', CASES[scope][0], '--output', changed], check=True)
    selection = ci_pr_lean.plan_scope(changed, base)
    roots = selection['targets']
    require(len(roots) == (28 if scope == 373 else 20) and not selection['programs'], 'scope roots differ')
    ci_pr_lean.write_paths(area / 'roots', [n.replace('.', '/') + '.lean' for n in roots])
    ci_pr_lean.write_paths(area / 'documents', selection['paths'])
    (area / 'targets').write_text(' '.join(roots) + '\n')
    save(area / 'plan.json', dict(selection, base=base))


def clear_report_state():
    # Producer/, Reg/, and the package build directories contain compiled products.
    for name in ('modules', 'judge-inputs', 'inputs', 'report-candidates'):
        path = STATE / name
        if path.exists():
            shutil.rmtree(path)
    for name in ('module-inputs.json', 'report-format'):
        (STATE / name).unlink(missing_ok=True)


def produce(area, output, env):
    roots = (area / 'targets').read_text().strip()
    subprocess.run(['make', 'lean-report-scoped', 'LEAN_TARGETS=' + roots],
                   env=dict(env, LEAN_REPORT=str(output / FILENAME),
                            STRATALINT_LEAN_REPORT_LOG_DIR=str(output / 'logs')), check=True)


def report_hashes(report):
    return {suffix: public.digest(public.member(report, suffix)) for suffix in public.SUFFIXES}


def semantic_digest(value):
    return hashlib.sha256(json.dumps(value, ensure_ascii=False, sort_keys=True).encode()).hexdigest()


def checked_members(scope, selection):
    names = sorted(row['module'] for row in selection['modules'])
    require(len(names) == len(set(names)) == scope and names_hash(names) == CASES[scope][1],
            'membership differs from historical current job')
    return names


def compiled_files(modules, selection):
    result = {}
    for row in selection['dependencies']:
        name = row['module']
        module = modules[name]
        path = BUILD / cache.inventory.compiler_path(name, module, 'lib/lean', 'olean')
        require(path.is_file(), 'missing compiler input ' + str(path))
        for suffix in ('', '.private', '.server'):
            part = Path(str(path) + suffix)
            if part.exists():
                result[str(part.relative_to(ROOT))] = public.digest(part)
    return result


def seed(area, scope):
    pinned(scope)
    clear_report_state()
    output = area / 'reference'
    output.mkdir()
    produce(area, output, dict(os.environ, STRATALINT_SCOPED_REPORT_DRIVER='lake'))
    report = output / FILENAME
    scope_data = read(output / 'logs/selected-modules.json')
    names = checked_members(scope, scope_data)
    work = read(output / 'logs/work.json')
    require(sorted(work['extracted_module_names']) == names and not work['compiled_modules'], 'Lake reference was not cold')
    provenance = read(public.member(report, '.provenance.json'))
    origins = provenance['module_origins']
    expected_origin = public.production_origin(ROOT, STATE / 'producer/bin/reportInspector')
    for name in names:
        require(all(origins[name][key] == value for key, value in expected_origin.items()),
                'reference provenance differs from compiled producer for ' + name)
    typed = sorted(n for n in names if origins[n]['input_projection']['inputs'])
    plain = sorted(set(names) - set(typed))
    require(typed and plain, 'fixed omissions require typed and ordinary modules')
    count = 19 if scope == 373 else 11
    omitted = sorted([typed[0], *plain[:count-1]])
    modules, targets = cache.checkout_targets(ROOT, kind='report', requested=names)
    compiler = compiled_files(modules, scope_data)
    save(area / 'compiled.json', compiler)
    semantic_origins = {n: {k:v for k,v in row.items() if k not in expected_origin}
                        for n,row in origins.items()}
    save(area / 'reference.json', dict(outputs=report_hashes(report), omitted=omitted, names=names,
        semantic_origins_sha256=semantic_digest(semantic_origins), source_inputs_sha256=semantic_digest(provenance['inputs']),
        production_origin=expected_origin))
    local = area / 'local'
    local.mkdir()
    for name in names:
        for path in report_paths(name):
            shutil.copy2(BUILD / path, local / path.name)
    for dirname in ('judge-inputs', 'report-candidates'):
        if (STATE / dirname).is_dir():
            shutil.copytree(STATE / dirname, local / dirname)
    for scenario, members in (('remote', names), ('partial', sorted(set(names)-set(omitted)))):
        directory = area / scenario
        directory.mkdir()
        fingerprint = cache.shard_fingerprint(cache.publication_mathlib(ROOT)[0], targets, members, 'report')
        descriptor = cache.pack_shard(ROOT, modules, members, directory / 'report.tar.gz', fingerprint, kind='report')
        index = dict(schema=cache.SCHEMA, kind='report', shards={'scope': descriptor},
                     targets={n: dict(key=targets[n]['key'], shard='scope') for n in members})
        save(directory / 'index.json', index)
        # Anchor the downloaded index independently in the producer's measurement directory.
        (area / (scenario + '.sha256')).write_text(public.digest(directory / 'index.json'))


def restore_remote(area, scenario, names, artifact):
    require(artifact.isdecimal() and int(artifact) > 0, 'missing immutable Actions artifact id')
    repo = os.environ['GITHUB_REPOSITORY']
    with tempfile.TemporaryDirectory(dir=area) as temporary:
        stage = Path(temporary)
        outer = stage / 'download.zip'
        with outer.open('wb') as stream:
            subprocess.run(['gh', 'api', f'repos/{repo}/actions/artifacts/{artifact}/zip'], stdout=stream, check=True)
        with zipfile.ZipFile(outer) as bundle:
            require(sorted(bundle.namelist()) == ['index.json', 'report.tar.gz'], 'unexpected artifact members')
            bundle.extractall(stage)
        require(public.digest(stage / 'index.json') == (area / (scenario + '.sha256')).read_text(), 'downloaded index changed')
        index = read(stage / 'index.json')
        modules, targets = cache.checkout_targets(ROOT, kind='report', requested=names)

        class DownloadedShard:
            def download(self, row, path):
                require(row == index['shards']['scope'], 'unregistered shard request')
                os.link(stage / 'report.tar.gz', path)

        options = {'report_candidates': True} if os.environ['STRATALINT_SCOPED_REPORT_DRIVER'] == 'direct' else {}
        hits = cache.restore_artifacts(ROOT, modules, targets, index, set(names), DownloadedShard(), BUILD, 'report',
                                       **options)
        return sorted(hits), outer.stat().st_size


@contextmanager
def guard_lake(area, env, direct):
    if not direct:
        yield env
        return
    prefix = subprocess.check_output(['lean', '--print-prefix'], text=True).strip()
    lake = Path(prefix) / 'bin/lake'
    guard = area / 'block'
    guard.mkdir(exist_ok=True)
    marker = guard / 'attempts'
    marker.unlink(missing_ok=True)
    shim = guard / 'lake'
    shim.write_text('#!/bin/sh\nprintf "%s\\n" "$*" >> "$BENCH_LAKE_MARKER"\nexit 97\n')
    shim.chmod(0o755)
    # Cover elan dispatch, direct toolchain paths, PATH lookup and explicit LAKE_BIN.
    # GitHub-hosted ephemeral runner owns this toolchain. Keep the original on its own filesystem.
    saved = lake.with_name('lake.scoped-benchmark-original')
    require(not saved.exists(), 'unexpected existing Lake backup')
    lake.rename(saved)
    try:
        lake.symlink_to(shim)
        guarded = dict(env, PATH=str(guard) + os.pathsep + env['PATH'], LAKE_BIN=str(shim), BENCH_LAKE_MARKER=str(marker))
        require(subprocess.run([lake, 'probe'], env=guarded).returncode == 97 and marker.is_file(), 'Lake guard probe failed')
        marker.unlink()
        yield guarded
        require(not marker.exists(), 'Lake invocation attempted during direct request')
    finally:
        lake.unlink(missing_ok=True)
        saved.rename(lake)


def request(area, output, scenario):
    manifest = read(area / 'reference.json')
    hits, transferred = [], 0
    if scenario in ('remote', 'partial'):
        hits, transferred = restore_remote(area, scenario, manifest['names'], os.environ['BENCH_ARTIFACT'])
    save(output / 'restored.json', dict(hits=hits, bytes=transferred))
    produce(area, output, os.environ)


def tree_rss(pid):
    children = {}
    resident = {}
    for path in Path('/proc').glob('[0-9]*/stat'):
        try:
            fields = path.read_text().rsplit(')', 1)[1].split()
            child = int(path.parent.name)
            children.setdefault(int(fields[1]), []).append(child)
            resident[child] = int(fields[21])
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue
    pending, count = [pid], 0
    while pending:
        child = pending.pop()
        pending.extend(children.get(child, ()))
        count += resident.get(child, 0)
    return count * os.sysconf('SC_PAGE_SIZE')


def memory_limit():
    line = next(line for line in Path('/proc/meminfo').read_text().splitlines() if line.startswith('MemTotal:'))
    limit = int(line.split()[1]) * 1024
    group = Path('/sys/fs/cgroup/memory.max')
    if group.is_file() and (bound := group.read_text().strip()).isdecimal():
        limit = min(limit, int(bound))
    return limit


def swap_pages():
    return {k:int(v) for k,v in (line.split() for line in Path('/proc/vmstat').read_text().splitlines())
            if k in ('pswpin', 'pswpout')}


def consumers(area, report):
    reports = area / 'reports'
    ci_pr_lean.write_paths(reports, [str(report)])
    args = ['--changed-paths-from', str(area / 'changed'), '--scoped-reports-from', str(reports)]
    commands = [[*ci_pr_lean.SCRIBE, 'content-check', '--scoped', '--report', str(report),
                 '--targets-from', str(area / 'roots'), '--paths-from', str(area / 'documents')],
                ['dotnet', ci_pr_lean.CLI, 'check-current', *args],
                ['dotnet', ci_pr_lean.CLI, 'check-delta', '--protected-base', read(area / 'plan.json')['base'], *args]]
    codes, verdicts = [], []
    for index, cmd in enumerate(commands):
        process = subprocess.run(cmd, env=dict(os.environ, DOTNET_GCConserveMemory='9'), stdout=subprocess.PIPE)
        sys.stdout.buffer.write(process.stdout)
        sys.stdout.flush()
        codes.append(process.returncode)
        if index == 0:
            verdicts.append(hashlib.sha256(process.stdout).hexdigest())
        else:
            records = [json.loads(line) for line in process.stdout.splitlines() if line.startswith(b'{"executed":')]
            require(len(records) == 1, 'admission command did not print its verdict')
            verdicts.append(semantic_digest(records[0]))
    require(codes[:2] == [0, 0] and codes[2] in (0, 3), 'consumer verdicts: ' + str(codes))
    return codes, verdicts


def trial(area, scope, repeat, scenario, driver, workers, evidence, cgroup_parent=None, launcher=None):
    manifest = read(area / 'reference.json')
    names = manifest['names']
    clear_report_state()
    if scenario == 'local':
        for name in names:
            for path in report_paths(name):
                (BUILD / path).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(area / 'local' / path.name, BUILD / path)
        for dirname in ('judge-inputs', 'report-candidates'):
            if (area / 'local' / dirname).is_dir():
                shutil.copytree(area / 'local' / dirname, STATE / dirname)
    with tempfile.TemporaryDirectory(dir=area) as temporary:
        output = Path(temporary)
        env = dict(os.environ, STRATALINT_SCOPED_REPORT_DRIVER='lake' if driver == 'historical' else driver,
                   STRATALINT_NATIVE_REPORT_WORKERS=str(workers),
                   BENCH_ARTIFACT=os.environ.get('BENCH_' + scenario.upper() + '_ID', ''))
        observation = nullcontext(None)
        if cgroup_parent:
            import request_cgroup
            observation = request_cgroup.sample(cgroup_parent)
        command = [sys.executable, __file__, 'request', '--area', area, '--output', output, '--scenario', scenario]
        with guard_lake(area, env, driver == 'direct') as env, observation as sample:
            before_swap = swap_pages()
            start = time.monotonic()
            if sample:
                process, pid = request_cgroup.launch(sample[0], launcher, command, env)
            else:
                process = subprocess.Popen(command, env=env)
                pid = process.pid
            with process:
                peak = tree_rss(pid)
                while process.poll() is None:
                    peak = max(peak, tree_rss(pid))
                    try:
                        process.wait(timeout=0.2)
                    except subprocess.TimeoutExpired:
                        pass
                elapsed = time.monotonic() - start
            after_swap = swap_pages()
            if sample:
                request_cgroup.finish(*sample, pid, process.returncode, start, elapsed, before_swap, after_swap, swap_pages)
                if process.returncode:
                    print(json.dumps(sample[1], sort_keys=True), file=sys.stderr, flush=True)
            require(process.returncode == 0, 'scoped request failed: ' + str(process.returncode))
        work = read(output / 'logs/work.json')
        checked_members(scope, read(output / 'logs/selected-modules.json'))
        actions = [json.loads(line) for line in (output / 'logs/module-work.jsonl').read_text().splitlines()]
        expected = {'cold':names, 'partial':manifest['omitted'], 'local':[], 'remote':[]}[scenario]
        extracted = Counter(row['module'] for row in actions if row['operation'] == 'extract')
        discoveries = [r['module'] for r in actions if r['operation'] == 'discover']
        require(extracted == Counter(expected) and work['extracted_module_names'] == expected, 'unexpected extraction')
        require(driver != 'direct' or expected or not discoveries, 'direct cache hit performed classification')
        require(work['compiled_modules'] == 0 and not work['compiled_module_names'], 'unexpected compiler work')
        restored = read(output / 'restored.json')
        hits = sorted(set(names) - set(expected)) if scenario in ('remote', 'partial') else []
        require(restored['hits'] == hits and bool(restored['bytes']) == bool(hits), 'incorrect remote restoration')
        report = output / FILENAME
        checks = report_hashes(report)
        require(checks == manifest['outputs'], 'reference report, materials, attestation or provenance differs')
        codes, verdicts = consumers(area, report)
        consumer_seconds = time.monotonic() - start
        preparation_seconds = float((area / 'build-finish').read_text()) - float((area / 'build-start').read_text())
        compiler = read(area / 'compiled.json')
        require(all(public.digest(ROOT / p) == digest for p,digest in compiler.items()), 'compiler inputs changed')
        require(peak > 0, 'process tree sampled no resident memory')
        extra = None if historical() else read(area / 'report-prepare.json')
        request_charge = extra['extra_build_seconds'] + extra['program_verification_seconds'] if driver == 'direct' else 0
        result = dict(scope=scope, snapshot=CASES[scope][0], round=repeat, scenario=scenario, driver=driver,
                      workers=workers, seconds=elapsed, through_consumers_seconds=consumer_seconds,
                      added_report_preparation=extra, charged_seconds=elapsed + request_charge,
                      compiler_preparation_seconds=preparation_seconds,
                      preparation_and_request_through_consumers_seconds=preparation_seconds + consumer_seconds,
                      peak_tree_rss_bytes=peak, memory_limit_bytes=memory_limit(), rss_sampling_seconds=0.2, swap_pages={k:v-before_swap[k] for k,v in after_swap.items()},
                      restored=len(hits), download_bytes=restored['bytes'], artifact_id=env['BENCH_ARTIFACT'],
                      semantic_origins_sha256=manifest['semantic_origins_sha256'],
                      source_inputs_sha256=manifest['source_inputs_sha256'], production_origin=manifest['production_origin'],
                      extracted=expected, classified=discoveries, compiled_modules=work['compiled_modules'], outputs=checks,
                      consumers=codes, verdicts=verdicts, input_scope_hash=CASES[scope][1], pin=read(ROOT/'Meta/tools-release.json'),
                      compiled_sha256=public.digest(area / 'compiled.json'), image=os.environ.get('ImageVersion'),
                      run=os.environ['GITHUB_RUN_ID'], integration=os.environ['GITHUB_SHA'])
        if sample:
            result['request_cgroup'] = sample[1]
            request_cgroup.attributed(result)
        save(evidence / f'{scope}-{repeat}-{scenario}-{driver}-{workers}.json', result)
        print(json.dumps({k:result[k] for k in ('scope','round','driver','workers','scenario','seconds','peak_tree_rss_bytes')}),
              flush=True)


def rounds(area, scope, repeat, evidence, cgroup_parent=None):
    pinned(scope)
    require(platform.machine() == 'aarch64' and os.environ['RUNNER_ARCH'] == 'ARM64', 'hosted ARM runner required')
    evidence.mkdir(exist_ok=True)
    order = list(SCENARIOS)
    order = order[repeat % 4:] + order[:repeat % 4]
    configs = [('historical', 1)] if historical() else CONFIGS
    with tempfile.TemporaryDirectory(dir=area) if cgroup_parent else nullcontext(None) as tmp:
        launcher = None
        if tmp:
            launcher = Path(tmp).resolve() / 'cgroup-launch'
            subprocess.run(['cc', '-O2', '-Wall', '-Werror', Path(__file__).with_name('cgroup_launch.c'),
                            '-o', launcher], check=True)
        for i, scenario in enumerate(order):
            shift = (repeat + i) % len(configs)
            for driver, workers in configs[shift:] + configs[:shift]:
                trial(area, scope, repeat, scenario, driver, workers, evidence, cgroup_parent, launcher)


def select(candidates, budget):
    eligible = [c for c in candidates if c['driver']=='direct' and c['memory_within_limit'] and c['swap_free']]
    best = min((c['median_seconds'] for c in eligible), default=float('inf'))
    qualified = [c for c in eligible if c['median_seconds'] <= min(budget, best * 1.05)]
    return min(qualified, key=lambda c:c['workers']) if qualified else None


def summarize(evidence, output, request_groups=False):
    rows = [read(p) for p in evidence.glob('*/*.json')]
    configs = [('historical', 1), *CONFIGS]
    require(len(rows) == len(CASES)*len(SCENARIOS)*len(configs)*5, 'incomplete evidence set')
    if request_groups:
        import request_cgroup
        require(all('request_cgroup' in row for row in rows), 'incomplete request cgroup evidence')
        request_cgroup.validate_set(rows)
    summary = []
    for scope in CASES:
        group = [row for row in rows if row['scope'] == scope]
        for r in range(5):
            repetition = [row for row in group if row['round'] == r]
            for key in ('consumers','verdicts','snapshot','run','integration','image','input_scope_hash','compiled_sha256',
                        'semantic_origins_sha256','source_inputs_sha256'):
                require(len({json.dumps(row[key], sort_keys=True) for row in repetition}) == 1, f'inconsistent {key} in round {r}')
            for old in (True, False):
                same_release = [row for row in repetition if (row['driver'] == 'historical') == old]
                require(all((row['pin']['source_sha'] == HISTORICAL_SHA) == old for row in same_release),
                        'wrong tools pin for comparison')
                for key in ('outputs','verdicts','pin','production_origin','added_report_preparation'):
                    require(len({json.dumps(row[key], sort_keys=True) for row in same_release}) == 1,
                            f'inconsistent {key} for one tools release in round {r}')
            for suffix in ('', '.sha256', '.materials.zip', '.input.attestation'):
                require(len({row['outputs'][suffix] for row in repetition}) == 1,
                        'historical and candidate report content differs: ' + suffix)
        partial = {tuple(row['extracted']) for row in group if row['scenario'] == 'partial'}
        require(len(partial) == 1 and len(next(iter(partial))) == (19 if scope == 373 else 11),
                'partial cache omitted a different set of modules between rounds')
        for scenario, budget in zip(SCENARIOS, BUDGETS[scope], strict=True):
            candidates = []
            attributed = []
            for driver, workers in configs:
                sample = [r for r in group if (r['scenario'],r['driver'],r['workers']) == (scenario,driver,workers)]
                require(sorted(r['round'] for r in sample) == list(range(5)), 'missing or duplicate round')
                median = statistics.median(r['charged_seconds'] for r in sample)
                candidates.append(dict(driver=driver, workers=workers, median_seconds=median,
                                       median_request_seconds=statistics.median(r['seconds'] for r in sample),
                                       peak_tree_rss_bytes=max(r['peak_tree_rss_bytes'] for r in sample),
                                       memory_within_limit=all(r['peak_tree_rss_bytes'] <= r['memory_limit_bytes'] for r in sample),
                                       swap_free=all(not any(r['swap_pages'].values()) for r in sample)))
                if request_groups:
                    attributed.append(dict(candidates[-1], swap_free=all(request_cgroup.attributed(r) for r in sample)))
            result = dict(scope=scope, scenario=scenario, budget=budget, candidates=candidates, selected=select(candidates, budget))
            if request_groups:
                result['request_cgroup'] = dict(candidates=attributed, selected=select(attributed, budget))
            summary.append(result)
    save(output, summary)
    print(json.dumps(summary, indent=2))
    verdicts = [s['request_cgroup'] for s in summary] if request_groups else summary
    require(all(s['selected'] for s in verdicts), 'one or more ARM medians missed the acceptance budget')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subs = parser.add_subparsers(dest='command', required=True)
    for name in ('plan', 'prepare', 'seed', 'round', 'request', 'summary'):
        p = subs.add_parser(name)
        if name != 'summary':
            p.add_argument('--area', required=True, type=Path)
        if name in ('plan', 'seed', 'round'):
            p.add_argument('--scope', required=True, type=int, choices=CASES)
        if name in ('summary', 'round'):
            p.add_argument('--evidence', required=True, type=Path)
        if name in ('request','summary'):
            p.add_argument('--output', required=True, type=Path)
        if name == 'request':
            p.add_argument('--scenario', required=True, choices=SCENARIOS)
        if name == 'summary':
            p.add_argument('--request-cgroup', action='store_true', help='require complete prospective cgroup evidence')
        if name == 'round':
            p.add_argument('--cgroup-parent', type=Path, help='delegated parent of the observer and request leaves')
            p.add_argument('--repeat', required=True, choices=range(5), type=int)
    args = parser.parse_args()
    if args.command == 'summary':
        summarize(args.evidence, args.output, args.request_cgroup)
    elif args.command == 'plan':
        plan(args.area, args.scope)
    elif args.command == 'prepare':
        prepare(args.area)
    elif args.command == 'seed':
        seed(args.area, args.scope)
    elif args.command == 'request':
        request(args.area, args.output, args.scenario)
    else:
        rounds(args.area, args.scope, args.repeat, args.evidence, args.cgroup_parent)


if __name__ == '__main__':
    main()
