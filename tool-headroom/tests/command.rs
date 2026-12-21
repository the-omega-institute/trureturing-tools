#![cfg(unix)]

use std::{
    fs,
    io::Write,
    os::unix::fs::{PermissionsExt, symlink},
    path::{Path, PathBuf},
    process::{Command, Output},
};

use flate2::{Compression, GzBuilder};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use tempfile::TempDir;

const BIN: &str = env!("CARGO_BIN_EXE_trureturing-tool-headroom");
const RULE: &str = "tools/StrataLint.Engine/Rules/RepositoryRules.Structure.cs";
const DESCRIPTOR: &str = "Meta/headroom-input.json";
const PROJECTION: &str = "Meta/headroom-input.json.gz";
const INSTALLER: &str = ".github/scripts/install-tools.py";
const SOURCE_A: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const SOURCE_B: &str = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
const RULE_BYTES: &[u8] =
    b"const int ArtifactHardLineLimit = 3;\nconst int DirectoryFileLimit = 2;\n";

struct Repo(TempDir);

impl Repo {
    fn new() -> Self {
        let repo = Self(tempfile::tempdir().unwrap());
        repo.git(&["init", "-q", "--template="]);
        repo.git(&["config", "user.name", "Fixture"]);
        repo.git(&["config", "user.email", "fixture@example.invalid"]);
        repo
    }

    fn path(&self) -> &Path {
        self.0.path()
    }

    fn git(&self, args: &[&str]) -> String {
        let output = Command::new("git")
            .args(args)
            .current_dir(self.path())
            .output()
            .unwrap();
        assert!(output.status.success(), "{args:?}: {:?}", output);
        String::from_utf8(output.stdout).unwrap().trim().to_owned()
    }

    fn put(&self, name: &str, bytes: impl AsRef<[u8]>) -> PathBuf {
        let path = self.path().join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, bytes).unwrap();
        path
    }

    fn commit(&self, paths: &[&str]) -> String {
        let mut args = vec!["add", "--"];
        args.extend_from_slice(paths);
        self.git(&args);
        self.git(&["commit", "-qm", "fixture"]);
        self.git(&["rev-parse", "HEAD"])
    }

    fn run(&self, args: &[&str]) -> Output {
        Command::new(BIN)
            .args(args)
            .current_dir(self.path())
            .output()
            .unwrap()
    }

    fn pin(&self, digest: &str) {
        let pin = json!({"version": "v0.1.0", "sha256": digest});
        self.put("Meta/tools-release.json", pin.to_string());
    }

    fn cache(&self, digest: &str, bytes: &[u8]) -> PathBuf {
        self.put(&format!("build/tools-releases/{digest}.tar.gz"), bytes)
    }

    fn declare(&self, source: &str, body: &Value) -> (String, Vec<u8>) {
        let bytes = gzip(&serde_json::to_vec(body).unwrap());
        let binding = json!({
            "schema": 1, "source": source, "path": PROJECTION, "sha256": digest(&bytes)
        });
        let descriptor = binding.to_string();
        self.put(DESCRIPTOR, &descriptor);
        self.put(PROJECTION, &bytes);
        (descriptor, bytes)
    }
}

fn digest(bytes: &[u8]) -> String {
    format!("{:x}", Sha256::digest(bytes))
}

fn gzip(bytes: &[u8]) -> Vec<u8> {
    let mut encoder = GzBuilder::new()
        .mtime(0)
        .write(Vec::new(), Compression::fast());
    encoder.write_all(bytes).unwrap();
    encoder.finish().unwrap()
}

fn received(output: Output) -> String {
    assert!(output.status.success(), "{output:?}");
    assert!(output.stderr.is_empty(), "{output:?}");
    String::from_utf8(output.stdout).unwrap()
}

fn rejected(output: Output, code: i32, message: &str) {
    assert_eq!(output.status.code(), Some(code), "{output:?}");
    assert!(output.stdout.is_empty(), "{output:?}");
    assert!(
        String::from_utf8_lossy(&output.stderr).contains(message),
        "{output:?}"
    );
}

fn body(source: &str, limits: [u64; 2], count: u64) -> Value {
    json!({
        "schema": 1, "source": source,
        "limits": limits, "limit_source_sha256": digest(RULE_BYTES),
        "lines": [
            [RULE.strip_prefix("tools/").unwrap(), json!(2)],
            ["src/Example.cs", json!(count)],
        ],
    })
}

