"""Expand the requested Lean module headers."""
from itertools import batched

from lean_artifact_inventory import project_imports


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
