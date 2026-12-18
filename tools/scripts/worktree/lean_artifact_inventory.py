"""Project module ownership, import closure and Lake build files for cache transport."""

from __future__ import annotations

from collections import defaultdict
from dataclasses import dataclass, field
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import sys
import subprocess
import tarfile
import tomllib


# The inspector packages share a source directory. The reg inspector owns the
# test and analysis roots declared in its separate Lake workspace.
INIT_PLUGIN = "OmegaChecks.InitCompiler"
PROJECT_BUILD = Path(".lake/build")
INSPECTOR = Path("tools/lean-inspector")
REG_INSPECTOR = Path("tools/lean-inspector-reg")
INTERFACE = Path("tools/lean-inspector-interface")

LEAN_SUFFIXES = {
    "olean", "olean.server", "olean.private", "ilean", "ir", "ir.sig", "trace",
}


@dataclass(frozen=True)
class Module:
    package: str
    source: Path
    build: Path
    extra_builds: tuple[Path, ...] = ()
    report: bool = False
    report_utility: dict | None = field(default=None, compare=False, hash=False)
    conditional_backends: bool = False
    shared_builds: tuple[Path, ...] = ()
    plugin_input: bool = False


@dataclass(frozen=True)
class Artifact:
    path: PurePosixPath
    mode: int
    size: int
    module: str | None
    kind: str


@dataclass
class Inventory:
    modules: dict[str, Module]
    artifacts: list[Artifact] = field(default_factory=list)

    def by_module(self):
        members = defaultdict(list)
        for artifact in self.artifacts:
            if artifact.module is not None:
                members[artifact.module].append(artifact)
        return members


def interface_binding(root: Path):
    source_config = root / ".config/mise/conf.d"
    if not (source_config / "reg-interface.toml").is_file():
        return None
    binary = os.environ.get("TRURETURING_INTERFACE_INVENTORY")
    if not binary:
        # A child installer cannot export its selected executable to the fetch process.
        config = Path(os.environ.get("TRURETURING_REG_CONFIG_DIR") or source_config).resolve()
        binary = subprocess.check_output(
            ["mise", "-C", str(config), "which", "trureturing-interface-inventory",
             "--tool", "http:trureturing-interface-inventory"],
            cwd=root, text=True, env=os.environ | {
                "MISE_OVERRIDE_CONFIG_FILENAMES": "reg-interface.toml",
                "MISE_CEILING_PATHS": str(config.parent),
            },
        ).rstrip("\n")
    command = [binary, str(root.resolve())]
    return json.loads(subprocess.check_output(command, cwd=root))


def interface_config_dir(root: Path) -> Path:
    binding = interface_binding(root)
    return Path(binding["config_dir"]) if binding else INTERFACE


def inspector_release_sources(root: Path, pin: Path, *, bundled_interface=True):
    digest = json.loads(pin.read_text())["sha256"]
    if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
        raise ValueError("invalid tools release digest")
    archive_path = root / "build/tools-releases" / (digest + ".tar.gz")
    with archive_path.open("rb") as packed:
        if hashlib.file_digest(packed, "sha256").hexdigest() != digest:
            raise ValueError("tools release archive differs from its pin")
        packed.seek(0)
        with tarfile.open(fileobj=packed, mode="r|gz") as archive:
            for member in archive:
                source = Path(member.name)
                if not (source.is_relative_to(INSPECTOR) or (bundled_interface and source.is_relative_to(INTERFACE))):
                    continue
                if source.suffix != ".lean" or source.name == "lakefile.lean":
                    continue
                installed = root / source
                if not member.isfile() or ".." in source.parts or installed.is_symlink() or not installed.is_file():
                    raise ValueError(f"invalid installed Lean source: {source}")
                with archive.extractfile(member) as expected, installed.open("rb") as actual:
                    if hashlib.file_digest(expected, "sha256").digest() != hashlib.file_digest(actual, "sha256").digest():
                        raise ValueError(f"installed Lean source differs from its pin: {source}")
                yield member.name


def cache_runtime_host(root: Path) -> bool:
    return os.environ.get("TRURETURING_CACHE_RUNTIME_HOST") == str(root.resolve())


def runtime_inspector_sources(root: Path, *, bundled_interface: bool):
    # The native launcher supplies its embedded manifest after staging these
    # exact files and holds the shared installation lock through the fetch.
    root = root.resolve()
    for name in os.environ["TRURETURING_CACHE_RUNTIME_FILES"].splitlines():
        source = Path(name)
        if source.suffix != ".lean" or source.name == "lakefile.lean":
            continue
        if not (source.is_relative_to(INSPECTOR) or (bundled_interface and source.is_relative_to(INTERFACE))):
            continue
        installed = root / source
        if (".." in source.parts or installed.resolve() != installed
                or not installed.is_file()):
            raise ValueError(f"invalid runtime Inspector source: {source}")
        yield name


def library_roots(library):
    return library["roots"] if "roots" in library else [library["name"]]


def library_globs(library):
    return library["globs"] if "globs" in library else library_roots(library)


