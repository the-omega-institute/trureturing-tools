"""Resolve ordinary Lake modules and their headers from the fixed package source."""
from __future__ import annotations

from dataclasses import dataclass, field
import json
import os
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tomllib


INIT_PLUGIN = "OmegaChecks.InitCompiler"


PROJECT_BUILD = Path(".lake/build")


INSPECTOR = Path("tools/lean-inspector")


REG_INSPECTOR = Path("tools/lean-inspector-reg")


INTERFACE = Path("tools/lean-inspector-interface")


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


def compiler_path(name, module, location, suffix):
    return PurePosixPath(module.build, location, *name.split(".")).with_suffix("." + suffix)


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
