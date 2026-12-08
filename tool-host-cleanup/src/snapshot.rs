use crate::{inventory::Kind, policy};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsStr;
use std::fs::{self, File, Metadata, OpenOptions};
use std::io;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{FileTypeExt, MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

#[derive(Debug)]
pub enum Refusal {
    Kept(&'static str),
    Error(io::Error),
}
impl From<io::Error> for Refusal {
    fn from(value: io::Error) -> Self {
        Self::Error(value)
    }
}
pub type Checked<T> = Result<T, Refusal>;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Identity {
    pub device: u64,
    pub inode: u64,
    pub mode: u32,
    pub size: u64,
    pub mtime: (i64, i64),
    pub ctime: (i64, i64),
}
impl From<&Metadata> for Identity {
    fn from(m: &Metadata) -> Self {
        Self {
            device: m.dev(),
            inode: m.ino(),
            mode: m.mode(),
            size: m.size(),
            mtime: (m.mtime(), m.mtime_nsec()),
            ctime: (m.ctime(), m.ctime_nsec()),
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub struct Snapshot {
    // The empty relative path denotes the selected file or directory.
    pub entries: BTreeMap<PathBuf, Identity>,
    staging_parent: Option<Identity>,
    pub lakes: Vec<PathBuf>,
    pub blueprint: BTreeSet<PathBuf>,
    pub bytes: u64,
}

pub fn flagged(m: &Metadata) -> bool {
    #[cfg(target_os = "macos")]
    {
        use std::os::macos::fs::MetadataExt as Darwin;
        let flags = libc::UF_IMMUTABLE
            | libc::UF_APPEND
            | 0x00000010
            | libc::SF_IMMUTABLE
            | libc::SF_APPEND
            | 0x00100000;
        Darwin::st_flags(m) & flags != 0
    }
    #[cfg(not(target_os = "macos"))]
    {
        let _ = m;
        false
    }
}

pub fn open_regular(path: &Path) -> io::Result<File> {
    let file = OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)?;
    if !file.metadata()?.is_file() {
        return Err(io::Error::other("not_regular"));
    }
    Ok(file)
}

/// Physical files and the process table are observations supplied by the host.
pub fn inspect(
    path: &Path,
    kind: Kind,
    cutoff: SystemTime,
    active: &BTreeSet<PathBuf>,
) -> Checked<Snapshot> {
    let kept = |reason| Err(Refusal::Kept(reason));
    if active.iter().any(|item| item.starts_with(path)) {
        return kept("protected");
    }
    let parent = path.parent().ok_or(Refusal::Kept("protected"))?;
    if parent.canonicalize()? != parent {
        return kept("symlink");
    }
    let root = fs::symlink_metadata(path)?;
    if root.is_symlink() {
        return kept("symlink");
    }
    if matches!(kind, Kind::Remnant | Kind::Staging) && !root.is_dir() {
        return kept("not_directory");
    }
    let parent_meta = fs::metadata(parent)?;
    if root.dev() != parent_meta.dev() {
        return kept("mount");
    }
    let uid = unsafe { libc::getuid() };
    if kind == Kind::Staging {
        if parent_meta.dev() != fs::metadata(parent.parent().ok_or(Refusal::Kept("mount"))?)?.dev()
        {
            return kept("mount");
        }
        if parent_meta.uid() != uid {
            return kept("not_owned");
        }
        if flagged(&parent_meta) {
            return kept("protected_flag");
        }
    }
    let mut snapshot = Snapshot {
        entries: BTreeMap::new(),
        staging_parent: (kind == Kind::Staging).then(|| Identity::from(&parent_meta)),
        lakes: Vec::new(),
        blueprint: BTreeSet::new(),
        bytes: 0,
    };
    let mut pending = vec![PathBuf::new()];
    while let Some(rel) = pending.pop() {
        let entry = if rel.as_os_str().is_empty() {
            path.to_path_buf()
        } else {
            path.join(&rel)
        };
        let m = fs::symlink_metadata(&entry)?;
        if let Some(reason) = policy::entry_refusal(
            m.uid() == uid,
            m.dev() == root.dev(),
            flagged(&m),
            m.modified()? > cutoff,
        ) {
            return kept(reason);
        }
        let filename = entry.file_name().unwrap_or_default();
        if filename
            .as_bytes()
            .iter()
            .any(|b| *b == b'\r' || *b == b'\n')
        {
            return kept("unrepresentable_path");
        }
        let mut id = Identity::from(&m);
        if rel.as_os_str().is_empty() && kind == Kind::Remnant {
            id.ctime = (0, 0);
        }
        snapshot.entries.insert(rel.clone(), id);
        if m.is_dir() {
            let mut names = fs::read_dir(&entry)?
                .map(|e| e.map(|e| e.file_name()))
                .collect::<io::Result<BTreeSet<_>>>()?;
            match kind {
                Kind::Remnant | Kind::Codex | Kind::Cache
                    if filename == ".git" || names.contains(OsStr::new(".git")) =>
                {
                    return kept("repository");
                }
                _ => {}
            }
            if matches!(kind, Kind::Remnant | Kind::Cache)
                && ["HEAD", "objects", "refs"]
                    .iter()
                    .all(|name| names.contains(OsStr::new(name)))
            {
                return kept("repository");
            }
            if kind == Kind::Remnant {
                if rel.as_os_str().is_empty()
                    && names.iter().any(|n| n != ".lake" && n != "Blueprint")
                {
                    return kept("unknown_top_level");
                }
                if rel == Path::new(".lake") && names.iter().any(|n| n != "build") {
                    return kept("lake_content");
                }
            }
            if kind == Kind::Staging
                && rel.as_os_str().is_empty()
                && names.iter().any(|n| n != "build")
            {
                return kept("staging_shape");
            }
            if matches!(kind, Kind::Remnant | Kind::Tmp | Kind::Sshx) && filename == ".lake" {
                snapshot.lakes.push(rel.clone());
            }
            while let Some(name) = names.pop_last() {
                pending.push(rel.join(name));
            }
        } else if m.is_file() {
            if kind == Kind::Remnant {
                if rel.parent() == Some(Path::new("")) {
                    return kept(if rel == Path::new(".lake") {
                        "lake_content"
                    } else {
                        "unknown_top_level"
                    });
                }
                if rel == Path::new(".lake/build") {
                    return kept("lake_content");
                }
                if rel.starts_with("Blueprint") {
                    snapshot.blueprint.insert(rel.clone());
                }
            }
            if kind == Kind::Staging && rel == Path::new("build") {
                return kept("staging_shape");
            }
            snapshot.bytes = snapshot
                .bytes
                .checked_add(m.len())
                .ok_or(Refusal::Kept("size_overflow"))?;
        } else if m.is_symlink() {
            if matches!(kind, Kind::Remnant | Kind::Cache | Kind::Staging) {
                return kept("symlink");
            }
        } else if !(matches!(kind, Kind::Sshx | Kind::Tmp)
            && (m.file_type().is_fifo() || m.file_type().is_socket()))
        {
            return kept("special_file");
        }
    }
    Ok(snapshot)
}

pub fn cache_guard(lake: &Path, user_home: &Path) -> io::Result<File> {
    let directory = user_home.join(".cache/stratalint-lean-cache-guards");
    fs::create_dir_all(&directory)?;
    // The Lean cache owner hashes the physical .lake path as UTF-8.
    let target = lake.canonicalize()?;
    let path = target
        .to_str()
        .ok_or_else(|| io::Error::other("unrepresentable cache path"))?;
    let address = format!("{:x}.lock", Sha256::digest(path.as_bytes()));
    let guard = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .mode(0o600)
        .open(directory.join(address))?;
    let info = guard.metadata()?;
    if !info.is_file() || info.uid() != unsafe { libc::getuid() } || info.nlink() != 1 {
        return Err(io::Error::other("invalid cache lock"));
    }
    guard.try_lock().map_err(io::Error::from)?;
    Ok(guard)
}
