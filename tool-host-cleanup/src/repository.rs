use crate::snapshot::{Checked, Refusal, Snapshot, open_regular};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::{OsStr, OsString};
use std::io::{self, Write};
use std::os::unix::ffi::{OsStrExt, OsStringExt};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

fn command(root: &Path) -> Command {
    let mut cmd = Command::new("git");
    for (k, _) in std::env::vars_os() {
        if k.as_bytes().starts_with(b"GIT_") {
            cmd.env_remove(k);
        }
    }
    cmd.env("GIT_CONFIG_NOSYSTEM", "1")
        .env("GIT_CONFIG_GLOBAL", "/dev/null")
        .env("GIT_NO_LAZY_FETCH", "1")
        .env("GIT_OPTIONAL_LOCKS", "0")
        .args(["--no-replace-objects", "--literal-pathspecs", "-C"])
        .arg(root);
    cmd
}

fn read(root: &Path, args: &[&OsStr], input: &[u8], budget: Duration) -> io::Result<Vec<u8>> {
    use std::os::fd::AsFd;
    // A temporary file for stdin/stdout avoids deadlocking the Git pipes on deep
    // histories or on a large pack. wait_timeout reaps the exact child.
    use std::io::{Read, Seek};
    use wait_timeout::ChildExt;
    let mut source = tempfile::tempfile()?;
    source.write_all(input)?;
    source.rewind()?;
    let mut output = tempfile::tempfile()?;
    let mut diagnostic = tempfile::tempfile()?;
    let mut child = command(root)
        .args(args)
        .stdin(source)
        .stdout(output.as_fd().try_clone_to_owned()?)
        .stderr(diagnostic.as_fd().try_clone_to_owned()?)
        .spawn()?;
    let Some(result) = child.wait_timeout(budget)? else {
        let _ = child.kill();
        let _ = child.wait();
        return Err(io::Error::new(
            io::ErrorKind::TimedOut,
            "Git observation timed out",
        ));
    };
    if !result.success() {
        diagnostic.rewind()?;
        let mut raw = Vec::new();
        diagnostic.take(4096).read_to_end(&mut raw)?;
        return Err(io::Error::other(String::from_utf8_lossy(&raw).into_owned()));
    }
    output.rewind()?;
    let mut raw = Vec::new();
    output.read_to_end(&mut raw)?;
    Ok(raw)
}

fn git<const N: usize>(root: &Path, args: [&str; N]) -> io::Result<Vec<u8>> {
    read(root, &args.map(OsStr::new), &[], Duration::from_secs(60))
}
fn path_output(raw: Vec<u8>) -> io::Result<PathBuf> {
    Ok(PathBuf::from(OsString::from_vec(
        raw.strip_suffix(b"\n")
            .ok_or_else(|| io::Error::other("invalid Git path"))?
            .to_vec(),
    )))
}
pub fn registrations(root: &Path) -> io::Result<Vec<PathBuf>> {
    let raw = git(root, ["worktree", "list", "--porcelain", "-z"])?;
    let mut paths = Vec::new();
    for field in raw.split(|b| *b == 0) {
        if let Some(path) = field.strip_prefix(b"worktree ") {
            let path = PathBuf::from(OsStr::from_bytes(path));
            if !path.is_absolute() {
                return Err(io::Error::other("relative Git registration"));
            }
            paths.push(path);
        }
    }
    if paths.is_empty() {
        return Err(io::Error::other("empty Git inventory"));
    }
    Ok(paths)
}

pub fn is_bare(root: &Path) -> io::Result<bool> {
    match git(root, ["rev-parse", "--is-bare-repository"])?.as_slice() {
        b"true\n" => Ok(true),
        b"false\n" => Ok(false),
        _ => Err(io::Error::other("invalid Git repository kind")),
    }
}

