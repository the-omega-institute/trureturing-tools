"""Build and transfer disjoint compiler layers for a single checked-out source commit."""

import argparse
from collections import defaultdict
from contextlib import nullcontext
from dataclasses import dataclass
from functools import partial
from graphlib import TopologicalSorter
import gzip
import hashlib
import io
from itertools import batched
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

from lean_artifact_inventory import (
    PROJECT_BUILD, REG_INSPECTOR, build_inventory, import_closure, lake_configuration,
    compiler_variants, lean_artifact_paths, project_imports, required_compiler_paths, workspace_modules, release_roots,
)
from lean_cache import binary_platform
from lean_cache_release import cache_guard, install_scoped, report_selection, requires_tools_install_guard, tools_install_guard
from lean_cache_release_io import copy_chunks
from lean_release_index import MemberInput, check_compiler_outputs, safe_path

STAGES = ("common", "0", "1", "2", "3")
MANIFEST = "compile-layer.json"


@dataclass(frozen=True)
class Layer:
    roots: tuple[str, ...]
    owned: frozenset[str]


def terminal(nodes, graph):
    return nodes.difference(dep for name in nodes for dep in graph[name])


def scoped_imports(root, modules, targets, *, external=None):
    pending = set(targets)
    unknown = pending - modules.keys()
    if unknown:
        raise ValueError(f"unknown Lean modules: {sorted(unknown)}")
    graph = {}
    while pending:
        discovered = set()
        for batch in batched(sorted(pending), 512):
            imported = project_imports(root, modules, sources=batch, external=external)
            graph.update(imported)
            for deps in imported.values():
                discovered.update(deps)
        pending = discovered - graph.keys()
    return graph


def partition(graph, targets):
    """Assign terminal closures by size, then extract imports used by multiple workers."""
    targets = set(targets)
    unknown = targets - graph.keys()
    if unknown:
        raise ValueError(f"unknown Lean modules: {sorted(unknown)}")
    scope = import_closure(graph, targets)
    if not scope:
        raise ValueError("compile scope is empty")
    graph = {name: graph[name] for name in sorted(scope)}
    order = tuple(TopologicalSorter(graph).static_order())
    bits = {name: 1 << i for i, name in enumerate(order)}
    closures = {}
    for name in order:
        mask = bits[name]
        for dep in graph[name]:
            mask |= closures[dep]
        closures[name] = mask

    workers = [0] * 4
    roots = [[] for _ in workers]
    for name in sorted(terminal(scope, graph), key=lambda n: (-closures[n].bit_count(), n)):
        mask = closures[name]
        i = min(range(4), key=lambda i: ((workers[i] | mask).bit_count(),
                                        (mask & ~workers[i]).bit_count(), i))
        workers[i] |= mask
        roots[i].append(name)

    seen = shared = 0
    for mask in workers:
        shared |= seen & mask
        seen |= mask
    common = frozenset(name for name in order if bits[name] & shared)
    layers = {"common": Layer(tuple(sorted(terminal(common, graph))), common)}
    covered = set(common)
    for i, mask in enumerate(workers):
        exclusive = mask & ~shared
        owned = frozenset(name for name in order if bits[name] & exclusive)
        if covered & owned or any(graph[name] - owned - common for name in owned):
            raise ValueError("worker closure overlaps another worker or lacks an import")
        covered.update(owned)
        layers[str(i)] = Layer(tuple(sorted(roots[i])), owned)
    if covered != scope or any(graph[name] - common for name in common):
        raise ValueError("incomplete compiler partition")
    return layers


def checkout(root):
    # Packaged inspector sources are independently checked against their pinned release
    # by workspace_modules. Tracked edits and untracked Lean sources cannot impersonate HEAD.
    sha = subprocess.check_output(["git", "rev-parse", "--verify", "HEAD"], cwd=root, text=True).strip()
    dirty = subprocess.check_output(
        ["git", "status", "--porcelain=v1", "--untracked-files=all", "--",
         "*.lean", "lean-toolchain", "*lake-manifest.json", "*lakefile.toml",
         "Meta/tools-release.json", "lean-report-inputs.json", "src/D5Checks/*.py", "src/OmegaChecks/*.py"], cwd=root,
    )
    if dirty:
        raise ValueError("compile inputs differ from the checked-out commit")
    return sha


