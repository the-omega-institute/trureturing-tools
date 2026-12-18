"""Resolve hosted CI's selected Lean targets against the shard module inventory."""

import json
from pathlib import Path
import re
import subprocess
import sys
import tomllib

from lean_artifact_inventory import (
    INSPECTOR, REG_INSPECTOR, import_closure, library_globs, matches_module_glob, project_imports, workspace_modules,
)

TOOLS = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(TOOLS / "lean-inspector"))
from build_inputs import TOOLS as REPORT_PROGRAMS
from publication import selection
from scoped import runtime_targets

COMPILED_SUITES = {
    "compiled-audit": "compiled-judge-test.sh",
}
SOURCE_INPUTS = TOOLS / "tests/StrataLint.DeclaredTemplate.Tests/FourierBridgeSourceInputs.json"


def inspector_program_root(config, target):
    # The producer uses a Lean lakefile for its custom facets. Read its literal
    # executable declaration without loading Lake or resolving dependencies.
    declaration = re.search(
        rf"^lean_exe[ \t]+{re.escape(target)}(?:[ \t]+where)?[ \t]*\n((?:[ \t]+[^\n]*\n)*)",
        config,
        re.MULTILINE,
    )
    if declaration is None:
        raise ValueError(f"unknown inspector executable: {target}")
    body = declaration[1]
    root = re.search(r"^[ \t]+root[ \t]*:=[ \t]*([^\n]+)$", body, re.MULTILINE)
    if root is None:
        return target
    quoted = root[1].partition(" --")[0].strip()
    if not quoted.startswith("`"):
        raise ValueError(f"expected a literal Lean root for inspector executable {target}")
    return quoted[1:]


def cache_modules(root, scope, scoped_modules, report_inputs, *, select_reports):
    suites = set(scope.get("cache_suites", ()))
    unknown = suites - COMPILED_SUITES.keys() - {"source-evidence"}
    if unknown:
        raise ValueError("unknown Lean cache suites: " + ", ".join(sorted(unknown)))

    targets = set()
    for suite in sorted(suites & COMPILED_SUITES.keys()):
        route = TOOLS / "scripts" / COMPILED_SUITES[suite]
        targets.update(subprocess.check_output(
            ["bash", str(route), "--print-lean-targets"], text=True).split())

    modules = workspace_modules(root)
    selected = set(scoped_modules)
    report_roots = set(scope["targets"])
    source_evidence = "source-evidence" in suites
    if source_evidence:
        for source in json.loads(SOURCE_INPUTS.read_text()).values():
            name = Path(source).with_suffix("").as_posix().replace("/", ".")
            report_roots.update((name, "Reg." + name))
    report_modules = set(report_inputs(report_roots))
    selected.update(report_modules)
    report_members = set()
    if report_modules:
        graph = project_imports(root, modules)
        # The report reader selects utility inputs. Lean supplies imports from
        # every local package, including the inspector contracts they reference.
        dependencies = import_closure(graph, report_modules & modules.keys())
        targets.update(runtime_targets(dependencies))
        if select_reports:
            # Registered reports can be reached through ordinary Lean packages.
            report_members = dependencies & selection.Selection(root).modules().keys()

    if scope["targets"] or source_evidence:
        targets.update(REPORT_PROGRAMS)

    inspector = (root / INSPECTOR / "lakefile.lean").read_text() if targets else ""
    reg = tomllib.loads((root / REG_INSPECTOR / "lakefile.toml").read_text())
    reg_modules = {name for name, module in modules.items() if module.package == reg["name"]}
    reg_libraries = {library["name"]: library for library in reg.get("lean_lib", [])}
    reg_executables = {exe["name"]: exe for exe in reg.get("lean_exe", [])}
    for target in sorted(targets):
        if target.startswith("+"):
            selected.add(target[1:])
            continue
        package, _, name = target.partition("/")
        if package == reg["name"] and name in reg_libraries:
            globs = library_globs(reg_libraries[name])
            selected.update(module for module in reg_modules
                            if any(matches_module_glob(module, glob) for glob in globs))
        elif package == reg["name"] and name in reg_executables:
            selected.add(reg_executables[name].get("root", name))
        elif package == "leanInspector":
            selected.add(inspector_program_root(inspector, name))
        else:
            raise ValueError(f"unknown CI Lean build target: {target}")

    missing = selected - modules.keys()
    if missing:
        raise ValueError("Lean cache roots missing from the workspace: " + ", ".join(sorted(missing)))
    return sorted(selected), {"roots": sorted(report_roots), "members": sorted(report_members)}