def matches_module_glob(name, glob):
    if glob.endswith((".+", ".*")):
        prefix = glob[:-2]
        return name.startswith(prefix + ".") or (glob.endswith(".*") and name == prefix)
    return name == glob


PROJECT_SOURCE_ROOTS = ("D5", "Reg", "src", "Trureturing.lean")


def package_build(root, directory):
    config = tomllib.loads((root / directory / "lakefile.toml").read_text())
    build = Path(os.path.normpath(directory / config.get("buildDir", ".lake/build")))
    return config["name"], build.relative_to(PROJECT_BUILD)


def ordinary_workspace_modules(root: Path) -> dict[str, Module]:
    packages = {directory: package_build(root, directory) for directory in (Path("."), Path("Reg"))}
    return source_modules(root, packages, PROJECT_SOURCE_ROOTS, (), INTERFACE, ())


def workspace_modules(root: Path) -> dict[str, Module]:
    """Read the current project source set without building any Lean target."""
    reg_inspector_config = tomllib.loads((root / REG_INSPECTOR / "lakefile.toml").read_text())
    reg_inspector_globs = {
        pattern
        for library in reg_inspector_config.get("lean_lib", [])
        for pattern in [*library_globs(library), *(name + ".*" for name in library_roots(library))]
    } | {exe.get("root", exe["name"]) for exe in reg_inspector_config.get("lean_exe", [])}
    binding = interface_binding(root)
    interface = Path(binding["source_dir"]) if binding else INTERFACE
    packages = {}
    directories = [Path("."), Path("Reg"), REG_INSPECTOR]
    if binding:
        packages[interface] = ("leanInspectorInterface", Path(binding["build"]))
    else:
        directories.append(INTERFACE)
    for directory in directories:
        packages[directory] = package_build(root, directory)
    packages[INSPECTOR] = ("leanInspector", Path("lean-inspector/producer"))
    pin = root / "Meta/tools-release.json"
    roots = list(PROJECT_SOURCE_ROOTS)
    packaged = pin.is_file()
    runtime = not packaged and cache_runtime_host(root)
    if not packaged and not runtime:
        roots.append(INSPECTOR)
        if not binding:
            roots.append(INTERFACE)
    extra_sources = set()
    if packaged:
        extra_sources.update(inspector_release_sources(root, pin, bundled_interface=not binding))
    elif runtime:
        extra_sources.update(runtime_inspector_sources(root, bundled_interface=not binding))
    if binding:
        extra_sources.update(binding["sources"])
    return source_modules(root, packages, roots, extra_sources, interface, reg_inspector_globs)


def source_modules(root, packages, roots, extra_sources, interface, reg_inspector_globs):
    sources = subprocess.run(
        ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard",
         "--", *roots], cwd=root, stdout=subprocess.PIPE, check=True,
    ).stdout
    names = set(os.fsdecode(sources).split("\0"))
    names.update(extra_sources)
    result = {}
    for name in sorted(names):
        source = Path(name)
        if source.suffix != ".lean" or source.name == "lakefile.lean" or not (root / source).is_file():
            continue
        relative = source.relative_to("src") if source.parts[0] == "src" else source
        owner = Path("Reg") if source.parts[0] == "Reg" else Path(".")
        if source.is_relative_to(interface):
            owner = interface
            relative = source.relative_to(owner)
        if source.is_relative_to(INSPECTOR):
            relative = source.relative_to(INSPECTOR)
            owner = INSPECTOR
        module = ".".join(relative.with_suffix("").parts)
        if owner == INSPECTOR and any(matches_module_glob(module, glob) for glob in reg_inspector_globs):
            owner = REG_INSPECTOR
        package, build = packages[owner]
        if module in result:
            raise ValueError(f"ambiguous module ownership: {module}")
        result[module] = Module(package, source, build)
    return result


