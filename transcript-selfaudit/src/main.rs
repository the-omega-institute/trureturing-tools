mod matcher;
mod policy;
mod selftest;
mod transcript;

use std::env;
use std::error::Error;
use std::ffi::OsStr;
use std::fs;
use std::io::{self, Write};
use std::os::unix::ffi::{OsStrExt, OsStringExt};
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode, Stdio};

use unicode_general_category::{GeneralCategory, get_general_category};

fn main() -> ExitCode {
    match run() {
        Ok(status) => ExitCode::from(status),
        Err(error) => {
            eprintln!("SELFAUDIT_ERROR {error}");
            ExitCode::FAILURE
        }
    }
}

fn run() -> Result<u8, Box<dyn Error>> {
    let mut args = env::args_os().skip(1);
    let first = args.next().filter(|arg| !arg.is_empty());
    if first.as_deref() == Some(OsStr::new("--selftest")) {
        return selftest::run();
    }

    let path = if let Some(explicit) = first {
        let path = PathBuf::from(explicit);
        if !path.is_file() {
            missing(b"path", path.as_os_str())?;
            return Ok(2);
        }
        path
    } else {
        let directory = project_dir()?;
        let Some(path) = directory.as_deref().and_then(latest_transcript) else {
            let shown = directory
                .as_deref()
                .map_or(OsStr::new("<未解析>"), Path::as_os_str);
            missing(b"dir", shown)?;
            return Ok(2);
        };
        path
    };

    let (magnitude, negative) = match args.next().filter(|arg| !arg.is_empty()) {
        Some(arg) => parse_window(&arg)?,
        None => (0, false),
    };
    let (commands, task_outputs) = transcript::read(&path)?;
    transcript::audit(&commands, &task_outputs, magnitude, negative)?;
    Ok(0)
}

fn missing(key: &[u8], value: &OsStr) -> io::Result<()> {
    let mut stderr = io::stderr().lock();
    stderr.write_all(b"SELFAUDIT_TRANSCRIPT_NOT_FOUND ")?;
    stderr.write_all(key)?;
    stderr.write_all(b"=")?;
    stderr.write_all(value.as_bytes())?;
    stderr.write_all(b"\n")
}

fn project_dir() -> Result<Option<PathBuf>, Box<dyn Error>> {
    if let Some(directory) = env::var_os("CLAUDE_PROJECT_DIR").filter(|path| !path.is_empty()) {
        return Ok(Some(PathBuf::from(directory)));
    }
    let Ok(output) = Command::new("git")
        .args(["rev-parse", "--path-format=absolute", "--git-common-dir"])
        .stderr(Stdio::null())
        .output()
    else {
        return Ok(None);
    };
    if !output.status.success() {
        return Ok(None);
    }
    let end = output.stdout.iter().rposition(|&byte| byte != b'\n');
    let Some(end) = end else { return Ok(None) };
    let common = &output.stdout[..=end];
    let root = common.strip_suffix(b"/.git").unwrap_or(common);
    if root.is_empty() {
        return Ok(None);
    }
    let mut directory = env::var_os("HOME").ok_or("HOME is unset")?.into_vec();
    directory.extend_from_slice(b"/.claude/projects/");
    directory.extend(
        root.iter()
            .map(|&byte| if byte == b'/' { b'-' } else { byte }),
    );
    Ok(Some(PathBuf::from(OsStr::from_bytes(&directory))))
}

fn latest_transcript(directory: &Path) -> Option<PathBuf> {
    fs::read_dir(directory)
        .ok()?
        .filter_map(Result::ok)
        .filter_map(|entry| {
            let name = entry.file_name();
            let bytes = name.as_bytes();
            if bytes.starts_with(b".") || !bytes.ends_with(b".jsonl") {
                return None;
            }
            let path = entry.path();
            if path.is_dir() {
                return None;
            }
            let modified = fs::symlink_metadata(&path).ok()?.modified().ok()?;
            Some((modified, std::cmp::Reverse(name), path))
        })
        .max()
        .map(|(_, _, path)| path)
}

fn parse_window(value: &OsStr) -> Result<(usize, bool), Box<dyn Error>> {
    let invalid = || format!("invalid recent window {value:?}");
    let digits = value.to_str().ok_or_else(invalid)?.trim();
    let negative = digits.starts_with('-');
    let digits = digits.strip_prefix(['+', '-']).unwrap_or(digits);
    let mut magnitude = 0usize;
    let mut previous_digit = false;
    for ch in digits.chars() {
        if ch == '_' && previous_digit {
            previous_digit = false;
            continue;
        }
        let digit = decimal_digit(ch).ok_or_else(invalid)?;
        magnitude = magnitude.saturating_mul(10).saturating_add(digit);
        previous_digit = true;
    }
    if !previous_digit {
        return Err(invalid().into());
    }
    Ok((magnitude, negative))
}

fn decimal_digit(ch: char) -> Option<usize> {
    if let Some(digit) = ch.to_digit(10) {
        return Some(digit as usize);
    }
    if get_general_category(ch) != GeneralCategory::DecimalNumber {
        return None;
    }
    // Unicode decimal digits occur in contiguous sets of ten, in numeric order.
    let mut first = ch as u32;
    while char::from_u32(first - 1)
        .is_some_and(|ch| get_general_category(ch) == GeneralCategory::DecimalNumber)
    {
        first -= 1;
    }
    Some(((ch as u32 - first) % 10) as usize)
}
