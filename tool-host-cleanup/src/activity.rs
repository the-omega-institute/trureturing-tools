use crate::inventory::children;
use std::collections::BTreeSet;
use std::ffi::{OsStr, OsString};
use std::fs;
use std::io;
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::process::Command;

fn resolved_path(path: &Path) -> io::Result<PathBuf> {
    match path.canonicalize() {
        Ok(actual) => Ok(actual),
        // lsof and ps include names under sandboxed macOS application directories.
        // Like realpath(strict=False), keep the unreadable suffix attached to its
        // resolved parent. The kernel path itself stays in the protection set.
        Err(e)
            if matches!(
                e.kind(),
                io::ErrorKind::NotFound
                    | io::ErrorKind::PermissionDenied
                    | io::ErrorKind::NotADirectory
            ) =>
        {
            let Some(parent) = path.parent() else {
                return Err(e);
            };
            Ok(resolved_path(parent)?.join(path.file_name().ok_or(e)?))
        }
        Err(e) => Err(e),
    }
}

#[cfg(target_os = "linux")]
fn open_paths() -> io::Result<Vec<PathBuf>> {
    use std::os::unix::fs::MetadataExt;
    fn gone(e: &io::Error) -> bool {
        matches!(e.raw_os_error(), Some(libc::ENOENT | libc::ESRCH))
    }
    fn terminal(path: &Path) -> io::Result<bool> {
        fn zombie(path: &Path) -> io::Result<bool> {
            let status = fs::read_to_string(path.join("status"))?;
            let value = |name: &str| {
                status
                    .lines()
                    .find_map(|line| line.strip_prefix(name))
                    .map(str::trim)
            };
            Ok(matches!(
                value("State:").and_then(|s| s.split_whitespace().next()),
                Some("Z" | "X")
            ) && value("Threads:") == Some("1"))
        }
        if !zombie(path)? {
            return Ok(false);
        }
        let tasks = children(&path.join("task"))?;
        Ok(tasks.len() == 1 && tasks[0].file_name() == path.file_name() && zombie(&tasks[0])?)
    }
    let mut observed = Vec::new();
    let me = unsafe { libc::getuid() };
    for entry in fs::read_dir("/proc")? {
        let proc = entry?.path();
        if !proc
            .file_name()
            .unwrap_or_default()
            .as_bytes()
            .iter()
            .all(u8::is_ascii_digit)
        {
            continue;
        }
        match fs::metadata(&proc) {
            Ok(info) if info.uid() != me => continue,
            Err(e) if gone(&e) => continue,
            other => {
                other?;
            }
        }
        let collect = || -> io::Result<Vec<PathBuf>> {
            let mut paths = Vec::new();
            for entry in fs::read_dir(proc.join("fd"))? {
                match fs::read_link(entry?.path()) {
                    Ok(path) => paths.push(path),
                    Err(e) if gone(&e) => {}
                    Err(e) => return Err(e),
                }
            }
            paths.push(fs::read_link(proc.join("cwd"))?);
            Ok(paths)
        };
        match collect() {
            Ok(paths) => observed.extend(paths),
            Err(error) => {
                match fs::metadata(&proc) {
                    Err(e) if gone(&e) => continue,
                    Err(e) => return Err(e),
                    Ok(_) => {}
                }
                if terminal(&proc).unwrap_or(false) {
                    continue;
                }
                if matches!(fs::metadata(&proc), Err(e) if gone(&e)) {
                    continue;
                }
                return Err(io::Error::other(format!(
                    "linux_activity_unavailable {}: {error}",
                    proc.display()
                )));
            }
        }
    }
    Ok(observed)
}

#[cfg(target_os = "macos")]
fn open_paths() -> io::Result<Vec<PathBuf>> {
    let result = Command::new("lsof")
        .args([
            "-nP",
            "-l",
            "-a",
            "-u",
            &unsafe { libc::getuid() }.to_string(),
            "-F0ftn",
        ])
        .output()?;
    if result.status.code() == Some(1) && result.stdout.is_empty() && result.stderr.is_empty() {
        return Ok(vec![]);
    }
    if !result.status.success() || result.stdout.is_empty() {
        return Err(io::Error::other(format!(
            "activity_unobservable: {}",
            String::from_utf8_lossy(&result.stderr)
        )));
    }
    Ok(result
        .stdout
        .split(|b| *b == 0)
        .filter_map(|row| {
            let raw = row.strip_prefix(b"n")?;
            raw.starts_with(b"/")
                .then(|| PathBuf::from(OsStr::from_bytes(raw)))
        })
        .collect())
}

