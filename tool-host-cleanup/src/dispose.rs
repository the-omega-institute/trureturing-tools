use crate::snapshot::{Identity, Snapshot};
use rustix::fs::{
    AtFlags, Mode, OFlags, RenameFlags, Stat, fchmod, fstat, open, openat, renameat_with, statat,
    unlinkat,
};
use std::ffi::OsStr;
use std::io;
use std::os::fd::{AsFd, BorrowedFd, OwnedFd};
use std::path::{Path, PathBuf};

const DIRECTORY: OFlags = OFlags::RDONLY
    .union(OFlags::DIRECTORY)
    .union(OFlags::NOFOLLOW)
    .union(OFlags::CLOEXEC);

fn matches(stat: Stat, id: &Identity) -> bool {
    crate::policy::same_entry(
        id.device,
        id.inode,
        id.mode,
        stat.st_dev as u64,
        stat.st_ino as u64,
        stat.st_mode as u32,
    )
}

fn parent(path: &Path) -> io::Result<(OwnedFd, &OsStr)> {
    let base = path
        .parent()
        .ok_or_else(|| io::Error::other("missing candidate parent"))?;
    // Resolve the absolute parent through physical directory descriptors, never
    // following a replacement symlink in an intermediate path component.
    let mut dir = open("/", DIRECTORY, Mode::empty())?;
    for part in base.components() {
        match part {
            std::path::Component::RootDir => {}
            std::path::Component::Normal(name) => {
                dir = openat(&dir, name, DIRECTORY, Mode::empty())?
            }
            _ => return Err(io::Error::other("nonphysical parent")),
        }
    }
    let name = path
        .file_name()
        .ok_or_else(|| io::Error::other("empty candidate"))?;
    Ok((dir, name))
}

pub fn rename_exclusive(source: &Path, destination: &Path) -> io::Result<()> {
    if source.parent() != destination.parent() {
        return Err(io::Error::other("not siblings"));
    }
    let (dir, old) = parent(source)?;
    let new = destination
        .file_name()
        .ok_or_else(|| io::Error::other("empty destination"))?;
    renameat_with(&dir, old, &dir, new, RenameFlags::NOREPLACE)?;
    Ok(())
}

pub fn remove(path: &Path, snapshot: &Snapshot) -> io::Result<()> {
    let (dir, name) = parent(path)?;
    remove_at(dir.as_fd(), name, Path::new(""), snapshot)
}

fn remove_at(
    parent: BorrowedFd<'_>,
    name: &OsStr,
    relative: &Path,
    snapshot: &Snapshot,
) -> io::Result<()> {
    let identity = &snapshot.entries[relative];
    let observed = statat(parent, name, AtFlags::SYMLINK_NOFOLLOW)?;
    if !matches(observed, identity) {
        return Err(io::Error::other("entry identity changed"));
    }
    let directory = identity.mode & libc::S_IFMT as u32 == libc::S_IFDIR as u32;
    if directory {
        let dir = openat(parent, name, DIRECTORY, Mode::empty())?;
        if !matches(fstat(&dir)?, identity) {
            return Err(io::Error::other("directory identity changed"));
        }
        if identity.mode & 0o700 != 0o700 {
            fchmod(&dir, Mode::from_raw_mode((identity.mode | 0o700) as _))?;
        }
        for child in descendants(snapshot, relative) {
            remove_at(dir.as_fd(), child.file_name().unwrap(), child, snapshot)?;
        }
    } else if observed.st_size as u64 != identity.size
        || (observed.st_mtime as i64, observed.st_mtime_nsec as i64) != identity.mtime
        || (observed.st_ctime as i64, observed.st_ctime_nsec as i64) != identity.ctime
    {
        return Err(io::Error::other("entry content changed"));
    }
    if !matches(statat(parent, name, AtFlags::SYMLINK_NOFOLLOW)?, identity) {
        return Err(io::Error::other("entry replaced before unlink"));
    }
    // An entry created after the snapshot is never unlinked. rmdir reports any residue.
    unlinkat(
        parent,
        name,
        if directory {
            AtFlags::REMOVEDIR
        } else {
            AtFlags::empty()
        },
    )?;
    Ok(())
}

fn descendants<'a>(
    snapshot: &'a Snapshot,
    relative: &'a Path,
) -> impl Iterator<Item = &'a PathBuf> {
    snapshot
        .entries
        .range(relative.to_path_buf()..)
        .take_while(move |(path, _)| path.starts_with(relative))
        .filter_map(move |(path, _)| (path.parent() == Some(relative)).then_some(path))
}
