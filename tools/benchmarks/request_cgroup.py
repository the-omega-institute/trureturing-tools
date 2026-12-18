"""Observe one request in a fresh leaf of an already delegated cgroup v2 domain."""
from contextlib import contextmanager
import math
import os
from pathlib import Path
import re
import subprocess
import time
import uuid


MOUNT = Path('/sys/fs/cgroup')
PAGING = ('pswpin', 'pswpout')
OPTIONAL = ('zswpin', 'zswpout', 'zswpwb', 'swpin_zero', 'swpout_zero')
OOM = ('oom', 'oom_kill', 'oom_group_kill')
PRESSURE = ('some', 'full')
# Sibling leaves inherit the same ancestors. Check the controls of each leaf too.
CONTROLS = ('cgroup.type', 'cgroup.controllers', 'cpu.max', 'cpu.max.burst', 'cpu.weight',
            'cpu.idle', 'cpu.uclamp.min', 'cpu.uclamp.max', 'cpuset.cpus.effective',
            'cpuset.mems.effective', 'cpuset.cpus.partition', 'io.max', 'io.weight',
            'io.latency', 'memory.min', 'memory.low', 'memory.high', 'memory.max',
            'memory.oom.group', 'memory.swap.high', 'memory.swap.max', 'memory.zswap.max',
            'memory.zswap.writeback', 'pids.max', 'rdma.max', 'misc.max')


def require(ok, message):
    if not ok:
        raise ValueError(message)


def counters(path):
    return {k: int(v) for k, v in (line.split() for line in path.read_text().splitlines())}


def controls(group):
    files = sorted(set(CONTROLS) | {p.name for p in group.glob('hugetlb.*.max')})
    return {name: (group / name).read_text().strip() for name in files if (group / name).is_file()}


def ancestor_controls(parent):
    result = {}
    while True:
        result[str(parent.relative_to(MOUNT))] = controls(parent)
        if parent == MOUNT:
            return result
        parent = parent.parent


def snapshot(group):
    stats = counters(group / 'memory.stat')
    events = counters(group / 'memory.events')
    pressure = {}
    for line in (group / 'memory.pressure').read_text().splitlines():
        kind, *values = line.split()
        pressure[kind] = int(dict(v.split('=') for v in values)['total'])
    return dict(populated=counters(group / 'cgroup.events')['populated'],
                memory_peak=int((group / 'memory.peak').read_text()),
                swap_peak=int((group / 'memory.swap.peak').read_text()),
                paging={k: stats[k] for k in PAGING},
                optional={k: stats[k] for k in OPTIONAL if k in stats},
                pressure_us={k: pressure[k] for k in PRESSURE},
                oom={k: events[k] for k in OOM if k in events})


def wait_empty(group, timeout=10):
    deadline = time.monotonic() + timeout
    while counters(group / 'cgroup.events')['populated']:
        if time.monotonic() >= deadline:
            raise TimeoutError(f'request descendants still live in {group}')
        time.sleep(0.01)


def natural(value):
    return type(value) is int and value >= 0


def check_snapshot(data, *, initial):
    for key in ('populated', 'memory_peak', 'swap_peak'):
        require(natural(data[key]), 'invalid cgroup ' + key)
    for key, names in [('paging', PAGING), ('pressure_us', PRESSURE), ('oom', OOM[:2]), ('optional', ())]:
        values = data[key]
        require(isinstance(values, dict) and set(names) <= values.keys()
                and all(natural(v) for v in values.values()), 'invalid cgroup ' + key)
        if initial:
            require(not any(values.values()), 'cgroup was already used')
    require(data['populated'] == 0, 'incomplete cgroup lifetime')
    if initial:
        require(data['memory_peak'] == data['swap_peak'] == 0, 'cgroup has a previous charge')
    else:
        require(data['memory_peak'] > 0, 'request produced no memory charge')


@contextmanager
def sample(parent):
    parent = parent.resolve(strict=True)
    path = next(line[3:] for line in Path('/proc/self/cgroup').read_text().splitlines() if line.startswith('0::'))
    observer = (MOUNT / path.lstrip('/')).resolve(strict=True)
    require(parent.is_relative_to(MOUNT) and observer.parent == parent, 'observer must be a sibling in the delegated domain')
    require(os.getuid() == os.geteuid() != 0, 'original unprivileged runner UID required')
    require('memory' in (parent / 'cgroup.subtree_control').read_text().split(), 'memory accounting is not delegated')
    group = parent / ('report-' + uuid.uuid4().hex)
    group.mkdir()
    try:
        settings = controls(group)
        require(settings == controls(observer) and settings['cgroup.type'] == 'domain',
                'observer and request have different resource settings')
        before = snapshot(group)
        check_snapshot(before, initial=True)
        data = dict(schema=1, uid=os.getuid(), kernel=os.uname().release,
                    boot=Path('/proc/sys/kernel/random/boot_id').read_text().strip(),
                    parent=str(parent.relative_to(MOUNT)), observer=observer.name, name=group.name,
                    inode=group.stat().st_ino, controls=settings, ancestors=ancestor_controls(parent), before=before)
        yield group, data
    finally:
        if counters(group / 'cgroup.events')['populated']:
            (group / 'cgroup.kill').write_text('1')
            wait_empty(group)
        group.rmdir()