fn append(tar: &mut tar::Builder<Vec<u8>>, path: &str, mode: u32, bytes: &[u8]) {
    let mut header = tar::Header::new_ustar();
    header.set_size(bytes.len() as u64);
    header.set_mode(mode);
    tar.append_data(&mut header, path, bytes).unwrap();
}

fn archive(count: usize) -> Vec<u8> {
    let mut tar = tar::Builder::new(Vec::new());
    append(&mut tar, RULE, 0o644, RULE_BYTES);
    append(
        &mut tar,
        "tools/src/Example.cs",
        0o755,
        &b"\n".repeat(count),
    );
    let mut header = tar::Header::new_ustar();
    header.set_entry_type(tar::EntryType::Symlink);
    header.set_size(0);
    tar.append_link(&mut header, "tools/src/ignored.cs", "Example.cs")
        .unwrap();
    gzip(&tar.into_inner().unwrap())
}

#[test]
fn tracked_tree_reports_strict_margin_signed_headroom_ties_and_lf_bytes() {
    let repo = Repo::new();
    repo.put(RULE, RULE_BYTES);
    repo.put("tools/dir/B.cs", b"\n\n\nunterminated");
    let executable = repo.put("tools/dir/A.cs", b"\n\n\n");
    fs::set_permissions(executable, fs::Permissions::from_mode(0o755)).unwrap();
    repo.put("tools/dir/Deep/Over.cs", b"\n\n\n\n");
    repo.put("tools/dir/NoLf.cs", b"unterminated");
    repo.put("tools/dir/Excluded.CS", b"\n\n\n\n");
    repo.put("tools/dir/helper.sh", b"\n\n\n");
    symlink("A.cs", repo.path().join("tools/dir/Linked.cs")).unwrap();
    let rev = repo.commit(&["tools"]);
    repo.git(&["update-ref", "refs/remotes/origin/dev", &rev]);

    repo.put(RULE, b"not a capacity rule");
    repo.put("tools/dir/A.cs", b"actual working file");
    repo.put("tools/dir/untracked.cs", b"\n\n\n");
    repo.git(&["add", "tools/dir/A.cs"]);
    let output = Command::new(BIN)
        .args(["HEAD", "1"])
        .current_dir(repo.path().join("tools/dir"))
        .output()
        .unwrap();
    assert_eq!(
        received(output),
        "rev=HEAD  行数硬线=3  目录上限=2  报告阈值=余量<1\n\
         --- 文件(按余量升序) ---\n\
         \x20 余量  -1     4 行  dir/Deep/Over.cs\n\
         \x20 余量   0     3 行  dir/A.cs\n\
         \x20 余量   0     3 行  dir/B.cs\n\
         \x20 余量   0     3 行  dir/helper.sh\n\
         --- 目录(按余量升序) ---\n\
         \x20 余量  -1    3 个  dir\n"
    );

    let zero = received(repo.run(&["HEAD", "0"]));
    assert!(!zero.contains("dir/A.cs"));
    assert!(zero.contains("余量  -1     4 行"));
    let all = received(repo.run(&["HEAD", "  +٠_٤  "]));
    assert!(all.contains("报告阈值=余量<4"));
    assert!(all.contains("余量   3     0 行  dir/NoLf.cs"));
    assert!(received(repo.run(&[])).starts_with("rev=origin/dev"));
    assert!(received(repo.run(&["--selftest"])).ends_with("SELFTEST_PASS\n"));
}

