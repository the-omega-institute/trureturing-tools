use crate::inventory::children;
use crate::snapshot::flagged;
use std::collections::BTreeSet;
use std::io;
use std::os::unix::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

pub fn generated(root: &Path, cutoff: SystemTime) -> io::Result<Vec<(PathBuf, Vec<PathBuf>)>> {
    let device = root
        .parent()
        .ok_or_else(|| io::Error::other("no parent"))?
        .metadata()?
        .dev();
    let directory = |path: &Path| -> io::Result<bool> {
        match path.symlink_metadata() {
            Ok(m) => Ok(m.is_dir()
                && m.dev() == device
                && m.uid() == unsafe { libc::getuid() }
                && !flagged(&m)
                && m.modified()? <= cutoff),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(false),
            Err(e) => Err(e),
        }
    };
    let lake = root.join(".lake");
    let mut caches = Vec::new();
    if !directory(root)? || root.canonicalize()? != root || !directory(&lake)? {
        return Ok(caches);
    }
    if children(root)?.iter().any(|p| {
        !matches!(
            p.file_name().and_then(|n| n.to_str()),
            Some(".lake" | "Blueprint")
        )
    }) {
        return Ok(caches);
    }
    let mut projects = vec![root.into()];
    let packages = lake.join("packages");
    if directory(&packages)? {
        for package in children(&packages)? {
            if directory(&package)?
                && ["lakefile.lean", "lakefile.toml"].iter().any(|n| {
                    package
                        .join(n)
                        .symlink_metadata()
                        .is_ok_and(|m| m.is_file())
                })
            {
                projects.push(package);
            }
        }
    }
    for project in projects {
        let cache = project.join(".lake");
        if !directory(&cache)? {
            continue;
        }
        let guards = if cache == lake {
            vec![lake.clone()]
        } else {
            vec![lake.clone(), cache.clone()]
        };
        let build = cache.join("build");
        if build.symlink_metadata().is_ok_and(|m| m.is_dir()) {
            caches.push((build, guards.clone()));
        }
        let config = cache.join("config");
        if directory(&config)? {
            for index in children(&config)? {
                if !index
                    .file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()))
                    || !directory(&index)?
                {
                    continue;
                }
                if children(&index)?.iter().all(|p| {
                    matches!(
                        p.file_name().and_then(|n| n.to_str()),
                        Some("lakefile.olean" | "lakefile.olean.trace" | "lakefile.olean.lock")
                    ) && p.symlink_metadata().is_ok_and(|m| m.is_file())
                }) {
                    caches.push((index, guards.clone()));
                }
            }
        }
        let stamp = cache.join(".stratalint-lean-cache-stamp.json");
        if stamp.symlink_metadata().is_ok_and(|m| m.is_file()) {
            caches.push((stamp, guards));
        }
    }
    Ok(caches)
}

pub fn within_repository(path: &Path) -> bool {
    path.ancestors().any(|p| {
        p.join(".git").symlink_metadata().is_ok()
            || ["HEAD", "refs", "objects"]
                .iter()
                .all(|n| p.join(n).exists())
    })
}

pub fn embedded_lakes(
    path: &Path,
    activity: &BTreeSet<PathBuf>,
    registrations: &[PathBuf],
) -> io::Result<Vec<PathBuf>> {
    let mut pending = vec![path.to_owned()];
    let mut lakes = Vec::new();
    let device = path.symlink_metadata()?.dev();
    while let Some(dir) = pending.pop() {
        let m = match dir.symlink_metadata() {
            Ok(m) => m,
            Err(e) if e.kind() == io::ErrorKind::NotFound => continue,
            Err(e) => return Err(e),
        };
        if !m.is_dir()
            || m.dev() != device
            || m.uid() != unsafe { libc::getuid() }
            || flagged(&m)
            || activity.iter().any(|held| held.starts_with(&dir))
            || registrations
                .iter()
                .any(|registered| dir.starts_with(registered))
        {
            continue;
        }
        if dir.file_name().is_some_and(|n| n == ".lake") {
            if within_repository(dir.parent().unwrap()) {
                lakes.push(dir);
            }
        } else {
            pending.extend(
                children(&dir)?
                    .into_iter()
                    .filter(|p| p.file_name().is_some_and(|n| n != ".git")),
            );
        }
    }
    Ok(lakes)
}
