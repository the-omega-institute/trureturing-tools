"""Check the prepared report programs independently of report ZIP compatibility."""
from contextlib import ExitStack, contextmanager
import os
from pathlib import Path
import struct
import subprocess
import tempfile

import materials
import report_trace
import report_workspace


PROGRAMS = {
    'reportWorkspace': 'ReportWorkspace',
    'reportInspector': 'Inspector',
    'inputDiscovery': 'LeanInformationAudit.Contract.InputDiscovery',
}
SOURCES = Path('tools/lean-inspector')
BUILD = Path('.lake/build/lean-inspector/producer')
MEMO = BUILD / 'report-program-hashes.json'
PREPARE = 'run make lean-report-prepare with the selected LEAN_TARGETS first'


def bootstrap_hash(data):
    """Lean 4.35 MurmurHash64A (seed 11), wrapped in Lake.Hash.ofByteArray.

    Only the small workspace reader needs this bootstrap. The checked reader
    hashes larger files through the native runtime.
    """
    multiplier = 0xc6a4a7935bd1e995
    mask = (1 << 64) - 1
    end = len(data) & ~7
    result = 11 ^ ((len(data) * multiplier) & mask)
    for (word,) in struct.iter_unpack('<Q', memoryview(data)[:end]):
        word = (word * multiplier) & mask
        word = ((word ^ (word >> 47)) * multiplier) & mask
        result = ((result ^ word) * multiplier) & mask
    if end != len(data):
        result = ((result ^ int.from_bytes(data[end:], 'little')) * multiplier) & mask
    result = ((result ^ (result >> 47)) * multiplier) & mask
    return report_trace.trace_hash([f'{result ^ (result >> 47):016x}'])