def launch(group, binary, command, env):
    """Clone the request directly into the leaf. Return its real PID for RSS sampling."""
    reader, writer = os.pipe()
    with os.fdopen(reader) as announcement:
        try:
            group_fd = os.open(group, os.O_RDONLY | os.O_DIRECTORY)
            try:
                process = subprocess.Popen([binary, str(group_fd), str(writer), *command],
                                           env=env, pass_fds=(group_fd, writer))
            finally:
                os.close(group_fd)
        finally:
            os.close(writer)
        pid = announcement.readline().strip()
        if not pid:
            raise RuntimeError(f'atomic request placement failed (launcher exit {process.wait()})')
        return process, int(pid)


def finish(group, data, pid, status, start, elapsed, vm_before, vm_command_end, read_vm):
    wait_empty(group)
    data.update(pid=pid, status=status, start_monotonic=start, command_seconds=elapsed,
                after=snapshot(group), lifetime_seconds=time.monotonic() - start,
                vm_before=vm_before, vm_command_end=vm_command_end, vm_end=read_vm())
    require(data['controls'] == controls(group) == controls(group.parent / data['observer'])
            and data['ancestors'] == ancestor_controls(group.parent),
            'resource settings changed during request')


def attributed(row):
    """Validate the complete lifetime before applying the prospective swap criterion."""
    data = row['request_cgroup']
    require(data['schema'] == 1 and data['status'] == 0, 'incompatible or failed cgroup sample')
    require(all(natural(data[k]) and data[k] > 0 for k in ('pid', 'uid', 'inode')), 'invalid request identity')
    require(data['kernel'] and data['observer'] and isinstance(data['parent'], str)
            and re.fullmatch(r'report-[0-9a-f]{32}', data['name'])
            and str(uuid.UUID(data['boot'])) == data['boot'], 'missing cgroup identity')
    require(data['controls']['cgroup.type'] == 'domain' and 'memory.max' in data['controls'],
            'missing effective memory configuration')
    parent = Path(data['parent'])
    require(not parent.is_absolute() and '..' not in parent.parts and
            set(data['ancestors']) == {str(p) for p in (parent, *parent.parents)}, 'incomplete hierarchy')
    require(all(math.isfinite(data[k]) and data[k] > 0 for k in ('start_monotonic', 'command_seconds', 'lifetime_seconds'))
            and data['lifetime_seconds'] >= data['command_seconds'] == row['seconds'], 'invalid request interval')
    before, after = data['before'], data['after']
    check_snapshot(before, initial=True)
    check_snapshot(after, initial=False)
    for key in ('paging', 'optional', 'oom', 'pressure_us'):
        require(before[key].keys() == after[key].keys(), 'kernel counters changed: ' + key)
    vm_start, vm_command, vm_end = (data[k] for k in ('vm_before', 'vm_command_end', 'vm_end'))
    for values in (row['swap_pages'], vm_start, vm_command, vm_end):
        require(set(values) == set(PAGING) and all(natural(v) for v in values.values()), 'missing VM swap counters')
    for key in PAGING:
        require(vm_start[key] <= vm_command[key] <= vm_end[key] and
                vm_command[key] - vm_start[key] == row['swap_pages'][key], 'inconsistent whole-VM counters')
    if vm_start == vm_end:
        return True
    return (vm_end['pswpout'] == vm_start['pswpout'] and after['swap_peak'] == 0 and
            not any(v for k in ('paging', 'optional', 'oom') for v in after[k].values()))


def validate_set(rows):
    require(len({(row['run'], row['integration']) for row in rows}) == 1, 'mixed ARM runs')
    seen = set()
    per_runner = {}
    for row in rows:
        attributed(row)
        data = row['request_cgroup']
        identity = (data['boot'], data['name'])
        require(identity not in seen, 'reused request cgroup')
        seen.add(identity)
        runner = row['scope'], row['round']
        config = [data[k] for k in ('kernel', 'boot', 'uid', 'parent', 'observer', 'controls', 'ancestors')]
        config += [sorted(data['before'][k]) for k in ('optional', 'oom')]
        require(per_runner.setdefault(runner, config) == config, 'inconsistent request accounting in one ARM job')
