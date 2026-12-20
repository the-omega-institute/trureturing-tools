"""Exercise the compiled owner with the published native Worktree release on a hosted runner."""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from automatic_cleanup import exercise_automatic_cleanup

ROOT = Path(os.environ["RUNNER_TEMP"]).resolve()
if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted":
    raise RuntimeError("this integration fixture needs an ephemeral GitHub-hosted runner")
binary, worktree, config, report = (Path(s).resolve() for s in sys.argv[1:])
report.mkdir(exist_ok=True)

def git(repo, *args, env=None):
    return subprocess.check_output(["git","-C",repo,*args],env=env,text=True).strip()

def write(path, data):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_bytes(data)
    return path

def age(path):
    old = time.time() - 3*86400
    for item in sorted(path.rglob("*"), key=lambda p: len(p.parts), reverse=True) if path.is_dir() else []:
        os.utime(item,(old,old),follow_symlinks=False)
    os.utime(path,(old,old),follow_symlinks=False)

with tempfile.TemporaryDirectory(dir=ROOT,prefix=".artifact-cleanup-",suffix=".noindex") as directory:
    base=Path(directory).resolve()
    assert base.parent==ROOT
    (base/".metadata_never_index").touch()
    repo=base/"host"
    repo.mkdir()
    write(repo/".chrono-harness/worktree.json", config.read_bytes())
    blueprint=b"retained proof\n"
    write(repo/"Blueprint/claim.md",blueprint)
    git(repo,"init","-q")
    git(repo,"config","user.name","Host cleanup fixture")
    git(repo,"config","user.email","fixture@invalid")
    git(repo,"add",".")
    git(repo,"commit","-qm","Preserve fixture")
    git(repo,"update-ref","refs/remotes/origin/dev","HEAD")
    old_env=os.environ|{"GIT_AUTHOR_DATE":"2001-01-01T00:00:00Z","GIT_COMMITTER_DATE":"2001-01-01T00:00:00Z"}
    commit=git(repo,"commit-tree",git(repo,"rev-parse","HEAD^{tree}"),"-m","Old worktree",env=old_env)
    for name in ("old-clean","old-dirty","old-locked"):
        git(repo,"worktree","add","-q","-b",name,base/name,commit)
    dirty=write(base/"old-dirty/Blueprint/claim.md",b"new proof\n")
    git(repo,"worktree","lock","--reason","owned fixture",base/"old-locked")
    refs=git(repo,"for-each-ref","--format=%(refname):%(objectname)")
    codex,sshx,temp=base/"codex",base/"sshx",base/"explicit temp"
    outside=write(base/"outside/sentinel",b"external\n")
    fresh=write(temp/"recent",b"recent")
    link=temp/"link"
    link.symlink_to(outside)
    active_file=write(temp/"held",b"held contents")
    old=[write(codex/"log/expired.log",b"old"),write(sshx/("a"*24),b"old"),write(temp/"expired",b"old")]
    eligible=base/"host-recoverable"
    write(eligible/"Blueprint/claim.md",blueprint)
    write(eligible/".lake/build/Example.olean",b"generated")
    remaining=base/"host-remaining"
    unknown=write(remaining/"Blueprint/claim.md",b"unique bytes")
    cache=write(remaining/".lake/build/Example.olean",b"generated").parent
    watched=base/"host-protected"
    guarded=write(watched/".lake/build/Example.olean",b"guarded")
    staging=write(repo/".lake/.release-expired/build/Example.olean",b"staged").parents[1]
    backup=write(repo/".lake/.release-backup-data/build/Example.olean",b"backup")
    recent_stage=write(repo/".lake/.release-active/build/Example.olean",b"new")
    group=codex/"sessions/2026/01/done"
    write(group/"rollout-first.jsonl",b"old")
    write(group/"rollout-second.jsonl",b"old")
    mixed=codex/"sessions/2026/01/mixed"
    loose=write(mixed/"rollout-old.jsonl",b"old")
    mixed_keep=write(mixed/"keep.txt",b"unknown file")
    old.extend([group,loose])
    for path in [*old,active_file,eligible,remaining,watched,staging,backup.parents[1]]:age(path)
    old.extend([eligible,cache,staging])
    protected=[outside,fresh,active_file,link,unknown,dirty,guarded,backup,recent_stage,mixed_keep]
    before={p:hashlib.sha256(p.read_bytes()).hexdigest() for p in protected}
    # Same file address used by the real Lean cache owner.
    lock_dir=Path.home()/".cache/stratalint-lean-cache-guards"
    lock_dir.mkdir(parents=True,exist_ok=True)
    guard=lock_dir/(hashlib.sha256(str((watched/".lake").resolve()).encode()).hexdigest()+".lock")
    scratch=base/"runtime"
    scratch.mkdir()
    args=[binary,"clean","--repository",repo,"--base","display only","--worktree-program",worktree,
          "--codex-home",codex,"--sshx-home",sshx,"--tmp-root",temp,"--verbose"]
    facts={}
    with active_file.open("rb") as active, guard.open("a+b") as lock:
        fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
        for phase in ("preview","execute","repeat"):
            argv=args + ([] if phase=="preview" else ["--delete"])
            p=subprocess.run(argv,cwd=repo,env=os.environ|{"TMPDIR":str(scratch)},capture_output=True)
            (report/(phase+".stdout")).write_bytes(p.stdout)
            (report/(phase+".stderr")).write_bytes(p.stderr)
            events=[json.loads(line) for line in p.stdout.splitlines() if line.startswith(b"{")]
            summary,=[row for row in events if row.get("event")=="host_cleanup_summary"]
            print(phase,p.returncode,summary,flush=True)
            assert p.returncode==0 and summary["status"]=="succeeded"
            for path in old:assert path.exists()==(phase=="preview"), (phase,path)
            assert all(hashlib.sha256(p.read_bytes()).hexdigest()==v for p,v in before.items())
            assert link.is_symlink() and (base/"old-clean").exists()==(phase=="preview")
            assert (base/"old-locked").exists() and git(repo,"for-each-ref","--format=%(refname):%(objectname)")==refs
            facts[phase]={"exit":p.returncode,"summary":summary,"present":{str(p.relative_to(base)):p.exists() for p in old+protected},
                          "stdout":hashlib.sha256(p.stdout).hexdigest(),"stderr":hashlib.sha256(p.stderr).hexdigest()}
    # A failed inventory and the worktree refusal have separate evidence. A
    # broken Codex log root must leave the external sentinel intact while the
    # independent temporary candidate still disappears.
    (codex/"log").rmdir()
    (codex/"log").symlink_to(outside.parent,target_is_directory=True)
    independent=write(temp/"independent",b"independent")
    age(independent)
    broken=subprocess.run(args+["--delete"],cwd=repo,env=os.environ|{"TMPDIR":str(scratch)},capture_output=True)
    (report/"inventory-failure.stdout").write_bytes(broken.stdout)
    (report/"inventory-failure.stderr").write_bytes(broken.stderr)
    events=[json.loads(line) for line in broken.stdout.splitlines() if line.startswith(b"{")]
    summary,=[e for e in events if e.get("event")=="host_cleanup_summary"]
    assert broken.returncode==1 and summary["status"]=="failed" and summary["worktree_exit"]==0 and summary["inventory_error"]
    assert not independent.exists() and outside.read_bytes()==b"external\n"
    assert any(e.get("path")==str(independent) and e.get("action")=="removed" for e in events)
    (report/"qualified.json").write_text(json.dumps(facts,indent=2)+"\n")

    # Exercise bare primaries in the same isolated Linux PID namespace as the
    # other hosted cases, using the real registered-worktree component.
    bare=base/"bare-main"
    git(repo,"clone","-q","--bare",repo,bare)
    git(bare,"update-ref","refs/remotes/origin/dev","HEAD")
    linked=base/"bare-linked"
    retained=base/"bare-locked"
    git(bare,"worktree","add","-q","-b","bare-linked",linked)
    git(bare,"worktree","add","-q","-b","bare-locked",retained,commit)
    git(bare,"worktree","lock","--reason","owned fixture",retained)
    sibling=base/"bare-main-elsewhere"
    sentinel=write(sibling/"Blueprint/claim.md",blueprint)
    age(sibling)
    bare_refs=git(bare,"for-each-ref","--format=%(refname):%(objectname)")
    registrations=git(bare,"worktree","list","--porcelain")
    bare_temp=base/"bare-temp"
    for repository in (linked,bare):
        expired=write(bare_temp/"expired",b"old")
        age(expired)
        bare_args=[binary,"clean","--repository",repository,"--base","display only","--worktree-program",worktree,
                   "--codex-home",base/"bare-codex","--sshx-home",base/"bare-sshx","--tmp-root",bare_temp,"--verbose"]
        for phase,action in (("preview","would_remove"),("execute","removed")):
            argv=bare_args + ([] if phase=="preview" else ["--delete"])
            p=subprocess.run(argv,cwd=repository,env=os.environ|{"TMPDIR":str(scratch)},capture_output=True)
            label=repository.name+"-"+phase
            (report/(label+".stdout")).write_bytes(p.stdout)
            (report/(label+".stderr")).write_bytes(p.stderr)
            events=[json.loads(line) for line in p.stdout.splitlines() if line.startswith(b"{")]
            summary,=[row for row in events if row.get("event")=="host_cleanup_summary"]
            print(label,p.returncode,summary,flush=True)
            assert p.returncode==0 and summary["status"]=="succeeded" and summary["worktree_exit"]==0
            assert any(e.get("event")=="host_cleanup_item" and e.get("path")==str(expired) and e.get("action")==action for e in events)
            assert expired.exists()==(phase=="preview")
            assert sentinel.read_bytes()==blueprint
            assert all((tree/".git").is_file() and (tree/"Blueprint/claim.md").read_bytes()==blueprint for tree in (linked,retained))
            assert git(bare,"worktree","list","--porcelain")==registrations
            assert git(bare,"for-each-ref","--format=%(refname):%(objectname)")==bare_refs

exercise_automatic_cleanup(binary, config, directory=ROOT)