def lake_configuration(root: Path) -> str:
    """Bind the compiler settings and dependency pins of every local Lake package."""
    files = [Path("lean-toolchain")]
    files.extend(directory / name
                 for directory in (Path("."), Path("Reg"), INSPECTOR, REG_INSPECTOR, interface_config_dir(root))
                 for name in ("lakefile.lean", "lakefile.toml", "lake-manifest.json"))
    config = {}
    for relative in files:
        path = root / relative
        if path.is_symlink():
            raise ValueError(f"Lake config is a symlink: {relative}")
        if path.is_file():
            config[relative.as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()
    return hashlib.sha256(json.dumps(config, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def project_imports(root: Path, modules: dict[str, Module], *, sources=None, external=None) -> dict[str, set[str]]:
    """Use the pinned Lean header parser, including module and public imports."""
    names = list(modules if sources is None else sources)
    headers = subprocess.run(
        ["lean", "--deps-json", "--stdin"], cwd=root, check=True,
        input="".join(f"{modules[name].source.as_posix()}\n" for name in names),
        text=True, stdout=subprocess.PIPE,
    )
    graph = {}
    for name, header in zip(names, json.loads(headers.stdout)["imports"], strict=True):
        if header["errors"]:
            raise ValueError(f"invalid Lean module header for {name}: {header['errors']}")
        imports = {item["module"] for item in header["result"]["imports"]}
        graph[name] = imports & modules.keys()
        if external is not None:
            external.setdefault(name, set()).update(imports - graph[name])
    return graph


def import_closure(graph: dict[str, set[str]], targets) -> set[str]:
    pending = list(targets)
    included = set()
    while pending:
        module = pending.pop()
        if module not in included:
            pending.extend(graph[module])
            included.add(module)
    return included


def compiler_path(name, module, location, suffix):
    return PurePosixPath(module.build, location, *name.split(".")).with_suffix("." + suffix)


def required_compiler_paths(name, module):
    library = {compiler_path(name, module, "lib/lean", suffix) for suffix in ("trace", "olean", "ilean")}
    return library | {compiler_path(name, module, "ir", "c")}


def compiler_variants(module):
    return [Module(module.package, module.source, build) for build in (module.build, *module.extra_builds)]


def plugin_outputs(name, module, platform=None):
    if not module.plugin_input:
        return set()
    outputs = {compiler_path(name, module, "ir", "c.o.export")}
    if name == INIT_PLUGIN:
        platform = platform or sys.platform
        extension = {"darwin": "dylib", "win32": "dll"}.get(platform, "so")
        prefix = "" if platform == "win32" else "lib"
        outputs.add(PurePosixPath(module.build, "lib", f"{prefix}trureturing_OmegaChecks_InitCompiler.{extension}"))
    return outputs


def plugin_paths(name, module, platform=None):
    return {path.with_name(path.name + suffix) for path in plugin_outputs(name, module, platform)
            for suffix in ("", ".hash", ".trace")}


def lean_artifact_paths(name, module):
    if module.extra_builds:
        return set().union(*(lean_artifact_paths(name, variant) for variant in compiler_variants(module)))
    relative = PurePosixPath(*name.split("."))
    output = plugin_paths(name, module)
    for location, suffixes in (("lib/lean", LEAN_SUFFIXES), ("ir", ("c", "bc"))):
        stem = PurePosixPath(module.build, location, relative)
        for suffix in suffixes:
            path = stem.with_suffix("." + suffix)
            output.add(path)
            output.add(path.with_name(path.name + ".hash"))
    return output


def _owner(path, module_paths, modules):
    for location, kind in (("lib/lean", "lean"), ("ir", "ir")):
        owner = module_paths.get(path.parent)
        if owner is None or owner[0] != location:
            continue
        stem, _, extension = path.name.partition(".")
        suffix = extension.removesuffix(".hash")
        if location == "lib/lean" and suffix not in LEAN_SUFFIXES:
            break
        if location == "ir":
            if suffix in ("c", "bc"):
                kind = "lean"
            elif suffix.startswith(("c.o", "bc.o", "o")):
                kind = "native"
            else:
                break
        return owner[1].get(stem), kind
    if path.parent in (
        PurePosixPath("lean-inspector/modules"), PurePosixPath("lean-inspector/inputs"),
        PurePosixPath("lean-inspector/judge-inputs"),
    ):
        module = next((name for name in (
            path.name.partition(".zip")[0], path.name.removesuffix(".json"),
        ) if name in modules), None)
        return module, "report"
    return None, "other"


def inspector_build_path(path):
    return path.parts[:1] == ("lean-inspector",)


def release_roots(modules):
    """Modules of the Trureturing and Reg libraries in the project inventory."""
    return {name for name, module in modules.items() if module.source.parts[0] in ("D5", "Reg")
            or module.source == Path("Trureturing.lean")}


def release_scope(modules, graph):
    return import_closure(graph, release_roots(modules))


def retired_report_path(path):
    if path.parent == PurePosixPath("stratalint"):
        return path.name.startswith("raw-lean-report.json")
    return (path.parent == PurePosixPath("lean-inspector")
            and (path.name.startswith("report.zip") or path.name == "inputs.json"))


def build_inventory(root: Path, modules: dict[str, Module]) -> Inventory:
    """Cover the private build tree, including report files and native tools."""
    build = root / PROJECT_BUILD
    if build.parent.is_symlink() or build.is_symlink() or not build.is_dir():
        raise ValueError("private Lake build directory is unavailable")
    module_paths = {}
    for name, module in modules.items():
        relative = PurePosixPath(*name.split("."))
        for location in ("lib/lean", "ir"):
            parent = PurePosixPath(module.build, location, relative.parent)
            _, stems = module_paths.setdefault(parent, (location, {}))
            stems[relative.name] = name

    def fail(error):
        raise error

    result = Inventory(modules)
    for directory, dirs, files in build.walk(on_error=fail):
        dirs.sort()
        for name in sorted(files):
            source = directory / name
            info = source.lstat()
            if not stat.S_ISREG(info.st_mode):
                raise ValueError(f"unsupported Lake artifact: {source.relative_to(root)}")
            if name.endswith(".setup.json"):
                continue
            path = PurePosixPath(source.relative_to(build))
            if retired_report_path(path):
                continue
            module, kind = _owner(path, module_paths, modules)
            result.artifacts.append(Artifact(path, stat.S_IMODE(info.st_mode), info.st_size,
                                             module, kind if module is not None else "other"))
    return result
