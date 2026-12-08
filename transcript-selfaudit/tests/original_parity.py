#!/usr/bin/env python3
"""Compare the native executable with both immutable Tools releases on generated inputs."""

import argparse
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
MEMBER = "tools/scripts/agent/selfaudit.sh"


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


def compare_edition(work, binary, edition, original, historical):
    work.mkdir()
    env = {
        "PATH": os.pathsep.join((str(Path(sys.executable).parent), os.environ["PATH"])),
        "HOME": str(work / "fixture-home"),
        "LC_ALL": "C",
        "PYTHONUTF8": "1",
        "GIT_CONFIG_NOSYSTEM": "1",
        "GIT_CEILING_DIRECTORIES": str(work.parent),
    }
    shell = work / MEMBER
    shell.parent.mkdir(parents=True)
    shell.write_bytes(original)
    native = work / "artifact" / binary.name
    native.parent.mkdir()
    shutil.copy2(binary, native)

    transcripts = work / "project-transcripts"
    transcripts.mkdir()
    env["CLAUDE_PROJECT_DIR"] = str(transcripts)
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
    (work / "fixture-home").mkdir()

    def run(command, args, cwd=work):
        completed = subprocess.run([*command, *args], cwd=cwd, env=env, capture_output=True)
        return completed.returncode, completed.stdout, completed.stderr

    count = 0

    def compare(label, *args, status=0, cwd=work, baseline=False):
        nonlocal count
        expected = run(["bash", MEMBER] if cwd == work else ["bash", shell], args, cwd)
        actual = run([native], args, cwd)
        assert actual == expected, (label, expected, actual)
        assert actual[0] == status, (label, actual)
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
        withdrawn = run(["bash", "-c", '"$@"', "bash", native], [selected])
        assert withdrawn[0] == 127 and not withdrawn[1] and os.fsencode(native) in withdrawn[2], withdrawn
        assert run(["bash", MEMBER], [selected]) == explicit
        print(f"#{edition} native withdrawal exit=127, original fallback exit=0")
    finally:
        retired.rename(native)
    assert compare("restored", selected, baseline=True) == explicit
    assert sha256(native.read_bytes()) == sha256(binary.read_bytes())
    if historical is not None:
        shell.unlink()
        try:
            withdrawn_original = run(["bash", MEMBER], [selected])
            # Bash versions differ on the prefix of their command-not-found diagnostic.
            assert withdrawn_original[0] == historical["withdrawn"]["exit"] == 127
            assert not withdrawn_original[1] and os.fsencode(MEMBER) in withdrawn_original[2]
        finally:
            shell.write_bytes(original)

    shapes = "project-transcripts/matcher shapes.jsonl"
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
        # These documented checks have no equivalent in the released matcher.
        bash("lake build; seat.sh dispatch; mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask"),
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
    for window in ("", "0", "-0", "1", "3", "-1", "-3", "+٠_٣", " \t2\n", "999999999999999999999999",
                   "-999999999999999999999999"):
        compare(f"matcher-window-{window!r}", shapes, window)

    for label, contents, args in (
        ("invalid-window", record(bash("make test")), ("oops",)),
        ("non-object-record", "null", ()),
        ("missing-bash-input", record({"type": "tool_use", "name": "Bash"}), ()),
        ("non-string-command", record(bash(None)), ()),
        ("non-object-task-output", record(bash("make test"), {"type": "tool_use", "name": "TaskOutput", "input": True}), ()),
    ):
        (work / shapes).write_text(contents, encoding="utf-8")
        expected = run(["bash", MEMBER], [shapes, *args])
        actual = run([native], [shapes, *args])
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
    print(f"#{edition} {count} byte-for-byte comparisons passed, including restored artifact")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    for edition in PACKAGE_SHA256:
        parser.add_argument(f"--package-{edition}", type=Path, required=True)
    parser.add_argument("--historical", type=Path)
    args = parser.parse_args()
    binary = args.binary.resolve(strict=True)
    history = json.loads(args.historical.read_bytes())["editions"] if args.historical else None
    # Use a real path so git's absolute common directory matches on macOS as well.
    with tempfile.TemporaryDirectory(prefix="transcript-selfaudit-") as fixture:
        work = Path(fixture).resolve()
        for edition in PACKAGE_SHA256:
            script = original_script(edition, getattr(args, f"package_{edition}"))
            compare_edition(work / edition, binary, edition, script, history[edition]["cases"] if history else None)


if __name__ == "__main__":
    main()
