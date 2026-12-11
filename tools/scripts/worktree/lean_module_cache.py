"""Look up ordinary Lake compiler artifacts for a pinned paper source."""
import argparse
from dataclasses import dataclass
from graphlib import TopologicalSorter
import json
import os
from pathlib import Path
import tomllib

import lean_artifact_inventory as inventory
import lean_compile_layers as compiler
from lean_cache import binary_platform, resolved_mathlib, seed_partitions
from lean_generation_plan import digest, file_digest, module_settings


OMEGA_CHECKS = Path('src/OmegaChecks')


def namespace(name):
    return name.partition('.')[0]


def omega_enabled(root):
    return (root / OMEGA_CHECKS / 'strict_lake.py').is_file()


def compiler_environment(root):
    if any(os.environ.get(name) for name in ('LEAN_PATH', 'LEAN_SRC_PATH', 'LEAN_SYSROOT', 'LEAN_OPTS')):
        raise ValueError('compiler paths or options overridden outside the Lake project')
    return [(root / 'lean-toolchain').read_text().strip(), sorted(seed_partitions(root)),
                   os.environ.get('ELAN_TOOLCHAIN', '')]


@dataclass(frozen=True)
class PackageInputs:
    toolchain_only: str
    mathlib: str
    complete: str


def dependency_inputs(root, directory, config):
    manifest = root / directory / 'lake-manifest.json'
    lock = json.loads(manifest.read_bytes()) if manifest.is_file() else {}
    packages = sorted(lock.pop('packages', []), key=lambda row: row['name'])
    if len(packages) != len({row['name'] for row in packages}):
        raise ValueError(f'duplicate package in {manifest}')
    requirements = config.get('require', [])
    # The host adapter assigns Omega product modules to these libraries. Its
    # receipt binds the package to the published source used by the workspace.
    receipt = root / 'Meta/omegamath-release.json'
    omega = next((row for row in packages if row['name'] == 'omegamath'), {})
    repository = 'the-omega-institute/omegamath'
    source = omega.get('rev')
    url = 'https://github.com/' + repository
    certified = False
    if (source and omega.get('type') == 'git' and omega.get('url', '').removesuffix('.git') == url
            and not omega.get('subDir') and receipt.is_file() and (root / 'src/D5Checks/host_lake.py').is_file()):
        published = json.loads(receipt.read_bytes())
        certified = published.get('repository') == repository and published.get('source') == source
    def selection(rows, required):
        return digest([lock, rows, required])
    # Keep the topology and options of local workspace packages even when the
    # module only imports core or other source-keyed project modules.
    plain = selection([row for row in packages if row.get('type') == 'path'],
                      [r for r in requirements if r.get('path')])
    complete = selection(packages, requirements)
    mathlib = complete
    if certified and all(set(r) <= {'name', 'git', 'rev', 'scope'} and r.get('git', url).removesuffix('.git') == url
                          for r in requirements if r['name'] == 'omegamath'):
        mathlib = selection([r for r in packages if r['name'] != 'omegamath'],
                            [r for r in requirements if r['name'] != 'omegamath'])
    return PackageInputs(plain, mathlib, complete)


MATHLIB_LIBRARIES = {'Mathlib', 'Archive', 'Counterexamples', 'Batteries', 'Qq', 'Aesop',
                     'ProofWidgets', 'ImportGraph', 'LeanSearchClient', 'Plausible', 'Cli'}


PAPER_EXTERNAL_LIBRARIES = MATHLIB_LIBRARIES | {'Init', 'Lean', 'Std', 'Lake'}