pub fn automatic_cleanup_owner(root: &Path) -> io::Result<Option<String>> {
    #[derive(serde::Deserialize)]
    struct WorktreePolicy {
        automatic_cleanup: Option<String>,
    }

    const CONFIG: &str = ".chrono-harness/worktree.json";
    // An empty tree listing proves absence. Reading the listed object by ID
    // keeps a missing blob or a concurrent HEAD change from looking like absence.
    let entry = git(root, ["ls-tree", "--full-tree", "-z", "HEAD", "--", CONFIG])?;
    if entry.is_empty() {
        return Ok(None);
    }
    let object = entry
        .strip_suffix(format!("\t{CONFIG}\0").as_bytes())
        .and_then(|metadata| {
            metadata
                .strip_prefix(b"100644 blob ")
                .or_else(|| metadata.strip_prefix(b"100755 blob "))
        })
        .ok_or_else(|| io::Error::other("committed worktree policy is not a regular file"))?;
    let object = std::str::from_utf8(oid(object)?).unwrap();
    let bytes = git(root, ["cat-file", "blob", object])?;
    if !bytes.trim_ascii_start().starts_with(b"{") {
        return Err(io::Error::other(
            "committed worktree policy must be a JSON object",
        ));
    }
    let policy: WorktreePolicy = serde_json::from_slice(&bytes).map_err(io::Error::other)?;
    if let Some(owner) = &policy.automatic_cleanup {
        if !owner.starts_with(".chrono-harness/")
            || owner.starts_with(".chrono-harness/state/")
            || owner.contains(['\0', '\n', '\r', '\\'])
            || Path::new(owner)
                .components()
                .any(|part| !matches!(part, std::path::Component::Normal(_)))
        {
            return Err(io::Error::other("invalid automatic_cleanup policy path"));
        }
    }
    Ok(policy.automatic_cleanup)
}

pub fn remnants(main: &Path, source: &Path) -> io::Result<Vec<PathBuf>> {
    if is_bare(main)? {
        return Ok(Vec::new());
    }
    let prefix = [
        main.file_name()
            .ok_or_else(|| io::Error::other("missing main name"))?
            .as_bytes(),
        b"-",
    ]
    .concat();
    let root = main
        .parent()
        .ok_or_else(|| io::Error::other("missing main parent"))?;
    let mut siblings = Vec::new();
    for path in crate::inventory::children(root)? {
        if path
            .file_name()
            .unwrap_or_default()
            .as_bytes()
            .starts_with(&prefix)
        {
            let m = std::fs::symlink_metadata(&path)?;
            if m.is_dir() || m.is_symlink() {
                siblings.push(path);
            }
        }
    }
    if !siblings.is_empty() {
        let metadata = main.join(".git");
        let common = |p: &Path| {
            path_output(git(
                p,
                ["rev-parse", "--path-format=absolute", "--git-common-dir"],
            )?)?
            .canonicalize()
        };
        if !metadata.symlink_metadata()?.is_dir()
            || path_output(git(main, ["rev-parse", "--show-toplevel"])?)?.canonicalize()? != main
            || common(main)? != metadata
            || common(source)? != metadata
        {
            return Err(io::Error::other("main_checkout_unverifiable"));
        }
    }
    Ok(siblings)
}

fn oid(raw: &[u8]) -> io::Result<&[u8]> {
    let raw = raw.strip_suffix(b"\n").unwrap_or(raw);
    if [40, 64].contains(&raw.len()) && raw.iter().all(u8::is_ascii_hexdigit) {
        Ok(raw)
    } else {
        Err(io::Error::other("invalid Git object ID"))
    }
}
fn refs(root: &Path) -> io::Result<Vec<u8>> {
    git(root, ["for-each-ref", "--format=%(refname) %(objectname)"])
}

