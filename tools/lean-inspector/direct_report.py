"""Run prebuilt report operations inside the existing cache reader guard."""
import os
from pathlib import Path
import sys

import materials
import publication as public
from compiled_scope import discover_scope


def run(action, root, request_path, output):
    from report_workspace import open_workspace
    root, output = Path(root).resolve(), Path(output)
    request = public.read_json(Path(request_path).read_bytes())
    with open_workspace(root, environment=os.environ) as workspace:
        if action == 'scope':
            result = discover_scope(root, request, read_imports=workspace.read_imports,
                                    module_sources=workspace.module_sources)
        elif action == 'modules':
            from independent import produce_modules
            result = produce_modules(root, request['scope'], request['utilities'], workspace, output.parent / 'archives')
        else:
            raise ValueError('unknown prebuilt report operation: ' + action)
    output.write_bytes(materials.canonical_json(result))


if __name__ == '__main__':
    run(*sys.argv[1:])
