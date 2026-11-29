"""Run the complete scoped request under one prebuilt cache guard and workspace reader."""
from pathlib import Path
import sys

import publication as public
from program_inputs import checked_workspace
import scoped


def run(root, request_file):
    root, request_file = Path(root), Path(request_file)
    request = public.read_json(request_file.read_bytes())
    temporary = request_file.parent
    entry = scoped.Entry(root, temporary, temporary / 'logs', driver='direct')
    output = Path(request['output']) if request['output'] else None
    if request['command'] == 'produce':
        # Only the admitted owner may withdraw a previous success seal.
        public.member(output, '.input.attestation').unlink(missing_ok=True)
    with checked_workspace(root, environment=entry.environment) as entry.workspace:
        scoped.run_entry(entry, request['command'], request['roots'], output,
                         Path(request['log_dir']) if request['log_dir'] else None)


if __name__ == '__main__':
    run(*sys.argv[1:])
