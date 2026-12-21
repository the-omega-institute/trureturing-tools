use crate::activity;
use crate::cache;
use crate::dispose;
use crate::inventory::{self, Kind};
use crate::policy;
use crate::repository;
use crate::snapshot::{self, Checked, Refusal, Snapshot};
use serde_json::{Value, json};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{File, OpenOptions};
use std::io::{self, Read};
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, Instant, SystemTime};

const MACOS_TEMPORARY_ITEMS: &str = "macos_temporary_items";
const TEMPORARY_OBSERVATION_TTL: Duration = Duration::from_millis(200);

pub struct Options {
    pub repository: PathBuf,
    pub codex: PathBuf,
    pub sshx: PathBuf,
    pub temporary: BTreeSet<PathBuf>,
    pub age: f64,
    pub base: String,
    pub worktree_program: PathBuf,
    pub delete: bool,
    pub verbose: bool,
    pub user_home: PathBuf,
}

fn physical_or_missing(path: &Path) -> io::Result<PathBuf> {
    let absolute = std::path::absolute(path)?;
    if absolute.symlink_metadata().is_ok_and(|m| m.is_symlink()) {
        return Err(io::Error::other(format!(
            "artifact root must not be a symlink: {}",
            path.display()
        )));
    }
    match absolute.canonicalize() {
        Ok(p) => Ok(p),
        Err(e) if e.kind() == io::ErrorKind::NotFound => {
            let parent = absolute.parent().ok_or(e)?;
            Ok(physical_or_missing(parent)?.join(
                absolute
                    .file_name()
                    .ok_or_else(|| io::Error::other("empty name"))?,
            ))
        }
        Err(e) => Err(e),
    }
}

#[cfg(target_os = "macos")]
fn macos_temporary_items() -> Option<PathBuf> {
    use std::ffi::{CStr, OsStr};
    use std::os::unix::ffi::OsStrExt;

    // A null buffer and zero length query the required size, including the NUL.
    let size = unsafe { libc::confstr(libc::_CS_DARWIN_USER_TEMP_DIR, std::ptr::null_mut(), 0) };
    if size == 0 {
        return None;
    }
    let mut buffer = vec![0_u8; size];
    // The buffer is writable for the supplied length.
    let written = unsafe {
        libc::confstr(
            libc::_CS_DARWIN_USER_TEMP_DIR,
            buffer.as_mut_ptr().cast(),
            buffer.len(),
        )
    };
    let bytes = CStr::from_bytes_with_nul(buffer.get(..written)?).ok()?;
    let root = Path::new(OsStr::from_bytes(bytes.to_bytes()));
    if !root.is_absolute() {
        return None;
    }
    Some(root.canonicalize().ok()?.join("TemporaryItems"))
}

fn available(path: &File) -> io::Result<u64> {
    let stats = rustix::fs::fstatvfs(path)?;
    Ok((stats.f_bavail as u64).saturating_mul(stats.f_frsize as u64))
}

fn sweep_lock() -> io::Result<File> {
    let uid = unsafe { libc::getuid() };
    let name = format!("trureturing-clean-all-{uid}.lock");
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .mode(0o600)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(std::env::temp_dir().join(name))?;
    let m = file.metadata()?;
    if !m.is_file() || m.uid() != uid || m.nlink() != 1 {
        return Err(io::Error::other("invalid cleanup lock"));
    }
    file.try_lock().map_err(io::Error::from)?;
    Ok(file)
}

fn log(row: &Value) {
    println!("{row}");
}

struct TemporaryObservation {
    root: PathBuf,
    observed: Instant,
    activity: BTreeSet<PathBuf>,
    registrations: Vec<PathBuf>,
}

