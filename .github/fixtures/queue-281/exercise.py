"""Exercise the historical consumer Make entry with the exact reviewed queue package."""
from pathlib import Path
from xml.etree import ElementTree as ET
import hashlib
import json
import os
import platform
import subprocess

work = Path(os.environ['GITHUB_WORKSPACE'])
host = work/'fixture'
candidate = work/'candidate'
out = Path(os.environ['RUNNER_TEMP'])/'paired-results'
out.mkdir(exist_ok=True)
assert platform.machine() in ('arm64','aarch64')
expected = 'e5cc6391b6e5cd44cf2a43c6b128f8150df29eecbf87d4b4c3b7ec1118811348'
def digest(f):
    with f.open('rb') as handle:
        return hashlib.file_digest(handle,'sha256').hexdigest()
assert digest(candidate/'build/trureturing-tools.tar.gz')==expected
assert (host/'tools/.release-sha256').read_text().strip()==expected
assert json.loads((host/'Meta/tools-release.json').read_text())['sha256']==expected
oldfiles=('tools/scripts/agent/contribution_queue.py','tools/tests/StrataLint.ScriptTests/Fixtures/contribution_queue_contract.py')
assert all(not (host/n).exists() for n in oldfiles)
wrapper='tools/tests/StrataLint.ScriptTests/ContributionQueueScriptTests.cs'
assert digest(host/wrapper)=='548e20317fde89d9426307793c5efbd8028389a4dfca2d2dbb95346c89bb4a6e'
profiles=json.loads((candidate/'.github/fixtures/queue-281/rollback.json').read_bytes())
method='StrataLint.Tests.ContributionQueueScriptTests.ReadOnlyQueueHonorsOwnerAndCiBoundaries'
argv=['make','-C','tools','test','TEST_PROJECT=tools/tests/StrataLint.ScriptTests/StrataLint.ScriptTests.csproj','TEST_FILTER=FullyQualifiedName='+method]
records={}
def exercise(case,result,reason=None):
    dest=out/case
    dest.mkdir()
    env=os.environ|{'TEST_RESULTS_DIRECTORY':str(dest/'trx'),'DOTNET_CLI_TELEMETRY_OPTOUT':'1','MISE_TRUSTED_CONFIG_PATHS':str(host),'MISE_CEILING_PATHS':str(work)}
    with (dest/'stdout').open('wb') as stdout,(dest/'stderr').open('wb') as stderr:
        call=subprocess.run(argv,cwd=host,env=env,stdout=stdout,stderr=stderr)
    trx,=(dest/'trx').rglob('*.trx')
    test,=ET.fromstring(trx.read_bytes()).findall('.//{*}UnitTestResult')
    assert (test.get('testName'),test.get('outcome'),call.returncode)==(method,result,0 if result=='Passed' else 2)
    if reason:assert reason.lower() in trx.read_bytes().lower()
    records[case]={'outcome':result,'exit':call.returncode,'test':method,'trx':str(trx.relative_to(out)),'sha256':digest(trx)}
    print(case,result,flush=True)
exercise('selected','Passed')
component='Meta/contribution-queue/'+('mise.toml' if platform.system()=='Darwin' else 'source/mise.toml')
for name,path,reason in [('without-contract','Meta/contribution-queue-contract/mise.toml',b'Missing contribution queue contract profile'),('without-component',component,b'Missing contribution queue component profile')]:
    f=host/path
    content=f.read_bytes()
    f.unlink()
    try:exercise(name,'Failed',reason)
    finally:f.write_bytes(content)
f=host/component
current=f.read_bytes()
try:
    f.write_text(profiles[component])
    exercise('previous-component','Failed',b'unknown command')
finally:f.write_bytes(current)
exercise('restored','Passed')
(out/'results.json').write_text(json.dumps(dict(archive=expected,argv=argv,platform=platform.system(),arch=platform.machine(),records=records),indent=2)+'\n')
