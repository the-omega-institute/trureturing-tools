"""Discover the scope of a report in an already compiled workspace."""


def discover_scope(root, request, *, module_sources):
    """Follow workspace imports and selected utility obligations like reportScope."""
    roots = set(request['roots'])
    registered = set(request['modules'])
    extra = {}
    for row in request['utilities']:
        extra.setdefault(row['modulePath'], set()).add(row['claimModule'])
    root_inputs = {row['modulePath']: row['inputModules'] for row in request['utility_inputs']}
    # Utility obligations and explicit roots may select executable targets as well as libraries.
    pending = dict.fromkeys(roots, True)
    visited = set()
    excluded_imports = set()
    dependencies = {}
    while pending:
        frontier, pending = pending, {}
        requests = [(name, required) for name, required in frontier.items()
                    if name not in visited and (required or name not in excluded_imports)]
        for start in range(0, len(requests), 128):
            for name, entry in module_sources.scoped(requests[start:start + 128]):
                if entry is None:
                    excluded_imports.add(name)
                    continue
                visited.add(name)
                source, header_imports = entry
                imports = sorted(set(header_imports))
                for dep in imports:
                    pending.setdefault(dep, False)
                if not source.is_relative_to(root):
                    continue
                relative = source.relative_to(root).as_posix()
                if relative.startswith('.lake/'):
                    continue
                dependencies[name] = dict(module=name, source_path=relative, imports=imports)
                if name in registered:
                    pending.update(dict.fromkeys(extra.get(relative, ()), True))
                    if name in roots:
                        pending.update(dict.fromkeys(root_inputs.get(relative, ()), True))
    return dict(roots=request['roots'],
                modules=[dependencies[name] for name in sorted(registered & dependencies.keys())],
                dependencies=[dependencies[name] for name in sorted(dependencies)])