struct Sweep<'a> {
    options: &'a Options,
    caller: PathBuf,
    before: BTreeSet<PathBuf>,
    registrations: Vec<PathBuf>,
    cutoff: SystemTime,
    counts: BTreeMap<String, usize>,
    skipped: BTreeMap<String, usize>,
    bytes: u64,
    failed: bool,
    inventory_errors: Vec<String>,
    seen: BTreeSet<PathBuf>,
    lakes: BTreeSet<PathBuf>,
    temporary_observation: Option<TemporaryObservation>,
}

impl Sweep<'_> {
    fn protections(&self, kind: Kind, path: &Path, fresh: bool) -> Checked<BTreeSet<PathBuf>> {
        if fresh {
            let activity = activity::observe(&self.options.codex, Some(path))?;
            let inventory = repository::registrations(&self.registrations[0])?;
            Ok(self.protect(kind, path, activity, &inventory))
        } else {
            Ok(self.protect(kind, path, self.before.clone(), &self.registrations))
        }
    }

    fn protect(
        &self,
        kind: Kind,
        path: &Path,
        mut protection: BTreeSet<PathBuf>,
        inventory: &[PathBuf],
    ) -> BTreeSet<PathBuf> {
        protection.insert(self.caller.clone());
        // Staging inside a registered checkout is explicitly owned by the cache guard.
        if kind != Kind::Staging {
            if inventory
                .iter()
                .any(|tree| tree.starts_with(path) || path.starts_with(tree))
            {
                protection.insert(path.to_owned());
            }
            protection.extend(inventory.iter().cloned());
        }
        if kind == Kind::Tmp {
            protection.insert(self.options.codex.clone());
            protection.insert(self.options.sshx.clone());
        }
        protection
    }

    fn inspect_temporary_entry(&mut self, path: &Path, root: &Path) -> Checked<Snapshot> {
        if !self.temporary_observation.as_ref().is_some_and(|sample| {
            sample.root == root && sample.observed.elapsed() < TEMPORARY_OBSERVATION_TTL
        }) {
            let activity = activity::observe(&self.options.codex, Some(root))?;
            let registrations = repository::registrations(&self.registrations[0])?;
            self.temporary_observation = Some(TemporaryObservation {
                root: root.into(),
                observed: Instant::now(),
                activity,
                registrations,
            });
        }
        let sample = self.temporary_observation.as_ref().unwrap();
        let activity = sample
            .activity
            .range(path.to_path_buf()..)
            .take_while(|active| active.starts_with(path))
            .cloned()
            .collect();
        let protected = self.protect(Kind::Tmp, path, activity, &sample.registrations);
        snapshot::inspect(path, Kind::Tmp, self.cutoff, &protected)
    }

    fn inspect(
        &self,
        path: &Path,
        kind: Kind,
        fresh: bool,
        guard_root: Option<&Path>,
    ) -> Checked<Snapshot> {
        let scope = guard_root.unwrap_or(path);
        let mut active = self.protections(kind, scope, fresh)?;
        if kind == Kind::Cache && active.iter().any(|p| p.starts_with(scope)) {
            active.insert(path.to_owned());
        }
        snapshot::inspect(path, kind, self.cutoff, &active)
    }

    fn candidate(
        &mut self,
        path: &Path,
        kind: Kind,
        guard_paths: &[PathBuf],
        guard_root: Option<&Path>,
    ) -> (Value, bool) {
        let mut row = json!({"path":path,"action":"kept","reason":null,"apparent_bytes":0});
        let mut isolated = None;
        let mut removing = false;
        let attempt = (|| -> Checked<()> {
            let mut guards = Vec::new();
            let mut held = BTreeSet::new();
            let mut lock = |lake: &Path| -> Checked<()> {
                if held.insert(lake.to_owned()) {
                    match snapshot::cache_guard(lake, &self.options.user_home) {
                        Ok(file) => guards.push(file),
                        Err(e) if e.kind() == io::ErrorKind::WouldBlock => {
                            return Err(Refusal::Kept("cache_busy"));
                        }
                        Err(e) => return Err(e.into()),
                    }
                }
                Ok(())
            };
            for lake in guard_paths {
                lock(lake)?;
            }
            let before = self.inspect(path, kind, false, guard_root)?;
            if kind == Kind::Remnant {
                repository::recoverable(&self.registrations[0], path, &before)?;
                if self.inspect(path, kind, false, guard_root)? != before {
                    return Err(Refusal::Kept("changed"));
                }
            }
            row["apparent_bytes"] = json!(before.bytes);
            if !self.options.delete {
                row["action"] = json!("would_remove");
                return Ok(());
            }
            for relative in &before.lakes {
                lock(&path.join(relative))?;
            }
            // A single file or empty directory has a short revalidation. Trees
            // and special files keep a dedicated activity observation.
            let file_type = before.entries[Path::new("")].mode & libc::S_IFMT as u32;
            let after = match path.parent() {
                Some(root)
                    if kind == Kind::Tmp
                        && self.options.temporary.contains(root)
                        && before.entries.len() == 1
                        && before.lakes.is_empty()
                        && (file_type == libc::S_IFREG as u32
                            || file_type == libc::S_IFDIR as u32) =>
                {
                    self.inspect_temporary_entry(path, root)?
                }
                _ => self.inspect(path, kind, true, guard_root)?,
            };
            if after != before {
                return Err(Refusal::Kept("changed"));
            }
            if kind == Kind::Remnant {
                let mut random = [0u8; 16];
                File::open("/dev/urandom")?.read_exact(&mut random)?;
                let mut name = path.file_name().unwrap().to_os_string();
                name.push("-cleanup-");
                name.push(
                    random
                        .iter()
                        .map(|b| format!("{b:02x}"))
                        .collect::<String>(),
                );
                let target = path.with_file_name(name);
                dispose::rename_exclusive(path, &target)?;
                isolated = Some(target.clone());
                let refreshed = self.inspect(&target, kind, true, None)?;
                if refreshed != before {
                    return Err(Refusal::Kept("changed"));
                }
                repository::recoverable(&self.registrations[0], &target, &refreshed)?;
                if self.inspect(&target, kind, true, None)? != before {
                    return Err(Refusal::Kept("changed"));
                }
            }
            removing = true;
            let target = isolated.as_deref().unwrap_or(path);
            dispose::remove(target, &before)?;
            if target.symlink_metadata().is_ok() {
                return Err(io::Error::other("deletion returned with residue").into());
            }
            row["action"] = json!("removed");
            Ok(())
        })();
        if let Err(error) = attempt {
            match error {
                Refusal::Kept(reason) => row["reason"] = json!(reason),
                Refusal::Error(error) => {
                    let keep = matches!(
                        error.kind(),
                        io::ErrorKind::NotFound | io::ErrorKind::PermissionDenied
                    ) && !removing;
                    row["reason"] = json!(match error.kind() {
                        io::ErrorKind::NotFound => "vanished",
                        io::ErrorKind::PermissionDenied => "unreadable",
                        _ => "inspection_or_deletion_failed",
                    });
                    row["detail"] = json!(error.to_string());
                    if !keep {
                        row["action"] = json!("failed");
                    }
                }
            }
            if let Some(target) = &isolated {
                if let Err(error) = dispose::rename_exclusive(target, path) {
                    row["retained_path"] = json!(target);
                    row["retention_reason"] = row["reason"].clone();
                    row["reason"] = json!(if error.kind() == io::ErrorKind::AlreadyExists {
                        "restore_destination_exists"
                    } else {
                        "restore_failed"
                    });
                    row["restore_detail"] = json!(error.to_string());
                }
            }
        }
        if row["action"] == "failed" {
            let residue = row["retained_path"]
                .as_str()
                .map(Path::new)
                .unwrap_or(path)
                .to_owned();
            row["retained_path"] = json!(residue);
            row["residue_exists"] = json!(residue.symlink_metadata().is_ok());
        }
        let recent = row["reason"] == "recent";
        (row, recent)
    }

    /// A session directory can be removed as one item only while every observed
    /// entry is a direct regular rollout. Mixed or active groups fall back to
    /// individual candidates. The archive and session roots are never grouped.
    fn rollout_group(&mut self, group: &Path) -> bool {
        let sessions = self.options.codex.join("sessions");
        if group == sessions || !group.starts_with(&sessions) {
            return false;
        }
        let Ok(before) = self.inspect(group, Kind::Codex, false, None) else {
            return false;
        };
        if before.entries.len() <= 2
            || !before.entries.iter().all(|(relative, identity)| {
                relative.as_os_str().is_empty()
                    || (relative.parent() == Some(Path::new(""))
                        && inventory::rollout(relative)
                        && identity.mode & libc::S_IFMT as u32 == libc::S_IFREG as u32)
            })
        {
            return false;
        }
        let mut action = "would_remove";
        if self.options.delete {
            if !self
                .inspect(group, Kind::Codex, true, None)
                .is_ok_and(|current| current == before)
            {
                return false;
            }
            if let Err(error) = dispose::remove(group, &before) {
                self.record(Kind::Codex,json!({"path":group,"action":"failed","reason":"rollout_removal_failed",
                    "detail":error.to_string(),"retained_path":group,"residue_exists":group.symlink_metadata().is_ok(),"apparent_bytes":before.bytes}));
                return false;
            }
            action = "removed";
        }
        self.seen.extend(
            before
                .entries
                .keys()
                .filter(|name| !name.as_os_str().is_empty())
                .map(|name| group.join(name)),
        );
        self.record(
            Kind::Codex,
            json!({"path":group,"action":action,"reason":null,"apparent_bytes":before.bytes}),
        );
        true
    }

    fn record(&mut self, kind: Kind, mut row: Value) {
        let action = row["action"].as_str().unwrap();
        *self
            .counts
            .entry(format!("{}:{action}", kind.label()))
            .or_default() += 1;
        match action {
            "removed" | "would_remove" => {
                self.bytes = self
                    .bytes
                    .saturating_add(row["apparent_bytes"].as_u64().unwrap_or(0))
            }
            "kept" => {
                *self
                    .skipped
                    .entry(row["reason"].as_str().unwrap_or("unknown").into())
                    .or_default() += 1
            }
            "failed" => self.failed = true,
            _ => unreachable!(),
        }
        row["event"] = json!("host_cleanup_item");
        row["category"] = json!(kind.label());
        if self.options.verbose
            || kind == Kind::Remnant
            || row["action"] == "failed"
            || row["reason"] == "unreadable"
            || row["reason"] == MACOS_TEMPORARY_ITEMS
        {
            log(&row);
        }
        if row["action"] == "failed" {
            row["event"] = json!("host_cleanup_warning");
            eprintln!("{row}");
        }
    }

    fn inventory_error(&mut self, kind: Kind, path: &Path, error: io::Error) {
        self.inventory_errors
            .push(format!("{}: {error}", path.display()));
        self.record(kind,json!({"path":path,"action":"failed","reason":"inventory_unavailable","detail":error.to_string(),"apparent_bytes":0}));
    }
    fn stage(&mut self, lake: &Path) {
        if !self.lakes.insert(lake.to_owned()) {
            return;
        }
        match inventory::staging(lake) {
            Err(e) => self.inventory_error(Kind::Staging, lake, e),
            Ok(items) => {
                for path in items {
                    let (row, _) = self.candidate(&path, Kind::Staging, &[lake.into()], None);
                    self.record(Kind::Staging, row);
                }
            }
        }
    }

    fn run(&mut self, protected_temporary_item: Option<&Path>) {
        for tree in self.registrations.clone() {
            self.stage(&tree.join(".lake"));
        }
        let main = self.registrations[0].clone();
        match repository::remnants(&main, &main) {
            Err(e) => self.inventory_error(Kind::Remnant, &main, e),
            Ok(items) => {
                for path in items {
                    self.seen.insert(path.clone());
                    let (row, _) = self.candidate(&path, Kind::Remnant, &[], None);
                    let cache = row["action"] == "kept"
                        && matches!(
                            row["reason"].as_str(),
                            Some("lake_content" | "repository" | "blueprint_unrecoverable")
                        );
                    self.record(Kind::Remnant, row);
                    if cache {
                        match cache::generated(&path, self.cutoff) {
                            Err(e) => self.inventory_error(Kind::Cache, &path, e),
                            Ok(items) => {
                                for (cache, guards) in items {
                                    let (row, _) =
                                        self.candidate(&cache, Kind::Cache, &guards, Some(&path));
                                    self.record(Kind::Cache, row);
                                }
                            }
                        }
                    }
                }
            }
        }
        self.artifacts(protected_temporary_item);
    }

    fn artifacts(&mut self, protected_temporary_item: Option<&Path>) {
        let mut attempted_groups = BTreeSet::new();
        for item in inventory::artifacts(
            &self.options.codex,
            &self.options.sshx,
            &self.options.temporary,
        ) {
            if let Some(e) = item.error {
                self.inventory_error(item.kind, &item.path, e);
                continue;
            }
            if item.kind == Kind::Codex && inventory::rollout(&item.path) {
                if let Some(group) = item.path.parent() {
                    if attempted_groups.insert(group.to_owned()) && self.rollout_group(group) {
                        continue;
                    }
                }
            }
            if !self.seen.insert(item.path.clone()) {
                continue;
            }
            if item.kind == Kind::Tmp && protected_temporary_item == Some(item.path.as_path()) {
                // macOS can deny descent into this entry even when its metadata is readable.
                self.record(item.kind,json!({"path":item.path,"action":"kept","reason":MACOS_TEMPORARY_ITEMS,"apparent_bytes":0}));
                continue;
            }
            if item.kind != Kind::Codex {
                if let Some(lake) = item
                    .path
                    .ancestors()
                    .skip(1)
                    .find(|p| p.file_name().is_some_and(|n| n == ".lake"))
                {
                    self.stage(lake);
                    self.record(item.kind,json!({"path":item.path,"action":"kept","reason":"protected","apparent_bytes":0}));
                    continue;
                }
            }
            let (row, recent) = self.candidate(&item.path, item.kind, &[], None);
            self.record(item.kind, row);
            if recent && item.kind != Kind::Codex {
                match cache::embedded_lakes(&item.path, &self.before, &self.registrations) {
                    Ok(lakes) => {
                        for lake in lakes {
                            self.stage(&lake);
                        }
                    }
                    Err(e) => self.inventory_error(Kind::Staging, &item.path, e),
                }
            }
        }
    }
}

