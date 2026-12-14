use crate::transport::accessible;
use std::fs::{self, File};
use std::io::{self, Write};
use std::os::unix::fs::MetadataExt;
use std::path::{Component, Path, PathBuf};

pub struct Artifacts {
    pub answer: PathBuf,
    pub request: PathBuf,
    pub stream: PathBuf,
    pub stderr: PathBuf,
    pub status: PathBuf,
}

impl Artifacts {
    pub fn check(brief: &Path, out: PathBuf) -> Result<Self, String> {
        if !brief.is_file() || !accessible(brief, libc::R_OK) {
            return Err(format!("brief is not a readable file: {}", brief.display()));
        }
        let cwd = parent(&out);
        if !cwd.is_dir() {
            return Err(format!(
                "output directory does not exist: {}",
                cwd.display()
            ));
        }
        let suffix = |suffix: &str| {
            let mut path = out.as_os_str().to_owned();
            path.push(suffix);
            PathBuf::from(path)
        };
        let paths = Self {
            request: suffix(".request.json"),
            stream: suffix(".stream"),
            stderr: suffix(".stderr"),
            status: suffix(".status.json"),
            answer: out,
        };
        for path in paths.all() {
            if same_file(brief, path) {
                return Err(format!(
                    "artifact would overwrite the brief: {}",
                    path.display()
                ));
            }
            if path.exists() && !path.is_file() {
                return Err(format!(
                    "artifact path is not a regular file: {}",
                    path.display()
                ));
            }
        }
        Ok(paths)
    }

    pub fn clear(&self) -> io::Result<()> {
        for path in self.all() {
            match fs::remove_file(path) {
                Err(error) if error.kind() == io::ErrorKind::NotFound => {}
                result => result?,
            }
        }
        Ok(())
    }

    pub fn start_attempt(&self) -> io::Result<(File, File)> {
        Ok((File::create(&self.stream)?, File::create(&self.stderr)?))
    }

    fn all(&self) -> [&Path; 5] {
        [
            &self.answer,
            &self.request,
            &self.stream,
            &self.stderr,
            &self.status,
        ]
    }
}

pub fn parent(path: &Path) -> &Path {
    path.parent()
        .filter(|path| !path.as_os_str().is_empty())
        .unwrap_or(Path::new("."))
}

pub fn argument_path(path: &Path) -> PathBuf {
    let normalized: PathBuf = path
        .components()
        .filter(|part| *part != Component::CurDir)
        .collect();
    if normalized.as_os_str().is_empty() {
        ".".into()
    } else {
        normalized
    }
}

fn same_file(left: &Path, right: &Path) -> bool {
    if left == right {
        return true;
    }
    match (fs::metadata(left), fs::metadata(right)) {
        (Ok(left), Ok(right)) => (left.dev(), left.ino()) == (right.dev(), right.ino()),
        _ => false,
    }
}

pub fn write_atomically(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let mut prefix = path
        .file_name()
        .expect("artifact has a filename")
        .to_os_string();
    prefix.push(".");
    let mut temporary = tempfile::Builder::new()
        .prefix(&prefix)
        .suffix(".tmp")
        .tempfile_in(parent(path))?;
    temporary.write_all(bytes)?;
    temporary.persist(path).map_err(|error| error.error)?;
    Ok(())
}
