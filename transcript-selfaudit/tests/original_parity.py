#!/usr/bin/env python3
"""Compare both native releases with the pinned Tools scripts on generated inputs."""

import argparse
import ast
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile


PACKAGE_SHA256 = {
    "226": "52225403dac10bdc180239ddd139fea5f1e82e6efff4ef2bf6fef929096b8a40",
    "229": "0e9dee83bcc8a134be601e34d3eb8ad2df94bbf68c206de55a52f442e4205b52",
}
SCRIPT_SHA256 = "313068d2e25587ad4963a11e993058d7959d7772226546d11303c488f46b8490"
PREDECESSOR_SHA256 = "cef25e4a4eb2c3706f4b5abc0b3e08fa42581757df4395dc0b43b9e29c144b1a"
ALPHA1_SHA256 = {
    "linux-x86_64": "52609a6ff4912b5e073df9c03303e2a22d9127adf00dc874b5f3f2ec3cd89382",
    "linux-aarch64": "91eca9d81b3dd99ab57939efdd9fafcd5f8f4a04a78c6f86c03fdbd5da7d68f5",
    "macos-aarch64": "1d3dfe9a3deb1a34102df86807e8258af5c560a9e891856d33e7788fae02c6b3",
}
MEMBER = "tools/scripts/agent/selfaudit.sh"
PROGRAM = "trureturing-transcript-selfaudit"
# Values give the foreground classification in #226, #229 and alpha.1.
HISTORICAL_FOREGROUND = {
    "真ii 前台 mise broker": False,
    "真ii 前台 native broker": False,
    "负 历史 broker 只是参数": True,
}


def sha256(content):
    return hashlib.sha256(content).hexdigest()


def original_script(edition, archive):
    contents = archive.read_bytes()
    assert sha256(contents) == PACKAGE_SHA256[edition], archive
    with tarfile.open(fileobj=io.BytesIO(contents)) as package:
        script = package.extractfile(MEMBER).read()
    assert sha256(script) == SCRIPT_SHA256, edition
    return script


def tool(name, **value):
    return {"type": "tool_use", "name": name, "input": value}


def bash(command, background=False):
    return tool("Bash", command=command, run_in_background=background)


def record(*calls):
    return json.dumps({"message": {"content": calls}}, ensure_ascii=False)


def transcript(path, calls):
    path.write_text("".join(record(call) + "\n" for call in calls), encoding="utf-8")


def fixture_env(work):
    fixture_home = work / "fixture-home"
    fixture_home.mkdir()
    return {
        "PATH": os.pathsep.join((str(Path(sys.executable).parent), os.environ["PATH"])),
        "HOME": str(fixture_home),
        "CLAUDE_PROJECT_DIR": str(work / "project-transcripts"),
        "LC_ALL": "C",
        "PYTHONUTF8": "1",
        "GIT_CONFIG_NOSYSTEM": "1",
        "GIT_CEILING_DIRECTORIES": str(work.parent),
    }


def run(command, args, cwd, env):
    completed = subprocess.run([*command, *args], cwd=cwd, env=env, capture_output=True)
    return completed.returncode, completed.stdout, completed.stderr


def compare_selftests(legacy, newer):
    assert legacy[0] == newer[0] == 0 and legacy[2] == newer[2] == b""
    old_lines = legacy[1].splitlines(keepends=True)
    new_lines = newer[1].splitlines(keepends=True)
    assert len(old_lines) == 16 and old_lines[-1] == b"SELFTEST_PASS cases=15 failed=0\n"
    assert len(new_lines) == 25 and new_lines[-1] == b"SELFTEST_PASS cases=24 failed=0\n"
    assert new_lines[:9] + new_lines[18:-1] == old_lines[:-1]


