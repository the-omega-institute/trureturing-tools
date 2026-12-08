use std::{
    io::{BufRead, Cursor, Seek, Write},
    path::PathBuf,
    process::{Command, Output, Stdio},
    str,
};

use crate::Result;

pub struct Worktree {
    pub root: PathBuf,
}

pub struct Entry {
    pub mode: String,
    pub kind: String,
    pub oid: String,
    pub path: String,
}

impl Entry {
    pub fn is_regular(&self) -> bool {
        self.kind == "blob" && matches!(self.mode.as_str(), "100644" | "100755")
    }
}

fn git() -> Command {
    let mut command = Command::new("git");
    command
        .env("GIT_NO_REPLACE_OBJECTS", "1")
        .arg("--literal-pathspecs");
    command
}

fn checked(output: Output, operation: &str) -> Result<Vec<u8>> {
    if !output.status.success() {
        let message = String::from_utf8_lossy(&output.stderr);
        return Err(format!("{operation} failed ({}): {}", output.status, message.trim()).into());
    }
    Ok(output.stdout)
}

impl Worktree {
    pub fn discover() -> Result<Self> {
        let root = checked(
            git().args(["rev-parse", "--show-toplevel"]).output()?,
            "locating Git worktree",
        )?;
        let root = root
            .strip_suffix(b"\n")
            .ok_or("missing Git worktree path")?;
        Ok(Self {
            root: PathBuf::from(str::from_utf8(root)?),
        })
    }

    fn command(&self) -> Command {
        let mut command = git();
        command.current_dir(&self.root);
        command
    }

    pub fn resolve(&self, revision: &str, kind: &str) -> Result<Option<String>> {
        let object = format!("{revision}^{{{kind}}}");
        let output = self
            .command()
            .args([
                "rev-parse",
                "--verify",
                "--quiet",
                "--end-of-options",
                &object,
            ])
            .output()?;
        if output.status.code() == Some(1) {
            return Ok(None);
        }
        let oid = checked(output, "resolving Git revision")?;
        Ok(Some(str::from_utf8(&oid)?.trim_end().to_owned()))
    }

    pub fn entries(&self, tree: &str, path: &str, recursive: bool) -> Result<Vec<Entry>> {
        let flags = if recursive { "-rz" } else { "-z" };
        let listing = checked(
            self.command()
                .args(["ls-tree", flags, "--full-tree", tree, "--", path])
                .output()?,
            "listing Git tree",
        )?;
        listing
            .split(|&byte| byte == 0)
            .filter(|record| !record.is_empty())
            .map(|record| {
                let record = str::from_utf8(record)?;
                let (metadata, path) = record.split_once('\t').ok_or("invalid Git tree record")?;
                let mut fields = metadata.split(' ');
                let mode = fields.next().ok_or("missing Git mode")?;
                let kind = fields.next().ok_or("missing Git object kind")?;
                let oid = fields.next().ok_or("missing Git object ID")?;
                if fields.next().is_some() {
                    return Err("unexpected Git tree fields".into());
                }
                Ok(Entry {
                    mode: mode.to_owned(),
                    kind: kind.to_owned(),
                    oid: oid.to_owned(),
                    path: path.to_owned(),
                })
            })
            .collect()
    }

    pub fn read_path(&self, tree: &str, path: &str) -> Result<Option<Vec<u8>>> {
        let entries = self.entries(tree, path, false)?;
        match entries.as_slice() {
            [] => Ok(None),
            [entry] if entry.path == path && entry.is_regular() => Ok(Some(checked(
                self.command()
                    .args(["cat-file", "blob", &entry.oid])
                    .output()?,
                "reading Git blob",
            )?)),
            _ => Err(format!("{path} must be a regular file in the selected Git tree").into()),
        }
    }

    pub fn read_blobs(
        &self,
        entries: &[Entry],
        mut consume: impl FnMut(&str, &[u8]) -> Result<()>,
    ) -> Result<()> {
        let mut requests = tempfile::tempfile()?;
        for entry in entries {
            writeln!(requests, "{}", entry.oid)?;
        }
        requests.rewind()?;
        let bytes = checked(
            self.command()
                .args(["cat-file", "--batch"])
                .stdin(Stdio::from(requests))
                .output()?,
            "reading Git source blobs",
        )?;
        let mut stream = Cursor::new(bytes.as_slice());
        let mut header = String::new();
        for entry in entries {
            header.clear();
            stream.read_line(&mut header)?;
            let mut fields = header.split_ascii_whitespace();
            let (Some(oid), Some("blob"), Some(size), None) =
                (fields.next(), fields.next(), fields.next(), fields.next())
            else {
                return Err(format!("invalid Git blob header for {}", entry.path).into());
            };
            if oid != entry.oid {
                return Err(format!("unexpected Git blob for {}", entry.path).into());
            }
            let size: usize = size.parse()?;
            let start = usize::try_from(stream.position())?;
            let end = start.checked_add(size).ok_or("invalid Git blob size")?;
            if bytes.get(end) != Some(&b'\n') {
                return Err(format!("incomplete Git blob for {}", entry.path).into());
            }
            consume(&entry.path, &bytes[start..end])?;
            stream.set_position(u64::try_from(end + 1)?);
        }
        if !stream.fill_buf()?.is_empty() {
            return Err("unexpected trailing Git batch data".into());
        }
        Ok(())
    }
}