def compile_roots(root, modules, roots, *, no_build=False, build=None):
    # Each invocation uses the downstream Lake workspace that owns all five packages.
    # Bound total argv bytes as well as the number of targets on ordinary Linux runners.
    build = build or lake_build
    batch = []
    size = 0
    for name in roots:
        target = f"@{modules[name].package}/+{name}:olean"
        length = len(os.fsencode(target)) + 1
        if batch and (size + length > 48 * 1024 or len(batch) >= 512):
            build(root, batch, no_build)
            batch = []
            size = 0
        batch.append(target)
        size += length
    if batch:
        build(root, batch, no_build)


def lake_build(root, batch, no_build, *, writer_owned=False):
    options = ["--no-build"] if no_build else []
    wrapper = [] if writer_owned else ["bash", "tools/scripts/worktree/lean-cache-run.sh"]
    subprocess.run([*wrapper, "lake", "-d", str(REG_INSPECTOR), *options, "build", *batch], cwd=root, check=True)


def check_outputs(build, modules, grouped):
    for name, module in modules.items():
        for variant in compiler_variants(module):
            paths = grouped[name] & lean_artifact_paths(name, variant)
            if not required_compiler_paths(name, variant) <= paths:
                raise ValueError(f"incomplete compiler artifacts: {name} in {variant.build}")
            check_compiler_outputs(build, {"module": name, "paths": paths})
            if any(path.with_name(path.name + ".hash") not in paths for path in paths
                   if path.suffix not in (".trace", ".hash")):
                raise ValueError(f"missing compiler output hash: {name} in {variant.build}")


def pack(root, modules, destination, identity):
    build = root / PROJECT_BUILD
    rows = build_inventory(root, modules).by_module() if modules else {}
    grouped = {name: {a.path for a in rows.get(name, ()) if a.kind == "lean"} for name in modules}
    check_outputs(build, modules, grouped)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as temporary:
        candidate = Path(temporary) / "layer.tar.gz"
        with candidate.open("wb") as raw, gzip.GzipFile(
            filename="", fileobj=raw, mode="wb", mtime=0, compresslevel=1,
        ) as compressed, tarfile.open(fileobj=compressed, mode="w|") as archive:
            hashes = {}
            for name in sorted(modules):
                for path in sorted(grouped[name]):
                    member = tarfile.TarInfo(str(path))
                    member.size = (build / path).stat().st_size
                    with (build / path).open("rb") as source:
                        data = MemberInput(source, member.size, None)
                        archive.addfile(member, data)
                        hashes[str(path)] = data.digest.hexdigest()
            manifest = json.dumps({"identity": identity, "files": hashes},
                                  sort_keys=True, separators=(",", ":")).encode()
            member = tarfile.TarInfo(MANIFEST)
            member.size = len(manifest)
            archive.addfile(member, io.BytesIO(manifest))
        candidate.replace(destination)