def module_dependency_key(settings, imports, pins, *, native):
    # Compiler flags, custom dependencies and native plugins may load package
    # code without an import. Preserve the whole resolved environment for them.
    scopes = [settings, *settings.get('lean_lib', []), *settings.get('lean_exe', [])]
    ordinary = {'name', 'version', 'srcDir', 'buildDir', 'packagesDir', 'leanOptions', 'weakLeanArgs',
                'lean_lib', 'lean_exe', 'root'}
    if native or any(set(scope) - ordinary or scope.get('weakLeanArgs', []) not in ([], ['-j1']) for scope in scopes):
        return pins.complete
    families = {namespace(name) for name in imports} - {'Init', 'Lean', 'Std', 'Lake'}
    if not families:
        return pins.toolchain_only
    # Mathlib publishes Archive and Counterexamples from its own Lake package.
    # Its other upstream libraries retain all non-Omega requirements, including
    # inherited dependencies and any configuration overrides in this workspace.
    return pins.mathlib if families <= MATHLIB_LIBRARIES else pins.complete


def compiler_rows(root, modules, graph, external, omega_inputs, directories, environment):
    configs = {}
    pins = {}
    for package in {modules[n].package for n in graph}:
        directory = directories[package]
        path = root / directory
        dsl = path / 'lakefile.lean'
        if dsl.is_file():
            config = {'lakefile.lean': file_digest(dsl)}
        else:
            config = tomllib.loads((path / 'lakefile.toml').read_text())
        pins[package] = dependency_inputs(root, directory, config)
        configs[package] = {k: v for k, v in config.items() if k != 'require'}

    targets = {}
    for name in TopologicalSorter(graph).static_order():
        module = modules[name]
        dependencies = sorted(graph[name])
        source = file_digest(root / module.source)
        settings = module_settings(configs[module.package], name)
        # Overlay construction and plugin targets have additional dependencies
        # outside the ordinary source header.
        pin = module_dependency_key(settings, external[name], pins[module.package],
                                    native=module.plugin_input or name in omega_inputs)
        inputs = [environment, module.package, pin, str(module.source), str(module.build),
                  digest(settings), source, [(d, targets[d]['key']) for d in dependencies]]
        if module.plugin_input:
            inputs.append(['Lake plugin native outputs', binary_platform(),
                           sorted(str(p) for p in inventory.plugin_outputs(name, module))])
        if name in omega_inputs:
            inputs.extend(omega_inputs[name])
        key = digest(inputs)
        targets[name] = {'key': key, 'deps': dependencies}
    return targets


def paper_compiler_inputs(root, requested, environment):
    """Return lookup keys for portable Lake outputs in a publisher's environment.

    Only ordinary source packages participate. An unknown external import
    or an Omega overlay leaves that branch to the paper's actual Lake build.
    This query neither installs artifacts nor changes the publishing platform.
    """
    local = compiler_environment(root)
    revision = resolved_mathlib(root)
    if (not isinstance(environment, (list, tuple)) or len(environment) != 3
            or environment[0] != local[0] or environment[2] != local[2]
            or not isinstance(environment[1], list) or not environment[1]
            or not all(isinstance(part, str) and part.startswith(revision + "/")
                       for part in environment[1]) or omega_enabled(root)):
        return {}
    modules = inventory.ordinary_workspace_modules(root)
    external = {}
    graph = compiler.scoped_imports(root, modules, set(requested) & modules.keys(), external=external)
    ordinary = {}
    for name in TopologicalSorter(graph).static_order():
        if (graph[name] <= ordinary.keys()
                and all(namespace(dep) in PAPER_EXTERNAL_LIBRARIES for dep in external[name])):
            ordinary[name] = graph[name]
    directories = {"trureturing": Path("."), "reg": Path("Reg")}
    return compiler_rows(root, modules, ordinary, external, {}, directories, environment)


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--repository', type=Path, default=Path.cwd())
    commands = parser.add_subparsers(dest='command', required=True)
    paper = commands.add_parser('paper-inputs', help='compute ordinary Lake lookup keys from the fixed source')
    paper.add_argument('--environment', type=json.loads, required=True)
    paper.add_argument('modules', nargs='+')
    args = parser.parse_args()
    result = paper_compiler_inputs(args.repository.resolve(), args.modules, args.environment)
    print(json.dumps(result, sort_keys=True))


if __name__ == '__main__':
    run()