def compare_edition(work, binary, alpha1, predecessor, edition, original, historical):
    work.mkdir()
    env = fixture_env(work)
    shell = work / MEMBER
    shell.parent.mkdir(parents=True)
    shell.write_bytes(original)
    native = work / "artifact" / binary.name
    native.parent.mkdir()
    shutil.copy2(binary, native)

    transcripts = work / "project-transcripts"
    transcripts.mkdir()
    selected = "project-transcripts/selected.jsonl"
    primary = [
        bash("make test"),
        bash("printf done &"),
        bash("wait"),
        bash("make test", True),
        tool("TaskOutput", block=True),
    ]
    transcript(work / selected, primary)
    latest = transcripts / "latest with spaces.jsonl"
    transcript(latest, [bash("printf ok")])
    os.utime(work / selected, (100, 100))
    os.utime(latest, (200, 200))
    hidden = transcripts / ".invisible.jsonl"
    transcript(hidden, [bash("make gate")])
    os.utime(hidden, (300, 300))

    count = 0
    changed = 0

    def compare(label, *args, status=0, cwd=work, baseline=False, added_finding=None):
        nonlocal count, changed
        expected = run(["bash", shell], args, cwd, env)
        newer = run(["bash", predecessor], args, cwd, env)
        frozen = run([alpha1], args, cwd, env)
        actual = run([native], args, cwd, env)
        assert frozen == expected, (label, expected, frozen)
        assert actual == newer, (label, newer, actual)
        assert actual[0] == status, (label, actual)
        if args and args[0] == "--selftest":
            compare_selftests(expected, newer)
            changed += 1
        elif added_finding is not None:
            expected_status, legacy_stdout, legacy_stderr = expected
            before, marker, after = legacy_stdout.partition(b"viol_ii_foreground_long=")
            tally, sep, tail = after.partition(b" ")
            expected_stdout = before + marker + str(int(tally) + 1).encode() + sep + tail
            stderr_at = legacy_stderr.index(b"[iii-a #")
            expected_stderr = legacy_stderr[:stderr_at] + added_finding + legacy_stderr[stderr_at:]
            assert newer == (expected_status, expected_stdout, expected_stderr), (label, expected, newer)
            changed += 1
        else:
            assert newer == expected, (label, expected, newer)
        if baseline and historical is not None:
            validate_history(label, args, expected)
        count += 1
        return actual

    def validate_history(label, args, result):
        saved = historical[label]
        assert saved["args"] == list(args), (label, args)
        assert saved["exit"] == result[0], (label, result)
        for channel, data in zip(("stdout", "stderr"), result[1:]):
            assert saved[channel] == data.decode().replace(str(work), "<project>"), (label, data)

    compare("selftest", "--selftest", baseline=True)
    compare("selftest-ignores-trailing-arguments", "--selftest", "not a window")
    explicit = compare("explicit", selected, baseline=True)
    compare("last-one", selected, "1", baseline=True)
    compare("default-latest", baseline=True)
    compare("path-with-spaces", str(latest.relative_to(work)))
    compare("empty-path-default", "", "0")
    # The ordinary default selection considers file arguments before directories.
    (transcripts / "directory.jsonl").mkdir()
    compare("default-skips-directory")
    (transcripts / "directory.jsonl").rmdir()
    os.utime(work / selected, (200, 200))
    assert compare("default-mtime-tie")[2] == b""
    compare("missing-explicit", "project-transcripts/absent.jsonl", status=2, baseline=True)
    compare("missing-explicit-before-invalid-window", "absent", "no", status=2)
    compare("directory-is-not-an-explicit-transcript", str(transcripts), status=2)
    latest.unlink()
    (work / selected).unlink()
    compare("missing-default", status=2, baseline=True)
    transcript(work / selected, primary)

    retired = native.with_suffix(".withdrawn")
    native.rename(retired)
    try:
        withdrawn = run(["bash", "-c", '"$@"', "bash", native], [selected], work, env)
        assert withdrawn[0] == 127 and not withdrawn[1] and os.fsencode(native) in withdrawn[2], withdrawn
        assert run(["bash", MEMBER], [selected], work, env) == explicit
        assert run(["bash", predecessor], [selected], work, env) == explicit
        print(f"#{edition} native withdrawal exit=127, original fallback exit=0")
    finally:
        retired.rename(native)
    assert compare("restored", selected, baseline=True) == explicit
    assert sha256(native.read_bytes()) == sha256(binary.read_bytes())
    if historical is not None:
        shell.unlink()
        try:
            withdrawn_original = run(["bash", MEMBER], [selected], work, env)
            # Bash versions differ on the prefix of their command-not-found diagnostic.
            assert withdrawn_original[0] == historical["withdrawn"]["exit"] == 127
            assert not withdrawn_original[1] and os.fsencode(MEMBER) in withdrawn_original[2]
        finally:
            shell.write_bytes(original)

    shapes = "project-transcripts/matcher shapes.jsonl"
    broker = "lake build; seat.sh dispatch; mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask"
    commands = [
        bash("make gate && dotnet test"),
        bash("echo ok; bash tools/land.sh"),
        bash("bash path/run-codex-worker.sh"),
        bash("python3 tools/run-oracle-worker.py"),
        bash("python3 tools/nyx.py ask --help 2>&1 | head -3"),
        bash("dotnet test --help"),
        bash("dotnet test; echo --help"),
        bash("make test --help"),
        bash("echo a |\t make cover-batch"),
        bash("make tester; make lean中; make test\u0301"),
        bash("dotnet testing"),
        bash("make  test"),
        bash("echo ok\nmake test"),
        bash("make test", {"truthy": True}),
        bash("make test", []),
        bash("make test", "false"),
        bash("make test", 0),
        bash("make test", 10**60),
        bash("make test", float("nan")),
        bash("make test", float("inf")),
        bash("make test; echo NaN", float("-inf")),
        bash("printf '%s' 'x; make test'"),
        bash('echo "x \\"; make test"; make gate'),
        bash('python3 -c "print(\'x; make lean\')"'),
        bash("cat <<'STOP'\nmake test &\nSTOP\nmake test"),
        bash("cat <<AB\nmake test &\nA\n; make gate"),
        bash("cat <<'STOP'\nmake test &\nSTOP"),
        bash("cat <<STOP\necho x\nSTOP\ncat <<END\nmake test &\nEND\n; make test"),
        bash("printf done &\nwait"),
        bash("printf done &\n# await"),
        bash("printf done &\n# 'wait'"),
        bash("printf done &\u001f"),
        bash("printf done &&"),
        bash("sleep 90; cat /tmp/generated/tasks/babc.output"),
        bash("until [ -s /tmp/generated/tasks/q.output ]; do sleep 5; done"),
        bash("then\u001fsleep\u00a00; cat /tmp/generated/tasks/id_1.output"),
        bash("\u0301do sleep 5; cat /tmp/generated/tasks/id.output"),
        bash("cat /tmp/generated/tasks/babc.output"),
        bash("sleep 300; echo ok"),
        bash("echo \"sleep 1; cat /tmp/generated/tasks/babc.output\""),
        bash("sleep 1; cat /tmp/generated/tasks/a-b.output"),
        bash("sleep 1; cat /tmp/generated/tasks/id.output.more"),
        bash("echo x | sleep 1; cat /tmp/generated/tasks/id.output"),
        bash("echo x || sleep 1; cat /tmp/generated/tasks/id.output"),
        bash("make test; echo selfaudit &"),
        bash("make test; echo " + "汉é🧪" * 52 + " &"),
        bash("sleep 1; cat /tmp/generated/tasks/q.output; make test &"),
        bash(broker),
        bash("echo $(make test); make worktree"),
        tool("Bash"),
        tool("TaskOutput", block=True),
        tool("TaskOutput", block=False),
        tool("TaskOutput", block=1),
        tool("TaskOutput", block="true"),
        tool("TaskOutput", block=None),
        tool("TaskOutput", block=True),
        {"type": "tool_use", "name": "TaskOutput"},
    ]
    junk = ["not json", "{", "{}", '{"message":null}', '{"message":{"content":42.0e-9999}}',
            record(None, 4, [], {}, {"type": "text", "text": "make test"})]
    (work / shapes).write_bytes(("\r\n".join(junk) + "\r" + record(*commands)).encode())
    bash_commands = [call["input"].get("command", "") for call in commands if call["name"] == "Bash"]
    for window in ("", "0", "-0", "1", "3", "-1", "-3", "+٠_٣", " \t2\n", "999999999999999999999999",
                   "-999999999999999999999999"):
        selected_commands = bash_commands[-int(window or "0"):]
        finding = None
        if broker in selected_commands:
            # The remaining Bash calls are quiet, so this is the last Bash diagnostic.
            finding = f"[ii  #{selected_commands.index(broker)}] {broker}\n".encode()
        compare(f"matcher-window-{window!r}", shapes, window, added_finding=finding)

    for label, contents, args in (
        ("invalid-window", record(bash("make test")), ("oops",)),
        ("non-object-record", "null", ()),
        ("missing-bash-input", record({"type": "tool_use", "name": "Bash"}), ()),
        ("non-string-command", record(bash(None)), ()),
        ("non-object-task-output", record(bash("make test"), {"type": "tool_use", "name": "TaskOutput", "input": True}), ()),
    ):
        (work / shapes).write_text(contents, encoding="utf-8")
        for script, executable in ((shell, alpha1), (predecessor, native)):
            expected = run(["bash", script], [shapes, *args], work, env)
            actual = run([executable], [shapes, *args], work, env)
            assert expected[0] == actual[0] == 1 and expected[1] == actual[1] == b"", (label, expected, actual)
            expected_lines = expected[2].splitlines()
            actual_lines = actual[2].splitlines()
            assert [line for line in expected_lines if line.startswith(b"[")] == actual_lines[:-1]
            assert any(b"Error:" in line for line in expected_lines) and actual_lines[-1].startswith(b"SELFAUDIT_ERROR ")
        print(f"#{edition} {label} exit=1, Python traceback and native diagnostic")

    del env["CLAUDE_PROJECT_DIR"]
    assert compare("unresolved-project", status=2)[2] == "SELFAUDIT_TRANSCRIPT_NOT_FOUND dir=<未解析>\n".encode()
    checkout = work / "primary checkout"
    checkout.mkdir()
    subprocess.run(["git", "init", "-q"], cwd=checkout, env=env, check=True)
    linked = work / "linked checkout"
    linked.mkdir()
    admin = checkout / ".git" / "worktrees" / "synthetic"
    admin.mkdir(parents=True)
    (admin / "commondir").write_text("../..\n")
    (admin / "HEAD").write_text("ref: refs/heads/synthetic\n")
    (linked / ".git").write_text(f"gitdir: {admin}\n")
    project = Path(env["HOME"]) / ".claude/projects" / str(checkout).replace("/", "-")
    project.mkdir(parents=True)
    transcript(project / "linked session.jsonl", [bash("make test")])
    inferred = compare("linked-checkout-default", cwd=linked)
    assert b"[ii  #0] make test\n" == inferred[2], inferred
    assert count == 27 and changed == 10, (count, changed)
    print(f"#{edition} {count} byte-for-byte comparisons passed, including restored artifact (alpha.1)")
    print(f"#282 {count} byte-for-byte fixture comparisons passed (#{edition} replay, {changed} modeled changes)")


