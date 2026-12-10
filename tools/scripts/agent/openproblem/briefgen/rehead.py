#!/usr/bin/env python3
if __name__ == '__main__':
    import os
    from pathlib import Path
    import subprocess
    import sys

    repository = Path(__file__).resolve().parents[5]
    profile = repository / 'Meta/rehead'
    if sys.argv[1:] != ['--selftest'] and (profile / 'mise.toml').is_file():
        sys.exit(subprocess.call(
            ['mise', '-C', str(profile), 'exec', 'http:trureturing-scribe-rehead',
             '--', '/usr/bin/env', '-C', os.getcwd(), 'trureturing-scribe', 'rehead', *sys.argv[1:]],
            env={**os.environ, 'SCRIBE_REVIEW_REPOSITORY': str(repository)}))

'Portable rehead. See the openproblem README for inputs.'
from common import entry, read

def main(argv):
    import sys, re
    hf, rf, of, old, new, note = argv[1:7]
    rest = read(rf)
    assert re.fullmatch('[0-9a-f]{40}', old) and re.fullmatch('[0-9a-f]{40}', new)
    t = open(hf).read()
    n = t.count(old)
    assert n >= 1, ('old head absent', n)
    t = t.replace(old, new)
    a = 'The independent pre-freeze mirror checked that head and approved it.'
    assert t.count(a) == 1
    t = t.replace(a, f'The independent pre-freeze mirror ({note}) approves head `{new}`.')
    open(hf, 'w').write(t)
    open(of, 'w').write(t + rest)
    print('REHEAD_OK', n, new)

if __name__ == "__main__":
    import sys
    sys.exit(entry(main, minimum=6, maximum=6))
