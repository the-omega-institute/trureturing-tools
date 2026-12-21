use std::{
    collections::{BTreeMap, btree_map::Entry},
    fs,
    io::{self, Read, Write},
    path::Path,
    process::Command,
    str,
    sync::LazyLock,
};

use flate2::bufread::MultiGzDecoder;
use regex::Regex;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

use crate::{Result, git::Worktree};

pub const RULE: &str = "tools/StrataLint.Engine/Rules/RepositoryRules.Structure.cs";
const SCHEMA: u32 = 1;
const PIN: &str = "Meta/tools-release.json";
const DESCRIPTOR: &str = "Meta/headroom-input.json";
const PROJECTION: &str = "Meta/headroom-input.rows.json";

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Descriptor {
    schema: u32,
    source: String,
    path: String,
    sha256: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    archive_sha256: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Projection {
    schema: u32,
    limits: [u64; 2],
    limit_source_sha256: String,
    lines: Vec<(String, u64)>,
    source: String,
}

#[derive(Deserialize)]
struct ReleasePin {
    sha256: String,
    // Earlier pinned revisions may omit source_sha.
    source_sha: Option<String>,
}

pub struct Survey {
    pub limits: [u64; 2],
    pub lines: Vec<(String, u64)>,
    limit_source_sha256: String,
}

#[derive(Default)]
struct Census {
    lines: BTreeMap<String, u64>,
    rule: Option<([u64; 2], String)>,
}

fn digest(bytes: &[u8]) -> String {
    format!("{:x}", Sha256::digest(bytes))
}

fn hex_id(id: &str, length: usize) -> bool {
    id.len() == length
        && id
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn source_id(id: &str) -> bool {
    hex_id(id, 40) || hex_id(id, 64)
}

fn git_path(path: &str) -> bool {
    !path.contains('\0') && path.split('/').all(|part| !matches!(part, "" | "." | ".."))
}

fn source_path(path: &str) -> bool {
    path.ends_with(".cs") || path.ends_with(".sh")
}

static LIMITS: LazyLock<[Regex; 2]> = LazyLock::new(|| {
    ["ArtifactHardLineLimit", "DirectoryFileLimit"]
        .map(|name| Regex::new(&format!(r"\b{name}\s*=\s*([0-9]+)")).expect("fixed limit pattern"))
});

impl Census {
    fn add(&mut self, path: &str, bytes: &[u8]) -> Result<()> {
        let relative = path
            .strip_prefix("tools/")
            .ok_or("source path outside tools")?;
        if !git_path(relative) {
            return Err(format!("invalid Tools source path {path:?}").into());
        }
        match self.lines.entry(relative.to_owned()) {
            Entry::Vacant(row) => row.insert(u64::try_from(
                bytes.iter().filter(|&&b| b == b'\n').count(),
            )?),
            Entry::Occupied(_) => {
                return Err(format!("duplicate Tools source path {path:?}").into());
            }
        };
        if path == RULE {
            let data = str::from_utf8(bytes)?;
            let mut limits = [0; 2];
            for (limit, pattern) in limits.iter_mut().zip(LIMITS.iter()) {
                let capture = pattern
                    .captures(data)
                    .ok_or("missing capacity limit in Tools rule")?;
                *limit = capture[1].parse()?;
            }
            self.rule = Some((limits, digest(bytes)));
        }
        Ok(())
    }

    fn finish(self) -> Result<Survey> {
        let (limits, limit_source_sha256) =
            self.rule.ok_or("selected source has no capacity rule")?;
        Ok(Survey {
            limits,
            lines: self.lines.into_iter().collect(),
            limit_source_sha256,
        })
    }
}

fn from_tree(worktree: &Worktree, tree: &str, canonical: bool) -> Result<Survey> {
    let mut sources = Vec::new();
    for entry in worktree.entries(tree, "tools", true)? {
        if canonical && (!entry.is_regular() || entry.path == "tools/LICENSE") {
            return Err(format!("invalid Tools release member {:?}", entry.path).into());
        }
        if entry.is_regular() && entry.path.starts_with("tools/") && source_path(&entry.path) {
            sources.push(entry);
        }
    }
    if canonical && worktree.read_path(tree, "LICENSE")?.is_none() {
        return Err("Tools release requires the repository LICENSE".into());
    }
    let mut census = Census::default();
    worktree.read_blobs(&sources, |path, bytes| census.add(path, bytes))?;
    census.finish()
}

fn from_archive(path: &Path, sha256: &str) -> Result<Survey> {
    // Verify and parse the same snapshot even if the cache path is replaced.
    let bytes = fs::read(path).map_err(|error| format!("reading {}: {error}", path.display()))?;
    if digest(&bytes) != sha256 {
        return Err(format!("tools release digest mismatch: {}", path.display()).into());
    }
    let mut archive = tar::Archive::new(MultiGzDecoder::new(bytes.as_slice()));
    let mut census = Census::default();
    for entry in archive.entries()? {
        let mut entry = entry?;
        if !entry.header().entry_type().is_file() {
            continue;
        }
        let name = entry.path_bytes();
        if !name.starts_with(b"tools/") || !(name.ends_with(b".cs") || name.ends_with(b".sh")) {
            continue;
        }
        let name = str::from_utf8(&name)?.to_owned();
        let mut data = Vec::new();
        entry.read_to_end(&mut data)?;
        census.add(&name, &data)?;
    }
    // The tar end marker can precede the gzip checksum.
    io::copy(&mut archive.into_inner(), &mut io::sink())?;
    census.finish()
}

impl Projection {
    fn validate(&self, source: &str) -> Result<()> {
        if self.schema != SCHEMA || self.source != source {
            return Err("survey input identity mismatch".into());
        }
        if self.limits.contains(&0) || !hex_id(&self.limit_source_sha256, 64) {
            return Err("invalid capacity limits or rule digest in survey input".into());
        }
        let mut previous = "";
        let mut has_rule = false;
        for (path, _) in &self.lines {
            if !git_path(path) || !source_path(path) || path.as_str() <= previous {
                return Err(format!("invalid or unordered survey path {path:?}").into());
            }
            has_rule |= RULE.strip_prefix("tools/") == Some(path);
            previous = path;
        }
        if !has_rule {
            return Err("survey input has no capacity rule row".into());
        }
        Ok(())
    }
}

fn from_descriptor(worktree: &Worktree, tree: &str, descriptor: &Descriptor) -> Result<Survey> {
    if descriptor.schema != SCHEMA
        || !source_id(&descriptor.source)
        || !git_path(&descriptor.path)
        || !hex_id(&descriptor.sha256, 64)
        || descriptor
            .archive_sha256
            .as_ref()
            .is_some_and(|value| !hex_id(value, 64))
    {
        return Err("invalid headroom input declaration".into());
    }
    let bytes = worktree
        .read_path(tree, &descriptor.path)?
        .ok_or_else(|| format!("missing declared survey input {}", descriptor.path))?;
    if digest(&bytes) != descriptor.sha256 {
        return Err("survey input digest mismatch".into());
    }
    // The first release wrote gzip. Historical Git revisions retain those bytes and digests.
    let projection: Projection = if bytes.starts_with(&[0x1f, 0x8b]) {
        serde_json::from_reader(MultiGzDecoder::new(bytes.as_slice()))?
    } else {
        serde_json::from_slice(&bytes)?
    };
    projection.validate(&descriptor.source)?;
    Ok(Survey {
        limits: projection.limits,
        lines: projection.lines,
        limit_source_sha256: projection.limit_source_sha256,
    })
}

pub fn load(worktree: &Worktree, tree: &str) -> Result<Survey> {
    let pin: Option<ReleasePin> = worktree
        .read_path(tree, PIN)?
        .map(|bytes| serde_json::from_slice(&bytes))
        .transpose()?;
    if pin.as_ref().is_some_and(|p| !hex_id(&p.sha256, 64)) {
        return Err(format!("invalid tools digest in {PIN}").into());
    }
    if let Some(bytes) = worktree.read_path(tree, DESCRIPTOR)? {
        let descriptor: Descriptor = serde_json::from_slice(&bytes)?;
        let survey = from_descriptor(worktree, tree, &descriptor)?;
        // An ordinary revision may advance the aggregate before refreshing its survey.
        // A composed release can keep the same review source and change its archive.
        if pin.as_ref().is_none_or(|selected| {
            descriptor.archive_sha256.as_ref() == Some(&selected.sha256)
                && selected
                    .source_sha
                    .as_deref()
                    .is_none_or(|source| source == descriptor.source)
        }) {
            return Ok(survey);
        }
    }
    if let Some(pin) = pin {
        let path = worktree
            .root
            .join("build/tools-releases")
            .join(format!("{}.tar.gz", pin.sha256));
        if !path.try_exists()? {
            let output = Command::new("python3")
                .current_dir(&worktree.root)
                .env("GIT_NO_REPLACE_OBJECTS", "1")
                .arg(worktree.root.join(".github/scripts/install-tools.py"))
                .args(["--cache-revision", tree])
                .output()?;
            if !output.status.success() {
                return Err(format!(
                    "historical tools installer failed ({}): {}",
                    output.status,
                    String::from_utf8_lossy(&output.stderr).trim()
                )
                .into());
            }
        }
        return from_archive(&path, &pin.sha256);
    }
    from_tree(worktree, tree, false)
}

pub fn export_tree(source: &str, output: &Path) -> Result<()> {
    if !source_id(source) {
        return Err("tree export requires a full Tools commit ID".into());
    }
    let worktree = Worktree::discover()?;
    if worktree.resolve(source, "commit")?.as_deref() != Some(source) {
        return Err("tree export source is not the full ID of a Tools commit".into());
    }
    let tree = worktree
        .resolve(source, "tree")?
        .ok_or("missing Tools source tree")?;
    write_projection(source, None, from_tree(&worktree, &tree, true)?, output)
}

pub fn export_archive(archive: &Path, pin: &Path, output: &Path) -> Result<()> {
    let pin: ReleasePin = serde_json::from_slice(&fs::read(pin)?)?;
    let source = pin
        .source_sha
        .filter(|source| source_id(source))
        .ok_or("archive export requires a pin with a full source_sha")?;
    if !hex_id(&pin.sha256, 64) {
        return Err("archive export requires a pin with a valid sha256".into());
    }
    write_projection(
        &source,
        Some(&pin.sha256),
        from_archive(archive, &pin.sha256)?,
        output,
    )
}

fn write_projection(
    source: &str,
    archive_sha256: Option<&str>,
    survey: Survey,
    output: &Path,
) -> Result<()> {
    let projection = Projection {
        schema: SCHEMA,
        limits: survey.limits,
        limit_source_sha256: survey.limit_source_sha256,
        lines: survey.lines,
        source: source.to_owned(),
    };
    projection.validate(source)?;
    let mut bytes = serde_json::to_vec(&projection)?;
    bytes.push(b'\n');
    let descriptor = Descriptor {
        schema: SCHEMA,
        source: source.to_owned(),
        path: PROJECTION.to_owned(),
        sha256: digest(&bytes),
        archive_sha256: archive_sha256.map(str::to_owned),
    };
    let mut json = serde_json::to_vec_pretty(&descriptor)?;
    json.push(b'\n');

    fs::create_dir_all(output)?;
    let mut projection_file = tempfile::NamedTempFile::new_in(output)?;
    let mut descriptor_file = tempfile::NamedTempFile::new_in(output)?;
    projection_file.write_all(&bytes)?;
    descriptor_file.write_all(&json)?;
    projection_file.persist(output.join("headroom-input.rows.json"))?;
    descriptor_file.persist(output.join("headroom-input.json"))?;
    Ok(())
}
