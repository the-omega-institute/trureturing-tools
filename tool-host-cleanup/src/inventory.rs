use crate::policy;
use std::collections::BTreeSet;
use std::fs;
use std::io;
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Codex,
    Sshx,
    Tmp,
    Remnant,
    Cache,
    Staging,
}

impl Kind {
    pub fn label(self) -> &'static str {
        match self {
            Self::Codex => "codex",
            Self::Sshx => "sshx",
            Self::Tmp => "tmp",
            Self::Remnant => "worktree_remnant",
            Self::Cache => "worktree_remnant_cache",
            Self::Staging => "lean_staging",
        }
    }
}

#[derive(Debug)]
pub struct Entry {
    pub kind: Kind,
    pub path: PathBuf,
    pub error: Option<io::Error>,
}

pub fn children(path: &Path) -> io::Result<Vec<PathBuf>> {
    match fs::symlink_metadata(path) {
        Ok(metadata) if metadata.is_symlink() => {
            return Err(io::Error::other(format!(
                "artifact root must not be a symlink: {}",
                path.display()
            )));
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(vec![]),
        result => {
            result?;
        }
    }
    let mut paths = fs::read_dir(path)?
        .map(|item| item.map(|entry| entry.path()))
        .collect::<io::Result<Vec<_>>>()?;
    paths.sort();
    Ok(paths)
}

fn name(path: &Path) -> &[u8] {
    path.file_name().unwrap_or_default().as_bytes()
}

pub fn rollout(path: &Path) -> bool {
    let bytes = name(path);
    bytes.starts_with(b"rollout-") && bytes.ends_with(b".jsonl")
}

fn push(entries: &mut Vec<Entry>, kind: Kind, path: PathBuf) {
    entries.push(Entry {
        kind,
        path,
        error: None,
    });
}

fn list(entries: &mut Vec<Entry>, kind: Kind, root: &Path) -> Vec<PathBuf> {
    match children(root) {
        Ok(paths) => paths,
        Err(error) => {
            entries.push(Entry {
                kind,
                path: root.into(),
                error: Some(error),
            });
            Vec::new()
        }
    }
}

pub fn artifacts(codex: &Path, sshx: &Path, tmp: &BTreeSet<PathBuf>) -> Vec<Entry> {
    let mut entries = Vec::new();
    for root in ["sessions", "archived_sessions"] {
        let mut pending = vec![codex.join(root)];
        while let Some(dir) = pending.pop() {
            for path in list(&mut entries, Kind::Codex, &dir) {
                if rollout(&path) {
                    push(&mut entries, Kind::Codex, path.clone());
                }
                match fs::symlink_metadata(&path) {
                    Ok(m) if m.is_dir() => pending.push(path),
                    Ok(_) => {}
                    Err(error) => entries.push(Entry {
                        kind: Kind::Codex,
                        path,
                        error: Some(error),
                    }),
                }
            }
        }
    }
    for root in ["shell_snapshots", "log", "tmp"] {
        for path in list(&mut entries, Kind::Codex, &codex.join(root)) {
            if root == "tmp"
                && name(&path) == b"arg0"
                && fs::symlink_metadata(&path).is_ok_and(|m| m.is_dir())
            {
                for invocation in list(&mut entries, Kind::Codex, &path) {
                    push(&mut entries, Kind::Codex, invocation);
                }
            } else {
                push(&mut entries, Kind::Codex, path);
            }
        }
    }
    for package in list(&mut entries, Kind::Codex, &codex.join("packages")) {
        if !fs::symlink_metadata(&package).is_ok_and(|m| m.is_dir()) {
            continue;
        }
        let releases = package.join("releases");
        let current = match package.join("current").canonicalize() {
            Ok(path) if path.is_dir() => path,
            _ => continue,
        };
        if current.parent() != Some(releases.as_path()) {
            continue;
        }
        for release in list(&mut entries, Kind::Codex, &releases) {
            if release != current {
                push(&mut entries, Kind::Codex, release);
            }
        }
    }
    for path in list(&mut entries, Kind::Sshx, sshx) {
        if policy::sshx_entry(name(&path)) {
            push(&mut entries, Kind::Sshx, path);
        }
    }
    for root in tmp {
        for path in list(&mut entries, Kind::Tmp, root) {
            push(&mut entries, Kind::Tmp, path);
        }
    }
    entries
}

pub fn staging(lake: &Path) -> io::Result<Vec<PathBuf>> {
    if !fs::symlink_metadata(lake).is_ok_and(|m| m.is_dir()) {
        return Ok(Vec::new());
    }
    Ok(children(lake)?
        .into_iter()
        .filter(|entry| {
            let bytes = name(entry);
            let Some(suffix) = bytes.strip_prefix(b".release-") else {
                return false;
            };
            !suffix.is_empty()
                && !suffix.starts_with(b"backup-")
                && suffix
                    .iter()
                    .all(|b| b.is_ascii_alphanumeric() || *b == b'-' || *b == b'_')
                && fs::symlink_metadata(entry)
                    .map(|m| m.is_dir())
                    .unwrap_or(true)
        })
        .collect())
}
