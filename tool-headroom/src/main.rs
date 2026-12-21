mod git;
mod input;
mod policy;

use std::{
    collections::BTreeMap,
    env,
    error::Error,
    ffi::OsString,
    io::{self, Write},
    path::Path,
    process::ExitCode,
    sync::LazyLock,
};

use git::Worktree;
use input::Survey;
use num_bigint::{BigInt, Sign};
use regex::Regex;

type Result<T> = std::result::Result<T, Box<dyn Error>>;

const DEFAULT_REVISION: &str = "origin/dev";
const MISSING_REVISION: &str = "refs/heads/__no_such_ref__";
const USAGE: &str = "usage: trureturing-tool-headroom [REV] [MARGIN]
       trureturing-tool-headroom --selftest
       trureturing-tool-headroom export --source FULL_TOOLS_COMMIT --output-dir STAGING_META
       trureturing-tool-headroom export --archive ARCHIVE --pin RELEASE_PIN --output-dir STAGING_META";

static DECIMAL_DIGIT: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^\p{Nd}$").expect("fixed digit pattern"));

fn is_decimal_digit(character: char) -> bool {
    DECIMAL_DIGIT.is_match(character.encode_utf8(&mut [0; 4]))
}

fn decimal_digit(character: char) -> Option<u8> {
    if let Some(digit) = character.to_digit(10) {
        return Some(digit as u8);
    }
    if !is_decimal_digit(character) {
        return None;
    }
    // Adjacent Unicode decimal sets each contain ten digits in value order.
    let start = (0..u32::from(character))
        .rev()
        .map_while(char::from_u32)
        .take_while(|&prior| is_decimal_digit(prior))
        .count();
    Some((start % 10) as u8)
}

fn parse_margin(text: &str) -> Result<BigInt> {
    let text_trimmed = text.trim();
    let (sign, digits) = match text_trimmed.as_bytes().first() {
        Some(b'+') => (Sign::Plus, &text_trimmed[1..]),
        Some(b'-') => (Sign::Minus, &text_trimmed[1..]),
        _ => (Sign::Plus, text_trimmed),
    };
    let invalid = || format!("invalid literal for int() with base 10: '{text}'");
    let mut bytes = Vec::new();
    for group in digits.split('_') {
        if group.is_empty() {
            return Err(invalid().into());
        }
        for character in group.chars() {
            bytes.push(decimal_digit(character).ok_or_else(invalid)?);
        }
    }
    Ok(BigInt::from_radix_be(sign, &bytes, 10).expect("decimal digits validated"))
}

fn write_rows(
    out: &mut impl Write,
    mut rows: Vec<(String, u64)>,
    limit: u64,
    margin: i128,
    unit: &str,
    width: usize,
) -> Result<()> {
    // Rows arrive in ascending path order and the sort preserves ties.
    rows.sort_by_key(|(_, count)| policy::count_key(*count));
    for (path, count) in rows {
        if let Some(left) = policy::report_row(limit, count, margin) {
            writeln!(out, "  余量{left:4}  {count:width$} {unit}  {path}")?;
        }
    }
    Ok(())
}

fn report(out: &mut impl Write, rev: &str, margin: &BigInt, survey: Survey) -> Result<()> {
    let [line_limit, directory_limit] = survey.limits;
    let mut directories = BTreeMap::new();
    for (path, _) in &survey.lines {
        if path.ends_with(".cs") {
            let parent = path.rsplit_once('/').map_or("", |(parent, _)| parent);
            *directories.entry(parent.to_owned()).or_insert(0) += 1;
        }
    }
    // A u64 difference lies strictly inside the i128 endpoints.
    let cutoff = i128::try_from(margin).unwrap_or_else(|_| match margin.sign() {
        Sign::Minus => i128::MIN,
        _ => i128::MAX,
    });
    writeln!(
        out,
        "rev={rev}  行数硬线={line_limit}  目录上限={directory_limit}  报告阈值=余量<{margin}"
    )?;
    writeln!(out, "--- 文件(按余量升序) ---")?;
    write_rows(out, survey.lines, line_limit, cutoff, "行", 4)?;
    writeln!(out, "--- 目录(按余量升序) ---")?;
    write_rows(
        out,
        directories.into_iter().collect(),
        directory_limit,
        cutoff,
        "个",
        3,
    )?;
    Ok(())
}

