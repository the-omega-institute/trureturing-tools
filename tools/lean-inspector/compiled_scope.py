"""Discover the scope of a report in an already compiled workspace."""


def discover_scope(root, request, *, read_imports, module_sources):
    """Follow workspace imports and selected utility obligations like reportScope."""
    roots = set(request['roots'])
    registered = set(request['modules'])
    extra = {}
    for row in request['utilities']:
        extra.setdefault(row['modulePath'], set()).add(row['claimModule'])
    root_inputs = {row['modulePath']: row['inputModules'] for row in request['utility_inputs']}
    pending = list(roots)
    visited = set()
    dependencies = {}
    while pending:
        name = pending.pop()
        if name in visited:
            continue
        visited.add(name)
        if not module_sources.has_target(name):
            raise ValueError('scoped report module is not in the prepared workspace: ' + name)
        source = (root / module_sources[name]).resolve()
        imports = sorted(set(read_imports(name, source)))
        pending.extend(dep for dep in imports if dep in module_sources and dep not in visited)
        if not source.is_relative_to(root):
            continue
        relative = source.relative_to(root).as_posix()
        if relative.startswith('.lake/'):
            continue
        dependencies[name] = dict(module=name, source_path=relative, imports=imports)
        if name in registered:
            pending.extend(extra.get(relative, ()))
            if name in roots:
                pending.extend(root_inputs.get(relative, ()))
    return dict(roots=request['roots'],
                modules=[dependencies[name] for name in sorted(registered & dependencies.keys())],
                dependencies=[dependencies[name] for name in sorted(dependencies)])