class ProgramInputs:
    def __init__(self, root):
        self.root = root
        self.stamps = {}
        self.hashes = {}
        try:
            memo = materials.read_json((root / MEMO).read_bytes())
            self.memo = memo if isinstance(memo, dict) else {}
        except (OSError, ValueError):
            self.memo = {}

    def track(self, path, *, optional=False):
        try:
            stamp = report_trace.file_stamp(path)
        except FileNotFoundError:
            if not optional:
                raise
            stamp = None
        if self.stamps.setdefault(path, stamp) != stamp:
            raise ValueError(f'program input changed during the request: {path}')
        return stamp

    def metadata(self, path, *, compiler=False):
        self.track(path)
        return report_trace.read_metadata(path, compiler=compiler)

    def executable(self, name):
        return self.root / BUILD / 'bin' / name

    def executable_metadata(self, path):
        if not path.is_file() or not os.access(path, os.X_OK):
            raise ValueError(f'missing or non-executable program: {path}')
        trace = self.metadata(path.with_name(path.name + '.trace'))
        digest = trace['outputs']
        sidecar = path.with_name(path.name + '.hash')
        self.track(sidecar)
        if not report_trace.is_hash(digest) or sidecar.read_bytes() != digest.encode('ascii'):
            raise ValueError(f'invalid program trace: {path}')
        return trace

    def bootstrap(self):
        path = self.executable('reportWorkspace')
        self.track(path)
        native = self.executable_metadata(path)
        if bootstrap_hash(path.read_bytes()) != native['outputs']:
            raise ValueError(f'program bytes differ from their Lake trace: {path}')
        self.track(path)
        return path, native

    def check_link(self, config, metadata, traces):
        lean, platform = config['tail'][:2]
        objects = []
        captions = {}
        for name, c_file, object_file, args_label, args_hash in config['objects']:
            c_caption = self.native_caption(c_file, captions)
            object_caption = self.native_caption(object_file, captions)
            object_file = Path(os.path.abspath(object_file))
            module = self.metadata(Path(traces.workspace.olean_for(name)).with_suffix('.trace'),
                                   compiler=True)
            output = module['outputs'].get('c')
            if not isinstance(output, str) or not output.endswith('.c') or not report_trace.is_hash(output[:-2]):
                raise ValueError(f'missing Lean C output descriptor for {name}')
            obj = self.metadata(object_file.with_name(object_file.name + '.trace'))
            expected = [[name + ':c', [[c_caption, output[:-2]], lean]],
                        lean, [args_label, args_hash], platform]
            digest = obj['outputs']
            if (obj['depHash'] != report_trace.input_hash(expected)
                    or (not obj['synthetic'] and not report_trace.matching_tree(obj['inputs'], expected, captions))
                    or not isinstance(digest, str) or not digest.endswith('.o')
                    or not report_trace.is_hash(digest[:-2])):
                raise ValueError(f'stale native object trace for {name}')
            objects.append([object_caption, digest[:-2]])
        expected = [[config['root'] + ':linkInfo',
                     [['Module.moreLinkObjs', objects], ['Module.moreLinkLibs', report_trace.NIL],
                      config['link']]], config['exe'], *config['tail']]
        if (metadata['depHash'] != report_trace.input_hash(expected)
                or (not metadata['synthetic'] and not report_trace.matching_tree(metadata['inputs'], expected, captions))):
            raise ValueError(f"stale native link trace for {config['root']}")

    def native_caption(self, path, captions):
        path = Path(path).absolute()
        normalized = Path(os.path.normpath(path))
        if not normalized.is_relative_to(self.root):
            raise ValueError(f'native program input outside prepared workspace: {path}')
        relative = normalized.relative_to(self.root).as_posix()
        # Lake retains the selected package's literal buildDir in native trace captions.
        if path != normalized and path.is_relative_to(self.root):
            captions[relative] = path.relative_to(self.root).as_posix()
        return relative

    def verify_program(self, name, workspace, traces, metadata=None):
        path = self.executable(name)
        root = PROGRAMS[name]
        imports = {}

        def collect(name):
            for dep, *_ in traces.inputs[name].imports:
                if dep not in imports:
                    collect(dep)
                    imports[dep] = None

        collect(root)
        expected_source = self.root / SOURCES / (root.replace('.', '/') + '.lean')
        if traces.inputs[root].source != expected_source.resolve():
            raise ValueError(f'unexpected executable source for {name}')
        config = workspace._query('native-config', name, list(imports))
        if config['root'] != root or Path(config['file']).resolve() != path.resolve():
            raise ValueError(f'unexpected executable target for {name}')
        if metadata is None:
            metadata = self.executable_metadata(path)
        self.check_link(config, metadata, traces)
        if name == 'reportWorkspace':
            return
        expected = metadata['outputs']
        record = [list(self.track(path)), expected]
        if self.memo.get(name) != record and traces.file_hash(path) != expected:
            raise ValueError(f'program bytes differ from their Lake trace: {path}')
        self.track(path)
        self.hashes[name] = record

    def verify_current(self):
        for path, stamp in self.stamps.items():
            self.track(path, optional=stamp is None)

    def remember(self):
        target = self.root / MEMO
        with tempfile.NamedTemporaryFile(dir=target.parent, prefix=target.name + '.', delete=False) as stream:
            temporary = Path(stream.name)
            try:
                stream.write(materials.canonical_json(self.hashes))
                stream.close()
                os.replace(temporary, target)
            finally:
                temporary.unlink(missing_ok=True)


@contextmanager
def checked_workspace(root, *, environment=None, record=False):
    """Yield a current reader under the caller's existing compiler cache guard."""
    root = Path(root).resolve()
    verifier = ProgramInputs(root)
    try:
        verifier.track(root / 'lean-toolchain')
        reader, metadata = verifier.bootstrap()
    except (OSError, ValueError, RecursionError) as error:
        raise ValueError(f'{error}; {PREPARE}') from error
    with ExitStack() as stack:
        try:
            workspace = stack.enter_context(
                report_workspace.open_workspace(root, environment=environment, reader=reader))
            traces = report_trace.ReportTraces(root, workspace)
            def verify_programs():
                traces.verify_current()
                verifier.verify_current()

            configs, overrides = workspace._query('configuration-files')
            for path in configs:
                verifier.track(Path(path))
            verifier.track(Path(overrides), optional=True)
            workspace.verify_programs = verify_programs
            traces.prepare(PROGRAMS.values())
            for name in PROGRAMS:
                verifier.verify_program(name, workspace, traces, metadata if name == 'reportWorkspace' else None)
            verify_programs()
            if record:
                verifier.remember()
        except (OSError, ValueError, KeyError, TypeError, AttributeError, RecursionError,
                subprocess.CalledProcessError) as error:
            raise ValueError(f'{error}; {PREPARE}') from error
        yield workspace


def record_prepared(root, *, environment=None):
    """Memoize the verified executable file identities after explicit preparation."""
    with checked_workspace(root, environment=environment, record=True):
        pass
