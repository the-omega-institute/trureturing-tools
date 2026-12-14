use std::collections::BTreeSet;
use std::env;
use std::ffi::OsString;
use std::io;
use std::path::PathBuf;
use trureturing_host_cleanup::sweep::{self, Options};

fn options(mut arguments: impl Iterator<Item = OsString>) -> Result<Options, String> {
    if arguments.next().as_deref() != Some(std::ffi::OsStr::new("clean")) {
        return Err("expected clean".into());
    }
    let user_home = PathBuf::from(env::var_os("HOME").ok_or("HOME missing")?);
    let mut options = Options {
        repository: env::current_dir().map_err(|e| e.to_string())?,
        codex: env::var_os("CODEX_HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| user_home.join(".codex")),
        sshx: env::var_os("SSHX_HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| user_home.join(".sshx")),
        user_home,
        worktree_program: "chrono-worktree".into(),
        temporary: BTreeSet::new(),
        base: "origin/dev".into(),
        age: 24.,
        delete: false,
        verbose: false,
    };
    while let Some(arg) = arguments.next() {
        let key = arg.to_str().ok_or("invalid option name")?;
        let next = || format!("{key} requires a value");
        match key {
            "--repository" => options.repository = arguments.next().ok_or_else(next)?.into(),
            "--codex-home" => options.codex = arguments.next().ok_or_else(next)?.into(),
            "--sshx-home" => options.sshx = arguments.next().ok_or_else(next)?.into(),
            "--tmp-root" => {
                options
                    .temporary
                    .insert(arguments.next().ok_or_else(next)?.into());
            }
            "--worktree-program" => {
                options.worktree_program = arguments.next().ok_or_else(next)?.into()
            }
            "--base" => {
                options.base = arguments
                    .next()
                    .ok_or_else(next)?
                    .into_string()
                    .map_err(|_| "invalid base")?
            }
            "--min-age-hours" => {
                options.age = arguments
                    .next()
                    .ok_or_else(next)?
                    .to_str()
                    .ok_or("invalid age")?
                    .parse()
                    .map_err(|_| "invalid age")?;
                if !options.age.is_finite() || options.age < 0. {
                    return Err("age must be a finite nonnegative number of hours".into());
                }
            }
            "--delete" => options.delete = true,
            "--verbose" => options.verbose = true,
            _ => return Err(format!("unexpected option {key}")),
        }
    }
    if options.temporary.is_empty() {
        options
            .temporary
            .extend([PathBuf::from("/tmp"), env::temp_dir()]);
    }
    Ok(options)
}

fn main() {
    let args: Vec<_> = env::args_os().skip(1).collect();
    if args == [std::ffi::OsStr::new("--version")] {
        println!("trureturing-host-cleanup {}", env!("CARGO_PKG_VERSION"));
        return;
    }
    if args == [std::ffi::OsStr::new("--help")] {
        println!(
            "trureturing-host-cleanup clean [--repository PATH] [--base LABEL] [--min-age-hours HOURS] [--codex-home PATH] [--sshx-home PATH] [--tmp-root PATH] [--worktree-program PROGRAM] [--delete] [--verbose]"
        );
        return;
    }
    let result = options(args.into_iter())
        .map_err(io::Error::other)
        .and_then(sweep::run);
    match result {
        Ok(true) => {}
        Ok(false) => std::process::exit(1),
        Err(e) => {
            eprintln!("HOST_CLEANUP_FAILED {e}");
            std::process::exit(1);
        }
    }
}