#[test]
fn historical_digest_is_checked_for_the_consumed_archive_and_cold_cache() {
    let repo = Repo::new();
    let bytes = archive(4);
    let sha = digest(&bytes);
    repo.pin(&sha);
    repo.put(RULE, b"bad tracked rule, pin takes precedence");
    repo.commit(&["Meta", "tools"]);
    let tree = repo.git(&["rev-parse", "HEAD^{tree}"]);

    let cache = repo.cache(&sha, b"untrusted cache contents");
    rejected(repo.run(&["HEAD"]), 2, "tools release digest mismatch");
    fs::remove_file(&cache).unwrap();
    repo.put("provided.tar.gz", &bytes);
    repo.put(
        INSTALLER,
        format!(
            "from pathlib import Path\nimport sys\n\
             assert sys.argv[1:] == ['--cache-revision', '{tree}']\n\
             Path('build/tools-releases/{sha}.tar.gz').write_bytes(Path('provided.tar.gz').read_bytes())\n"
        ),
    );
    let cold = received(repo.run(&["HEAD", "2"]));
    assert!(cache.is_file());
    assert!(cold.contains("余量  -1     4 行  src/Example.cs"));
    assert!(cold.contains("余量   1    1 个  src"));
    assert!(!cold.contains("ignored.cs"));
    fs::remove_file(repo.path().join(INSTALLER)).unwrap();
    assert_eq!(received(repo.run(&["HEAD", "2"])), cold);

    // The installer may return success while writing bytes with a different digest.
    fs::remove_file(&cache).unwrap();
    repo.put(
        INSTALLER,
        format!("from pathlib import Path\nPath('build/tools-releases/{sha}.tar.gz').write_bytes(b'wrong')\n"),
    );
    rejected(repo.run(&["HEAD"]), 2, "tools release digest mismatch");
}

#[test]
fn declared_data_selects_revision_and_rolls_back_without_tools_or_cache() {
    let repo = Repo::new();
    let (descriptor, bytes) = repo.declare(SOURCE_A, &body(SOURCE_A, [3, 2], 4));
    let current = repo.commit(&["Meta"]);
    let first = received(repo.run(&["HEAD", "1"]));
    assert!(first.contains("余量  -1     4 行  src/Example.cs"));

    repo.declare(SOURCE_B, &body(SOURCE_B, [6, 5], 2));
    let previous = repo.commit(&["Meta"]);
    let rollback = received(repo.run(&["HEAD", "1"]));
    assert!(rollback.contains("行数硬线=6  目录上限=5"));
    assert!(!rollback.contains("src/Example.cs"));

    repo.put(DESCRIPTOR, descriptor);
    repo.put(PROJECTION, bytes);
    let restored = repo.commit(&["Meta"]);
    assert_ne!(current, restored);
    repo.put(DESCRIPTOR, b"working tree should be ignored");
    repo.put(PROJECTION, b"working data should be ignored");
    assert_eq!(received(repo.run(&["HEAD", "1"])), first);
    assert_eq!(
        received(repo.run(&[&previous, "1"])),
        rollback.replacen("HEAD", &previous, 1)
    );
    assert!(!repo.path().join("tools").exists());
    assert!(!repo.path().join("build").exists());
}

#[test]
fn malformed_declaration_fails_closed_before_a_valid_historical_pin() {
    let repo = Repo::new();
    let bytes = archive(4);
    let sha = digest(&bytes);
    repo.pin(&sha);
    repo.cache(&sha, &bytes);
    repo.put(DESCRIPTOR, b"{");
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "HEADROOM_LIMITS_UNREADABLE");

    repo.declare(SOURCE_A, &body(SOURCE_A, [3, 2], 4));
    repo.put(PROJECTION, b"replacement");
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "survey input digest mismatch");

    repo.declare(SOURCE_A, &body(SOURCE_B, [3, 2], 4));
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "survey input identity mismatch");

    let mut malformed = body(SOURCE_A, [3, 2], 4);
    malformed["lines"]
        .as_array_mut()
        .unwrap()
        .push(json!(["src/Example.cs", 4]));
    repo.declare(SOURCE_A, &malformed);
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "unordered survey path");

    fs::remove_file(repo.path().join(PROJECTION)).unwrap();
    symlink("untracked.json.gz", repo.path().join(PROJECTION)).unwrap();
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "must be a regular file");
    fs::remove_file(repo.path().join(PROJECTION)).unwrap();
    repo.commit(&["Meta"]);
    rejected(repo.run(&["HEAD"]), 2, "missing declared survey input");

    fs::remove_file(repo.path().join(DESCRIPTOR)).unwrap();
    repo.commit(&["Meta"]);
    assert!(received(repo.run(&["HEAD"])).contains("src/Example.cs"));
}