fn worktree_sweep(options: &Options, host: &Path) -> io::Result<Option<i32>> {
    if let Some(owner) = repository::automatic_cleanup_owner(host).map_err(|error| {
        io::Error::other(format!(
            "Cannot read committed worktree cleanup policy for {}: {error}",
            host.display()
        ))
    })? {
        log(&json!({
            "event": "host_cleanup_worktree",
            "status": "delegated",
            "reason": "automatic_cleanup",
            "host_root": host,
            "owner": owner,
        }));
        return Ok(None);
    }

    let op = if options.delete {
        "sweep-expired"
    } else {
        "preview-expired"
    };
    let exit = match Command::new(&options.worktree_program)
        .current_dir(host)
        .arg(op)
        .arg("--host-root")
        .arg(host)
        .args([
            "--base",
            "refs/remotes/origin/dev",
            "--report-base",
            &options.base,
            "--summary",
        ])
        .status()
    {
        Ok(status) => status.code().unwrap_or(1),
        Err(error) => {
            eprintln!("Cannot start the selected worktree sweep: {error}");
            1
        }
    };
    Ok(Some(exit))
}

pub fn run(mut options: Options) -> io::Result<bool> {
    let caller = std::env::current_dir()?.canonicalize()?;
    options.repository = options.repository.canonicalize()?;
    options.codex = physical_or_missing(&options.codex)?;
    options.sshx = physical_or_missing(&options.sshx)?;
    options.user_home = options.user_home.canonicalize()?;
    let mut roots = BTreeSet::new();
    for input in &options.temporary {
        // /tmp is an OS alias on macOS. Resolve the selected root once, never its children.
        let root = match input.canonicalize() {
            Ok(p) => p,
            Err(e) if e.kind() == io::ErrorKind::NotFound => physical_or_missing(input)?,
            Err(e) => return Err(e),
        };
        if [
            Path::new("/"),
            &options.repository,
            &options.user_home,
            &options.codex,
            &options.sshx,
        ]
        .contains(&root.as_path())
        {
            return Err(io::Error::other(
                "temporary root must not be /, the home, repository, Codex or sshx root",
            ));
        }
        roots.insert(root);
    }
    options.temporary = roots
        .iter()
        .filter(|p| {
            !p.ancestors()
                .skip(1)
                .any(|ancestor| roots.contains(ancestor))
        })
        .cloned()
        .collect();
    for root in options
        .temporary
        .iter()
        .chain([&options.codex, &options.sshx])
    {
        if root.try_exists()? && !root.is_dir() {
            return Err(io::Error::other(format!(
                "artifact root must be a directory: {}",
                root.display()
            )));
        }
    }
    let volume = File::open(&options.repository)?;
    let inventory = repository::registrations(&options.repository)?;
    let main = &inventory[0];
    let worktree_host = if !repository::is_bare(main)? {
        Some(main)
    } else if inventory[1..].contains(&options.repository) {
        Some(&options.repository)
    } else {
        inventory[1..]
            .iter()
            .find(|path| path.is_dir())
            .or_else(|| inventory.get(1))
    };
    std::env::set_current_dir("/")?;
    let worktree = worktree_host.map_or(Ok(Some(0)), |host| worktree_sweep(&options, host));
    let worktree_exit = worktree.as_ref().ok().copied().flatten();
    let worktree_policy_error = worktree.as_ref().err().map(ToString::to_string);
    if let Some(error) = &worktree_policy_error {
        eprintln!("{error}");
    }
    let _lock = sweep_lock()?;
    let before = match activity::observe(&options.codex, None) {
        Ok(activity) => activity,
        Err(error) => {
            log(
                &json!({"event":"host_cleanup_summary","status":"failed","worktree_exit":worktree_exit,"worktree_policy_error":worktree_policy_error,"inventory_error":error.to_string(),"artifact_sweep":"not_started"}),
            );
            return Ok(false);
        }
    };
    let available_before = available(&volume)?;
    let elapsed = Duration::try_from_secs_f64(options.age * 3600.).map_err(io::Error::other)?;
    let cutoff = SystemTime::now()
        .checked_sub(elapsed)
        .ok_or_else(|| io::Error::other("cutoff is outside the system time range"))?;
    let mut sweep = Sweep {
        options: &options,
        caller,
        before,
        registrations: inventory,
        cutoff,
        counts: BTreeMap::new(),
        skipped: BTreeMap::new(),
        bytes: 0,
        failed: false,
        inventory_errors: Vec::new(),
        seen: BTreeSet::new(),
        lakes: BTreeSet::new(),
        temporary_observation: None,
    };
    #[cfg(target_os = "macos")]
    let protected_temporary_item = macos_temporary_items();
    #[cfg(not(target_os = "macos"))]
    let protected_temporary_item: Option<PathBuf> = None;
    sweep.run(protected_temporary_item.as_deref());
    let success = worktree.is_ok()
        && policy::sweep_succeeded(
            worktree_exit.unwrap_or_default(),
            !sweep.inventory_errors.is_empty(),
            sweep.failed,
        );
    log(
        &json!({"event":"host_cleanup_summary","mode":if options.delete{"delete"}else{"dry_run"},"min_age_hours":options.age,
        "counts":sweep.counts,"skipped":sweep.skipped,"candidate_apparent_bytes":sweep.bytes,"worktree_exit":worktree_exit,"worktree_policy_error":worktree_policy_error,
        "inventory_error": if sweep.inventory_errors.is_empty() {None} else {Some(sweep.inventory_errors.join("; "))},"disk_available_before":available_before,"disk_available_after":available(&volume)?,"status":if success{"succeeded"}else{"failed"}}),
    );
    Ok(success)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::os::unix::fs::PermissionsExt;

    #[test]
    fn only_the_system_temporary_items_skip_inspection() {
        // An ambient TMPDIR inside .lake would exercise the cache guard instead.
        let scratch = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
        let root = scratch.path().canonicalize().unwrap();
        let system = root.join("system");
        let ordinary = root.join("ordinary");
        let protected = system.join("TemporaryItems");
        let same_name = ordinary.join("TemporaryItems");
        let unreadable = ordinary.join("unreadable");
        for path in [&protected, &same_name, &unreadable] {
            fs::create_dir_all(path).unwrap();
        }
        let cutoff = SystemTime::now() - Duration::from_secs(60);
        File::open(&same_name)
            .unwrap()
            .set_modified(cutoff - Duration::from_secs(60))
            .unwrap();

        let options = Options {
            repository: root.join("repository"),
            codex: root.join("codex"),
            sshx: root.join("sshx"),
            temporary: BTreeSet::from([system, ordinary]),
            age: 0.,
            base: String::new(),
            worktree_program: PathBuf::new(),
            delete: false,
            verbose: true,
            user_home: root.clone(),
        };
        let mut sweep = Sweep {
            options: &options,
            caller: root,
            before: BTreeSet::new(),
            registrations: vec![options.repository.clone()],
            cutoff,
            counts: BTreeMap::new(),
            skipped: BTreeMap::new(),
            bytes: 0,
            failed: false,
            inventory_errors: Vec::new(),
            seen: BTreeSet::new(),
            lakes: BTreeSet::new(),
            temporary_observation: None,
        };

        for path in [&protected, &unreadable] {
            fs::set_permissions(path, fs::Permissions::from_mode(0o000)).unwrap();
        }
        // A privileged test process may still be able to read a mode-000 directory.
        let denied = inventory::children(&unreadable)
            .is_err_and(|error| error.kind() == io::ErrorKind::PermissionDenied);
        sweep.artifacts(Some(&protected));
        for path in [&protected, &unreadable] {
            fs::set_permissions(path, fs::Permissions::from_mode(0o700)).unwrap();
        }

        assert_eq!(sweep.skipped.get(MACOS_TEMPORARY_ITEMS), Some(&1));
        assert_eq!(sweep.counts.get("tmp:would_remove"), Some(&1));
        assert_eq!(sweep.inventory_errors.len(), usize::from(denied));
        assert_eq!(sweep.failed, denied);
        if denied {
            assert!(sweep.inventory_errors[0].starts_with(&format!("{}: ", unreadable.display())));
        }
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn macos_temporary_items_match_getconf() {
        use std::ffi::OsStr;
        use std::os::unix::ffi::OsStrExt;

        let output = Command::new("/usr/bin/getconf")
            .arg("DARWIN_USER_TEMP_DIR")
            .output()
            .unwrap();
        assert!(output.status.success());
        let root = Path::new(OsStr::from_bytes(
            output.stdout.strip_suffix(b"\n").unwrap(),
        ));
        assert_eq!(
            macos_temporary_items(),
            Some(root.canonicalize().unwrap().join("TemporaryItems"))
        );
    }
}