pub fn observe(codex: &Path, scope: Option<&Path>) -> io::Result<BTreeSet<PathBuf>> {
    let mut active = BTreeSet::new();
    active.insert(std::env::current_dir()?.canonicalize()?);
    active.insert(std::env::current_exe()?.canonicalize()?);
    for path in
        open_paths().map_err(|e| io::Error::other(format!("kernel activity observation: {e}")))?
    {
        let bytes = path.as_os_str().as_bytes();
        let path = Path::new(OsStr::from_bytes(
            bytes.strip_suffix(b" (deleted)").unwrap_or(bytes),
        ));
        if !path.is_absolute() || scope.is_some_and(|root| !path.starts_with(root)) {
            continue;
        }
        let actual = match (path.parent(), path.file_name()) {
            (Some(parent), Some(name)) => resolved_path(parent)
                .map_err(|e| io::Error::other(format!("kernel path parent resolution: {e}")))?
                .join(name),
            _ => path.into(),
        };
        active.insert(actual);
    }
    let output = Command::new("ps")
        .args(["-axww", "-o", "uid=,args="])
        .output()?;
    if !output.status.success() {
        return Err(io::Error::other("cannot inspect process arguments"));
    }
    let uid = unsafe { libc::getuid() }.to_string();
    for row in output.stdout.split(|b| *b == b'\n') {
        let row = row.trim_ascii_start();
        let Some(end) = row.iter().position(u8::is_ascii_whitespace) else {
            continue;
        };
        if &row[..end] != uid.as_bytes() {
            continue;
        }
        let raw = &row[end..];
        let mut tokens = shlex::bytes::split(raw).unwrap_or_else(|| {
            raw.split(u8::is_ascii_whitespace)
                .map(<[u8]>::to_vec)
                .collect()
        });
        for token in &mut tokens {
            let value = if token.starts_with(b"--") {
                token.splitn(2, |b| *b == b'=').last().unwrap_or(token)
            } else {
                token.as_slice()
            };
            if !value.starts_with(b"/") {
                continue;
            }
            let path = resolved_path(Path::new(OsStr::from_bytes(value)))
                .map_err(|e| io::Error::other(format!("argument path resolution: {e}")))?;
            if scope.is_none_or(|root| path.starts_with(root)) {
                active.insert(path);
            }
        }
    }
    let mut ids: Vec<OsString> = ["CODEX_THREAD_ID", "CODEX_SESSION_ID"]
        .into_iter()
        .filter_map(std::env::var_os)
        .filter(|s| !s.is_empty())
        .collect();
    for lock in children(&codex.join("thread-writer-locks"))? {
        if !fs::symlink_metadata(&lock)?.is_file() {
            continue;
        }
        let file = crate::snapshot::open_regular(&lock)?;
        match file.try_lock() {
            Ok(()) => file.unlock()?,
            Err(fs::TryLockError::WouldBlock) => {
                ids.push(lock.file_stem().unwrap_or_default().into())
            }
            Err(fs::TryLockError::Error(e)) => return Err(e),
        }
    }
    if !ids.is_empty() {
        for label in ["sessions", "archived_sessions", "shell_snapshots"] {
            let root = codex.join(label);
            let scan = match scope {
                Some(path) if path.starts_with(&root) => path.into(),
                Some(path) if !root.starts_with(path) => continue,
                _ => root,
            };
            let mut pending = vec![scan];
            while let Some(path) = pending.pop() {
                match fs::symlink_metadata(&path) {
                    Ok(meta) if meta.is_dir() => pending.extend(children(&path)?),
                    Ok(meta) if meta.is_file() => {
                        let name = path.file_name().unwrap_or_default().as_bytes();
                        if ids.iter().any(|id| {
                            !id.is_empty()
                                && name.windows(id.len()).any(|part| part == id.as_bytes())
                        }) {
                            active.insert(path.canonicalize()?);
                        }
                    }
                    Ok(_) => {}
                    Err(e) if e.kind() == io::ErrorKind::NotFound => {}
                    Err(e) => return Err(e),
                }
            }
        }
    }
    Ok(active)
}