#[test]
fn exports_bind_canonical_git_or_recorded_installed_bytes_and_are_replayable() {
    let producer = Repo::new();
    producer.put("LICENSE", b"license");
    producer.put(RULE, RULE_BYTES);
    producer.put("tools/src/Example.cs", b"\n\nunterminated");
    let source = producer.commit(&["LICENSE", "tools"]);
    producer.put(RULE, b"dirty worktree");
    received(producer.run(&["export", "--source", &source, "--output-dir", "tree-out"]));
    rejected(
        producer.run(&["export", "--source", "HEAD", "--output-dir", "invalid"]),
        2,
        "full Tools commit ID",
    );

    let bytes = archive(5);
    producer.put("release.tar.gz", &bytes);
    let pin = json!({"source_sha": source, "sha256": digest(&bytes)});
    producer.put("release-pin.json", pin.to_string());
    received(producer.run(&[
        "export",
        "--archive",
        "release.tar.gz",
        "--pin",
        "release-pin.json",
        "--output-dir",
        "archive-out",
    ]));

    let payload = |dir: &str| {
        let directory = producer.path().join(dir);
        let descriptor: Value =
            serde_json::from_slice(&fs::read(directory.join("headroom-input.json")).unwrap())
                .unwrap();
        assert_eq!(descriptor["path"], "Meta/headroom-input.rows.json");
        let payload = fs::read(directory.join("headroom-input.rows.json")).unwrap();
        assert_eq!(descriptor["sha256"], digest(&payload));
        serde_json::from_str::<Value>(std::str::from_utf8(&payload).unwrap()).unwrap()
    };
    assert_eq!(payload("tree-out"), body(&source, [3, 2], 2));
    assert_eq!(payload("archive-out"), body(&source, [3, 2], 5));

    let host = Repo::new();
    for name in [DESCRIPTOR, "Meta/headroom-input.rows.json"] {
        let file = producer
            .path()
            .join("archive-out")
            .join(name.strip_prefix("Meta/").unwrap());
        host.put(name, fs::read(file).unwrap());
    }
    host.commit(&["Meta"]);
    assert!(received(host.run(&["HEAD", "0"])).contains("余量  -2     5 行  src/Example.cs"));

    let descriptor: Value =
        serde_json::from_slice(&fs::read(host.path().join(DESCRIPTOR)).unwrap()).unwrap();
    assert_eq!(descriptor["archive_sha256"], digest(&bytes));
    // Same review source, different installed bytes. The ordinary pin must win.
    let newer = archive(9);
    let newer_digest = digest(&newer);
    host.cache(&newer_digest, &newer);
    host.put(
        "Meta/tools-release.json",
        json!({"source_sha": source, "sha256": newer_digest}).to_string(),
    );
    host.commit(&["Meta"]);
    assert!(received(host.run(&["HEAD", "0"])).contains("余量  -6     9 行  src/Example.cs"));
    host.put("Meta/tools-release.json", pin.to_string());
    host.commit(&["Meta"]);
    // Matching authenticated projection works without the aggregate in the cache.
    assert!(received(host.run(&["HEAD", "0"])).contains("余量  -2     5 行  src/Example.cs"));

    producer.put("release.tar.gz", b"substituted bytes");
    rejected(
        producer.run(&[
            "export",
            "--archive",
            "release.tar.gz",
            "--pin",
            "release-pin.json",
            "--output-dir",
            "invalid",
        ]),
        2,
        "tools release digest mismatch",
    );
    assert!(!producer.path().join("invalid").exists());
}

#[test]
fn invalid_arguments_and_source_less_revisions_exit_with_empty_stdout() {
    let repo = Repo::new();
    repo.put("unrelated", b"unrelated");
    repo.commit(&["unrelated"]);
    rejected(
        repo.run(&["HEAD"]),
        2,
        "selected source has no capacity rule",
    );
    rejected(repo.run(&["--output"]), 2, "cannot resolve Git revision");
    rejected(repo.run(&["--selftest"]), 1, "HEADROOM_LIMITS_UNREADABLE");

    repo.put(RULE, RULE_BYTES);
    repo.commit(&["tools"]);
    rejected(repo.run(&["HEAD", "abc"]), 2, "invalid literal for int()");
    rejected(repo.run(&["HEAD", "1__2"]), 2, "invalid literal for int()");
    rejected(repo.run(&["HEAD", "50", "extra"]), 2, "too many arguments");
    let margin = "170141183460469231731687303715884105728";
    assert!(received(repo.run(&["HEAD", margin])).contains(RULE.strip_prefix("tools/").unwrap()));
    let margin = format!("-{margin}");
    assert_eq!(received(repo.run(&["HEAD", &margin])).lines().count(), 3);
}
