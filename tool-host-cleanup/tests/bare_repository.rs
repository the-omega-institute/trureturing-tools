use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::Path;
use std::process::Command;

fn git(root: &Path, args: &[&str]) {
    let output = Command::new("git")
        .current_dir(root)
        .args(args)
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
}

#[test]
fn cleanup_uses_a_linked_host_when_the_primary_repository_is_bare() {
    let fixture = tempfile::tempdir().unwrap();
    let root = fixture.path();
    let main = root.join("main");
    fs::create_dir(&main).unwrap();
    git(&main, &["init", "-q"]);
    git(
        &main,
        &[
            "-c",
            "user.name=Fixture",
            "-c",
            "user.email=fixture@invalid",
            "-c",
            "commit.gpgsign=false",
            "commit",
            "--allow-empty",
            "-qm",
            "initial",
        ],
    );
    git(&main, &["config", "core.bare", "true"]);
    let linked = root.join("linked");
    git(
        &main,
        &[
            "worktree",
            "add",
            "-q",
            "-b",
            "shared",
            linked.to_str().unwrap(),
        ],
    );
    let unrelated = root.join("main-elsewhere");
    fs::create_dir(&unrelated).unwrap();
    let sentinel = unrelated.join("keep");
    fs::write(&sentinel, "unrelated file").unwrap();
    let worktree_program = root.join("check-worktree-host");
    fs::write(
        &worktree_program,
        "#!/bin/sh\n[ \"$2\" = --host-root ] && [ \"$PWD\" = \"$3\" ] && [ -f .git ]\n",
    )
    .unwrap();
    fs::set_permissions(&worktree_program, fs::Permissions::from_mode(0o700)).unwrap();

    for repository in [&linked, &main] {
        let output = Command::new(env!("CARGO_BIN_EXE_trureturing-host-cleanup"))
            .current_dir(&linked)
            .arg("clean")
            .arg("--repository")
            .arg(repository)
            .arg("--worktree-program")
            .arg(&worktree_program)
            .arg("--codex-home")
            .arg(root.join("codex"))
            .arg("--sshx-home")
            .arg(root.join("sshx"))
            .arg("--tmp-root")
            .arg(root.join("temporary"))
            .env("TMPDIR", root)
            .output()
            .unwrap();
        assert!(
            output.status.success(),
            "{}\n{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        assert!(sentinel.is_file());
    }
}