def recover(root, modules, source, identity):
    lake = root / ".lake"
    if lake.is_symlink() or (lake / "build").is_symlink():
        raise ValueError("unsafe Lake build directory")
    lake.mkdir(exist_ok=True)
    if source.is_symlink() or not source.is_file():
        raise ValueError(f"unavailable compile layer: {source}")
    allowed = {path: name for name, mod in modules.items() for path in lean_artifact_paths(name, mod)}
    with tempfile.TemporaryDirectory(dir=lake) as temporary:
        stage = Path(temporary)
        hashes = {}
        grouped = defaultdict(set)
        manifest = None
        with gzip.open(source, "rb") as compressed, tarfile.open(fileobj=compressed, mode="r|") as archive:
            for entry in archive:
                path = safe_path(entry.name)
                if entry.type not in (tarfile.REGTYPE, tarfile.AREGTYPE) or manifest is not None:
                    raise ValueError(f"unexpected compile layer member: {path}")
                with archive.extractfile(entry) as data:
                    if entry.name == MANIFEST:
                        if entry.size > 1024 + len(allowed) * 512:
                            raise ValueError("oversized compile layer manifest")
                        manifest = json.loads(data.read(), object_pairs_hook=report_selection.unique_object)
                        continue
                    if path not in allowed or entry.name in hashes:
                        raise ValueError(f"unexpected compile layer output: {path}")
                    destination = stage / path
                    destination.parent.mkdir(parents=True, exist_ok=True)
                    content = MemberInput(data, entry.size, None)
                    with destination.open("xb") as output:
                        copy_chunks(content, output, None)
                    if content.left:
                        raise ValueError(f"truncated compile layer output: {path}")
                    hashes[entry.name] = content.digest.hexdigest()
                    grouped[allowed[path]].add(path)
            # Drain the gzip trailer to check its integrity, including for empty layers.
            while compressed.read(1024 * 1024):
                pass
        if manifest != {"identity": identity, "files": hashes}:
            raise ValueError("compile layer identity or file hashes differ")
        check_outputs(stage, modules, grouped)
        install_scoped(lake / "build", stage, (safe_path(path) for path in hashes), None)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("build", "recover", "verify"))
    parser.add_argument("--stage", choices=STAGES)
    parser.add_argument("--artifacts", type=Path, required=True)
    parser.add_argument("--target", action="extend", nargs="+", default=[],
                        help="scope to the import closure of named workspace modules")
    parser.add_argument("--writer-owned", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if not args.stage and args.action != "verify":
        parser.error("build and recover require --stage")
    root = Path.cwd()
    if args.action == "recover":
        if args.writer_owned:
            parser.error("recovery owns its cache guard")
        with tools_install_guard(root):
            run(root, args)
    elif not args.writer_owned and requires_tools_install_guard(root):
        # Keep one writer for the whole managed compile or verification. The
        # guarded child runs Lake directly using the writer's Lake environment.
        result = subprocess.run(["bash", "tools/scripts/worktree/lean-cache-run.sh",
                                 sys.executable, "-B", str(Path(__file__).resolve()),
                                 *sys.argv[1:], "--writer-owned"], cwd=root)
        raise SystemExit(result.returncode)
    else:
        run(root, args)


def run(root, args):
    build = partial(lake_build, writer_owned=True) if args.writer_owned else None
    sha = checkout(root)
    modules = workspace_modules(root)
    targets = args.target or release_roots(modules)
    layers = partition(scoped_imports(root, modules, targets), targets)
    if args.action == "verify":
        selected = [layers[args.stage]] if args.stage else layers.values()
        roots = sorted({name for layer in selected for name in layer.roots})
        compile_roots(root, modules, roots, no_build=True, build=build)
        print(f"LEAN_COMPILE_LAYER verified={args.stage or 'all'} source={sha} roots={len(roots)}")
        return
    layer = layers[args.stage]
    owned = {name: modules[name] for name in layer.owned}
    scope = [(key, sorted(part.owned)) for key, part in layers.items()]
    identity = {"schema": 1, "source": sha, "config": lake_configuration(root),
                "platform": list(binary_platform()), "stage": args.stage,
                "partition": hashlib.sha256(json.dumps(scope).encode()).hexdigest()}
    archive = args.artifacts / (args.stage + ".tar.gz")
    print(f"LEAN_COMPILE_LAYER stage={args.stage} source={sha} modules={len(owned)} "
          f"roots={len(layer.roots)}", flush=True)
    if args.action == "build":
        compile_roots(root, modules, layer.roots, build=build)
        with nullcontext() if args.writer_owned else cache_guard(root, shared=True):
            pack(root, owned, archive, identity)
    else:
        with cache_guard(root):
            recover(root, owned, archive, identity)


if __name__ == "__main__":
    main()
