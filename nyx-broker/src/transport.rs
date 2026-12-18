use serde_json::Value;
use std::env;
use std::ffi::{CString, OsStr, OsString};
use std::fs::File;
use std::io;
use std::os::unix::{ffi::OsStrExt, process::ExitStatusExt};
use std::path::{Path, PathBuf};
use std::process::{Command, ExitStatus, Stdio};
use std::thread;
use std::time::{Duration, Instant};

const POOLS_ROUTE: &[&str] = &[
    "proxy",
    "request",
    "oracle",
    "api/v1/oracle/pools",
    "--output",
    "json",
];
const CHAT_ROUTE: &[&str] = &[
    "proxy",
    "request",
    "oracle",
    "api/v1/oracle/openai/v1/chat/completions",
    "--method",
    "POST",
    "--stream",
    "--data",
];
const CHAT_POLL_INTERVAL: Duration = Duration::from_millis(10);

pub fn accessible(path: &Path, mode: libc::c_int) -> bool {
    let Ok(path) = CString::new(path.as_os_str().as_bytes()) else {
        return false;
    };
    // The C string remains valid throughout access(2).
    unsafe { libc::access(path.as_ptr(), mode) == 0 }
}

pub struct Transport(PathBuf);

pub struct ChatOutcome {
    pub exit: i32,
    pub timed_out: bool,
}

impl Transport {
    pub fn resolve() -> Result<Self, String> {
        let name = env::var_os("NYX_CLI")
            .filter(|value| !value.is_empty())
            .unwrap_or_else(|| "nyxid".into());
        let executable = |path: &Path| !path.is_dir() && accessible(path, libc::X_OK);
        let resolved = if name.as_bytes().contains(&b'/') {
            let path = PathBuf::from(&name);
            executable(&path).then_some(path)
        } else {
            // POSIX's default executable search path when PATH is unset.
            let search = env::var_os("PATH").unwrap_or_else(|| "/bin:/usr/bin".into());
            env::split_paths(&search)
                .map(|dir| dir.join(&name))
                .find(|path| executable(path))
        };
        resolved
            .and_then(|path| std::path::absolute(path).ok())
            .map(Self)
            .ok_or_else(|| format!("nyxid executable not found: {}", name.to_string_lossy()))
    }

    fn command(&self, cwd: &Path, route: &[&str]) -> Command {
        let mut command = Command::new(&self.0);
        command.current_dir(cwd).args(route).stdin(Stdio::null());
        command
    }

    fn launch_error(&self, error: io::Error) -> String {
        format!("cannot run {}: {error}", self.0.display())
    }

    pub fn pools(&self, cwd: &Path) -> Result<Vec<Value>, String> {
        let output = self
            .command(cwd, POOLS_ROUTE)
            .output()
            .map_err(|error| self.launch_error(error))?;
        if !output.status.success() {
            return Err(format!(
                "pool listing exited {}: {}",
                carrier_exit(output.status),
                backslash_decode(&output.stderr).trim()
            ));
        }
        let invalid =
            |detail: &dyn std::fmt::Display| format!("pool listing is not a JSON object: {detail}");
        let bytes = output
            .stdout
            .strip_prefix(b"\xef\xbb\xbf")
            .unwrap_or(&output.stdout);
        let document: Value = serde_json::from_slice(bytes).map_err(|error| invalid(&error))?;
        let Value::Object(mut fields) = document else {
            return Err(invalid(&"expected an object"));
        };
        if let Some(Value::Array(pools)) = fields.shift_remove("pools") {
            return Ok(pools);
        }
        Err("pool listing has no `pools` list".into())
    }

    pub fn chat(
        &self,
        cwd: &Path,
        request: &OsStr,
        stream: File,
        stderr: File,
        timeout: Duration,
    ) -> Result<ChatOutcome, String> {
        let mut data_arg = OsString::from("@");
        data_arg.push(request);
        let deadline = Instant::now() + timeout;
        let mut child = self
            .command(cwd, CHAT_ROUTE)
            .arg(data_arg)
            .stdout(stream)
            .stderr(stderr)
            .spawn()
            .map_err(|error| self.launch_error(error))?;
        let wait_error = |error| format!("cannot wait for {}: {error}", self.0.display());

        loop {
            if let Some(status) = child.try_wait().map_err(wait_error)? {
                return Ok(ChatOutcome {
                    exit: carrier_exit(status),
                    timed_out: Instant::now() >= deadline,
                });
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                // The child may exit between try_wait and kill. Reap it in either case.
                if let Err(error) = child.kill()
                    && error.raw_os_error() != Some(libc::ESRCH)
                {
                    return Err(format!("cannot kill {}: {error}", self.0.display()));
                }
                let status = child.wait().map_err(wait_error)?;
                return Ok(ChatOutcome {
                    exit: carrier_exit(status),
                    timed_out: true,
                });
            }
            thread::sleep(remaining.min(CHAT_POLL_INTERVAL));
        }
    }
}

fn carrier_exit(status: ExitStatus) -> i32 {
    status.code().unwrap_or_else(|| {
        -status
            .signal()
            .expect("Unix child exit has a code or signal")
    })
}

fn backslash_decode(mut bytes: &[u8]) -> String {
    use std::fmt::Write as _;
    let mut result = String::new();
    while let Err(error) = std::str::from_utf8(bytes) {
        let (valid, tail) = bytes.split_at(error.valid_up_to());
        result.push_str(std::str::from_utf8(valid).expect("validated prefix"));
        let (invalid, rest) = tail.split_at(error.error_len().unwrap_or(tail.len()));
        for byte in invalid {
            let _ = write!(result, "\\x{byte:02x}");
        }
        bytes = rest;
    }
    result.push_str(std::str::from_utf8(bytes).expect("validated remainder"));
    result
}

pub fn choose_pool<'a>(pools: &'a [Value], explicit: Option<&OsStr>) -> Option<&'a str> {
    let mut chosen = None;
    let mut most_workers = String::new();
    for pool in pools {
        let Some(slug) = pool
            .get("slug")
            .and_then(Value::as_str)
            .filter(|slug| !slug.is_empty())
        else {
            continue;
        };
        if pool.get("is_active") != Some(&Value::Bool(true)) {
            continue;
        }
        let Some(Value::Number(count)) = pool.get("online_workers") else {
            continue;
        };
        let count = count.to_string();
        if count == "0" || !count.bytes().all(|byte| byte.is_ascii_digit()) {
            continue;
        }
        if let Some(explicit) = explicit {
            if explicit == slug {
                return Some(slug);
            }
        } else if (count.len(), count.as_str()) > (most_workers.len(), most_workers.as_str()) {
            chosen = Some(slug);
            most_workers = count;
        }
    }
    chosen
}