/// Only a path/blob pair in the retained refs or their reachable history
/// certifies recovery. git hash-object on the retained bytes checks object integrity.
pub fn recoverable(root: &Path, candidate: &Path, snapshot: &Snapshot) -> Checked<()> {
    if snapshot.blueprint.is_empty() {
        return Ok(());
    }
    let initial = refs(root)?;
    let mut roots = BTreeSet::new();
    let mut peel = Vec::new();
    for row in initial.split(|b| *b == b'\n').filter(|s| !s.is_empty()) {
        let (_, object) = row.split_at(
            row.iter()
                .position(|b| *b == b' ')
                .ok_or_else(|| io::Error::other("malformed ref"))?
                + 1,
        );
        peel.extend(oid(object)?);
        peel.extend(b"^{commit}\n");
    }
    let answer = read(
        root,
        &["cat-file", "--batch-check=%(objectname) %(objecttype)"].map(OsStr::new),
        &peel,
        Duration::from_secs(60),
    )?;
    for row in answer.split(|b| *b == b'\n') {
        if let Some(raw) = row.strip_suffix(b" commit") {
            roots.insert(oid(raw)?.to_vec());
        }
    }
    if roots.is_empty() {
        return Err(Refusal::Kept("blueprint_unrecoverable"));
    }
    let input = roots
        .iter()
        .flat_map(|object| object.iter().copied().chain([b'\n']))
        .collect::<Vec<_>>();
    let mut wanted = BTreeMap::new();
    for path in &snapshot.blueprint {
        let file = open_regular(&candidate.join(path))?;
        let output = command(root)
            .args(["hash-object", "--stdin", "--no-filters"])
            .stdin(file)
            .output()?;
        if !output.status.success() {
            return Err(Refusal::Kept("recovery_unverifiable"));
        }
        wanted.insert(path.clone(), oid(&output.stdout)?.to_vec());
    }
    let mut missing = wanted.clone();
    let history = read(
        root,
        &["rev-list", "--max-count=32", "--stdin"].map(OsStr::new),
        &input,
        Duration::from_secs(60),
    )?;
    let commits: BTreeSet<_> = roots
        .iter()
        .take(16)
        .map(Vec::as_slice)
        .chain(history.split(|b| *b == b'\n').filter(|p| !p.is_empty()))
        .collect();
    for commit in commits {
        let args = [
            "ls-tree",
            "-r",
            "-z",
            "--full-tree",
            std::str::from_utf8(oid(commit)?).unwrap(),
            "--",
            "Blueprint",
        ];
        let tree = git(root, args)?;
        for row in tree.split(|b| *b == 0).filter(|p| !p.is_empty()) {
            let (metadata, tail) = row.split_at(
                row.iter()
                    .position(|b| *b == b'\t')
                    .ok_or(Refusal::Kept("recovery_unverifiable"))?,
            );
            let path = &tail[1..];
            let fields = metadata.split(|b| *b == b' ').collect::<Vec<_>>();
            if fields.len() != 3 {
                return Err(Refusal::Kept("recovery_unverifiable"));
            }
            let path = Path::new(OsStr::from_bytes(path));
            if fields[1] == b"blob" && missing.get(path).is_some_and(|v| v == fields[2]) {
                missing.remove(path);
            }
        }
        if missing.is_empty() {
            break;
        }
    }
    if missing.len() > 128 {
        return Err(Refusal::Kept("recovery_search_limit"));
    }
    let deadline = Instant::now() + Duration::from_secs(120);
    for (path, object) in missing {
        let query = format!("--find-object={}", std::str::from_utf8(&object).unwrap());
        let mut args: Vec<_> = [
            "log",
            "--full-history",
            "-m",
            "--raw",
            "-z",
            "--no-abbrev",
            "--no-renames",
            "--no-ext-diff",
            "--no-textconv",
            "--format=",
            "--max-count=1",
            &query,
            "--stdin",
            "--",
        ]
        .into_iter()
        .map(OsStr::new)
        .collect();
        args.push(path.as_os_str());
        let budget = deadline
            .saturating_duration_since(Instant::now())
            .min(Duration::from_secs(15));
        let diff = read(root, &args, &input, budget).map_err(|e| {
            if e.kind() == io::ErrorKind::TimedOut {
                Refusal::Kept("recovery_search_limit")
            } else {
                Refusal::Error(e)
            }
        })?;
        let mut rows = diff.split_terminator_byte();
        let mut found = false;
        while let Some(metadata) = rows.next() {
            let name = rows.next().ok_or(Refusal::Kept("recovery_unverifiable"))?;
            let fields = metadata
                .trim_ascii_start()
                .strip_prefix(b":")
                .unwrap_or_default()
                .split(|b| *b == b' ')
                .collect::<Vec<_>>();
            if fields.len() != 5 || name != path.as_os_str().as_bytes() {
                return Err(Refusal::Kept("recovery_unverifiable"));
            }
            let blob_mode = crate::policy::retained_blob_mode;
            found |= blob_mode(fields[0]) && fields[2] == object
                || blob_mode(fields[1]) && fields[3] == object;
        }
        if !found {
            return Err(Refusal::Kept("blueprint_unrecoverable"));
        }
    }
    for object in wanted.values().collect::<BTreeSet<_>>() {
        let mut cat = command(root)
            .args(["cat-file", "blob"])
            .arg(OsStr::from_bytes(object))
            .stdout(Stdio::piped())
            .spawn()?;
        let result = command(root)
            .args(["hash-object", "--stdin", "--no-filters"])
            .stdin(cat.stdout.take().unwrap())
            .output()?;
        if !cat.wait()?.success()
            || !result.status.success()
            || oid(&result.stdout)? != object.as_slice()
        {
            return Err(Refusal::Kept("blueprint_unrecoverable"));
        }
    }
    if refs(root)? != initial {
        return Err(Refusal::Kept("recovery_unverifiable"));
    }
    Ok(())
}

trait Records {
    fn split_terminator_byte(&self) -> impl Iterator<Item = &[u8]>;
}
impl Records for [u8] {
    fn split_terminator_byte(&self) -> impl Iterator<Item = &[u8]> {
        self.split(|b| *b == 0).filter(|row| !row.is_empty())
    }
}