fn survey(args: &[OsString], revision: &str, selftest: bool, out: &mut impl Write) -> Result<()> {
    if args.len() > if selftest { 1 } else { 2 } {
        return Err("too many arguments".into());
    }
    let worktree = Worktree::discover()?;
    let tree = worktree
        .resolve(revision, "tree")?
        .ok_or_else(|| format!("cannot resolve Git revision {revision}"))?;
    let survey = input::load(&worktree, &tree)?;
    if selftest {
        let [line_limit, directory_limit] = survey.limits;
        if survey.limits.contains(&0) {
            return Err("  FAIL 阈值非正整数".into());
        }
        writeln!(
            out,
            "  ok   解析阈值 行={line_limit} 目录={directory_limit}"
        )?;
        if worktree.resolve(MISSING_REVISION, "tree")?.is_some() {
            return Err("  FAIL 不存在的 rev 未 fail-closed".into());
        }
        writeln!(out, "  ok   不存在的 rev 已 fail-closed")?;
        writeln!(out, "SELFTEST_PASS")?;
        return Ok(());
    }
    let margin = match args.get(1) {
        Some(value) => parse_margin(value.to_str().ok_or("margin is not valid UTF-8")?)?,
        None => BigInt::from(50),
    };
    report(out, revision, &margin, survey)
}

fn export(args: &[OsString]) -> Result<()> {
    let (mut source, mut archive, mut pin, mut output) = (None, None, None, None);
    let mut args = args.iter();
    while let Some(flag) = args.next() {
        let destination = match flag.to_str() {
            Some("--source") => &mut source,
            Some("--archive") => &mut archive,
            Some("--pin") => &mut pin,
            Some("--output-dir") => &mut output,
            _ => return Err(format!("unknown export flag {flag:?}").into()),
        };
        let value = args
            .next()
            .ok_or_else(|| format!("missing value for {flag:?}"))?;
        if destination.replace(value).is_some() {
            return Err(format!("duplicate export flag {flag:?}").into());
        }
    }
    let output = Path::new(output.ok_or("export requires --output-dir")?);
    match (source, archive, pin) {
        (Some(source), None, None) => {
            input::export_tree(source.to_str().ok_or("invalid source ID")?, output)
        }
        (None, Some(archive), Some(pin)) => {
            input::export_archive(Path::new(archive), Path::new(pin), output)
        }
        _ => Err("export requires --source or the pair --archive and --pin".into()),
    }
}

fn main() -> ExitCode {
    let args: Vec<_> = env::args_os().skip(1).collect();
    if args.len() == 1 && (args[0] == "--help" || args[0] == "-h") {
        println!("{USAGE}");
        return ExitCode::SUCCESS;
    }
    if args.first().is_some_and(|arg| arg == "export") {
        if args.get(1).is_some_and(|arg| arg == "--help") && args.len() == 2 {
            println!("{USAGE}");
            return ExitCode::SUCCESS;
        }
        return match export(&args[1..]) {
            Ok(()) => ExitCode::SUCCESS,
            Err(error) => {
                eprintln!("HEADROOM_EXPORT_FAILED: {error}");
                ExitCode::from(2)
            }
        };
    }
    let selftest = args.first().is_some_and(|arg| arg == "--selftest");
    let revision = match args.first().filter(|_| !selftest) {
        Some(arg) => match arg.to_str() {
            Some(revision) => revision,
            None => {
                eprintln!(
                    "HEADROOM_LIMITS_UNREADABLE rev={} src={}: revision is not valid UTF-8",
                    arg.to_string_lossy(),
                    input::RULE
                );
                return ExitCode::from(2);
            }
        },
        None => DEFAULT_REVISION,
    };
    let mut out = io::stdout().lock();
    match survey(&args, revision, selftest, &mut out).and_then(|()| Ok(out.flush()?)) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            if selftest && error.to_string().starts_with("  FAIL ") {
                eprintln!("{error}");
            } else {
                eprintln!(
                    "HEADROOM_LIMITS_UNREADABLE rev={revision} src={}: {error}",
                    input::RULE
                );
            }
            ExitCode::from(if selftest { 1 } else { 2 })
        }
    }
}