def predecessor_controls(script):
    # The digest pins the shell and embedded Python. Read CASES without executing the AST.
    embedded = script.decode().split("<<'PY'\n", 1)[1].rsplit("\nPY", 1)[0]
    cases, = (
        ast.literal_eval(node.value)
        for node in ast.walk(ast.parse(embedded))
        if isinstance(node, ast.Assign)
        and any(isinstance(target, ast.Name) and target.id == "CASES" for target in node.targets)
    )
    assert len(cases) == len({name for name, *_ in cases}) == 24
    return cases


def audit_result(command, amp, foreground, extra_wait):
    stdout = (
        f"bash_calls=1 viol_i_amp_no_wait={int(amp)} legal_amp_with_wait=0 "
        f"viol_ii_foreground_long={int(foreground)} viol_iii_extra_wait_channel={int(extra_wait)}\n"
    )
    stderr = "".join(
        f"[{tag} #0] {command[:140]}\n"
        for tag, found in zip(("i  ", "ii ", "iii"), (amp, foreground, extra_wait))
        if found
    )
    return 0, stdout.encode(), stderr.encode()


def saved_result(saved):
    return saved["exit"], saved["stdout"].encode(), saved["stderr"].encode()


def compare_controls(work, binary, alpha1, predecessor, originals, cases, history):
    work.mkdir()
    env = fixture_env(work)
    transcripts = work / "project-transcripts"
    transcripts.mkdir()
    sample = transcripts / "control.jsonl"
    different = []
    if history is not None:
        assert set(history["cases"]) == {name for name, *_ in cases}

    for name, command, background, (amp, foreground, extra_wait) in cases:
        transcript(sample, [bash(command, background)])
        expected = run(["bash", predecessor], [sample], work, env)
        actual = run([binary], [sample], work, env)
        legacy = run([alpha1], [sample], work, env)
        assert actual == expected == audit_result(command, amp, foreground, extra_wait), (name, expected, actual)
        old_foreground = HISTORICAL_FOREGROUND.get(name, foreground)
        assert legacy == audit_result(command, amp, old_foreground, extra_wait), (name, legacy)
        for script in originals:
            observation = run(["bash", script], [sample], work, env)
            assert observation == legacy, (name, script, observation, legacy)
        if history is not None:
            saved = history["cases"][name]
            assert (command, background) == (saved["command"], saved["background"]), name
            assert expected == saved_result(saved["paired"]) and legacy == saved_result(saved["native"]), name
        if legacy != expected:
            different.append(name)
    assert set(different) == HISTORICAL_FOREGROUND.keys(), different

    options = ["--selftest"]
    expected = run(["bash", predecessor], options, work, env)
    actual = run([binary], options, work, env)
    legacy = run([alpha1], options, work, env)
    assert actual == expected, (expected, actual)
    compare_selftests(legacy, expected)
    if history is not None:
        assert different == history["different"], different
        assert legacy == saved_result(history["selftests"]["native"])
        assert expected == saved_result(history["selftests"]["paired"])
    print(f"#282 {len(cases)} individual stdout/stderr/exit comparisons passed")
    print("#282 byte-exact selftest passed: SELFTEST_PASS cases=24 failed=0")
    print(f"#226/#229/alpha.1: {len(cases) - len(different)} matching controls, {len(different)} intentional differences")
    for name in different:
        print(f"Historical foreground change: {name} ({int(HISTORICAL_FOREGROUND[name])} -> {int(not HISTORICAL_FOREGROUND[name])})")

    shapes = [
        ('/bin/mise -q -C "checkout path" --cd project exec http:trureturing-nyx-broker -- /bin/trureturing-nyx-broker ask b a', True),
        ('/bin/trureturing-nyx-broker ask "-h" 2>&1', False),
        ("trureturing-nyx-broker ask --helpful", True),
        ("echo ok\ntrureturing-nyx-broker ask b a", True),
        ("echo $(trureturing-nyx-broker ask b a)", True),
        ("echo $(trureturing-nyx-broker ask -h)", False),
        ('trureturing-nyx-broker ask "brief; --help" "result"', True),
        ('/bin/python3 -Bu -- /run/nyx.py\task "--help"', False),
        ("/bin/python3 -Bu -- /run/nyx.py\task b a", True),
        ("python3 -m wrapper /run/run-oracle-worker.py", False),
        ("cat <<'STOP'\ntrureturing-nyx-broker ask b a\nSTOP", False),
        ("trureturing-nyx-broker asknext", False),
    ]
    for command, foreground in shapes:
        transcript(sample, [bash(command)])
        expected = run(["bash", predecessor], [sample], work, env)
        actual = run([binary], [sample], work, env)
        assert actual == expected == audit_result(command, False, foreground, False), (command, expected, actual)
    print(f"#282 {len(shapes)} additional matcher comparisons passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    for edition in PACKAGE_SHA256:
        parser.add_argument(f"--package-{edition}", type=Path, required=True)
    parser.add_argument("--predecessor", type=Path, required=True)
    parser.add_argument("--alpha1-package", type=Path, required=True)
    parser.add_argument("--platform", choices=ALPHA1_SHA256, required=True)
    parser.add_argument("--historical", type=Path)
    parser.add_argument("--alpha1-history", type=Path)
    args = parser.parse_args()
    binary = args.binary.resolve(strict=True)
    history = json.loads(args.historical.read_bytes())["editions"] if args.historical else None
    alpha1_history = json.loads(args.alpha1_history.read_bytes()) if args.alpha1_history else None
    script = args.predecessor.read_bytes()
    assert sha256(script) == PREDECESSOR_SHA256
    controls = predecessor_controls(script)
    archive = args.alpha1_package.read_bytes()
    assert sha256(archive) == ALPHA1_SHA256[args.platform]
    with tarfile.open(fileobj=io.BytesIO(archive)) as package:
        old_binary = package.extractfile(PROGRAM).read()
    if alpha1_history is not None:
        assert alpha1_history["prior_script"] == PREDECESSOR_SHA256
        assert alpha1_history["binary"] == sha256(old_binary)
    # Use a real path so git's absolute common directory matches on macOS as well.
    with tempfile.TemporaryDirectory(prefix="transcript-selfaudit-", dir=Path.cwd()) as fixture:
        work = Path(fixture).resolve()
        predecessor = work / "tools-282-selfaudit.sh"
        predecessor.write_bytes(script)
        alpha1 = work / PROGRAM
        alpha1.write_bytes(old_binary)
        alpha1.chmod(0o755)
        for edition in PACKAGE_SHA256:
            script = original_script(edition, getattr(args, f"package_{edition}"))
            compare_edition(work / edition, binary, alpha1, predecessor, edition, script,
                            history[edition]["cases"] if history else None)
        originals = [work / edition / MEMBER for edition in PACKAGE_SHA256]
        compare_controls(work / "controls", binary, alpha1, predecessor, originals, controls, alpha1_history)


if __name__ == "__main__":
    main()
