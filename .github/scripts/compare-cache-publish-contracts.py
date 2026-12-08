"""Compare the cases executed before and after the fixture drivers leave the tools distribution."""
from pathlib import Path
import re
import subprocess
import sys
import tempfile


def executed(command, root):
    completed = subprocess.run(command, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    print(completed.stdout, end="", flush=True)
    completed.check_returncode()
    names = sorted(re.findall(r"^(test_\w+) \(.*?\) \.\.\. ", completed.stdout, re.MULTILINE))
    if not names:
        raise ValueError("the suite did not report any test cases")
    return names


def compare(program, root):
    fixtures = root / "tools/tests/StrataLint.ScriptTests/Fixtures"
    workflow_fixtures = root / "tools/tests/StrataLint.WorkflowScript.Tests/Fixtures"
    suites = {
        "build-work": (fixtures / "build_work_contract.py", "BuildWorkContracts"),
        "material": (workflow_fixtures / "cache_material_contract.py", "CacheMaterialContracts"),
        "judge-producer": (fixtures / "judge_producer_contract.py", "JudgeProducerContracts"),
        "partition": (fixtures / "lean_input_contract.py", "PartitionTests"),
        "pr": (fixtures / "pr_cache_contract.py", "PrCacheContracts"),
        "snapshot": (fixtures / "cache_snapshot_contract.py", "SnapshotContracts"),
    }
    original = {}
    for name, (driver, group) in suites.items():
        original[name] = executed([sys.executable, "-B", driver, "-v", group], root)
    moved = [fixtures / "cache_fixture.py", fixtures / "cache_publication_contract.py", *(driver for driver, _ in suites.values())]
    with tempfile.TemporaryDirectory(dir=root) as directory:
        parked = []
        try:
            for installed in moved:
                copy = Path(directory) / installed.name
                installed.rename(copy)
                parked.append((copy, installed))
            for name in suites:
                actual = executed([sys.executable, "-I", "-B", program, name, "--repository", root], root)
                if actual != original[name]:
                    raise ValueError(f"{name} executed different cases after packaging")
                print(f"{name} verified {len(actual)} original case names", flush=True)
        finally:
            for copy, installed in parked:
                copy.rename(installed)


if __name__ == "__main__":
    compare(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
