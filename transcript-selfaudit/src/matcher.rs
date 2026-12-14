use std::sync::LazyLock;

use fancy_regex::{Captures, Regex, RegexBuilder};

use crate::policy::{CommandFacts, Findings, classify};

static HEREDOC: LazyLock<Regex> = LazyLock::new(|| pattern(r"(?s)<<'?([A-Z]+)'?.*?\n\1(\n|\z)"));
static QUOTED: LazyLock<Regex> = LazyLock::new(|| pattern(r#"'[^']*'|"(?:[^"\\]|\\.)*""#));
static LONG: LazyLock<Regex> = LazyLock::new(|| {
    pattern(concat!(
        r"(^|;|&&|\|)[\s\x1c-\x1f]*(",
        r"bash [^\n]*(land\.sh|run-codex-worker\.sh)",
        r"|make (lean|gate|ingest|cover|deposit|emit|test)(?![\pL\pN_])",
        r"|dotnet test(?![^\n;|&]*--help))",
    ))
});
static ORACLE_LONG: LazyLock<Regex> = LazyLock::new(|| {
    pattern(concat!(
        r"(?:^|[\n;|&]|\$\()[\s\x1c-\x1f]*",
        r"(?:",
        r"(?:(?:[^\s\x1c-\x1f;|&]*/)?mise[\s\x1c-\x1f]+",
        r"(?:(?:-q|--quiet|(?:-C|--cd)[\s\x1c-\x1f]+[^\s\x1c-\x1f]+)[\s\x1c-\x1f]+)*",
        r"exec[\s\x1c-\x1f]+http:trureturing-nyx-broker[\s\x1c-\x1f]+--[\s\x1c-\x1f]+)?",
        r"(?:[^\s\x1c-\x1f;|&]*/)?trureturing-nyx-broker[\s\x1c-\x1f]+ask",
        r"|(?:[^\s\x1c-\x1f;|&]*/)?python3[\s\x1c-\x1f]+",
        r"(?:-[BEIObsSuvx]+[\s\x1c-\x1f]+)*(?:--[\s\x1c-\x1f]+)?",
        r"(?:[^\s\x1c-\x1f;|&]*/)?(?:nyx\.py[\s\x1c-\x1f]+ask|run-oracle-worker\.py)",
        r")(?=[\s\x1c-\x1f;|&)]|\z)",
        r"(?![^\n;|&]*(?<![^\s\x1c-\x1f])(?:--help|-h)(?=[\s\x1c-\x1f;|&)]|\z))",
    ))
});
static SLEEP: LazyLock<Regex> = LazyLock::new(|| {
    pattern(concat!(
        r"(^|;|&&|\|\||(?<![\pL\pN_])(?:do|then)(?![\pL\pN_]))",
        r"[\s\x1c-\x1f]*sleep[\s\x1c-\x1f]",
    ))
});
static TASK_PATH: LazyLock<Regex> = LazyLock::new(|| pattern(r"/tasks/[A-Za-z0-9_]+\.output"));

fn pattern(source: &str) -> Regex {
    RegexBuilder::new(source)
        .backtrack_limit(usize::MAX)
        .build()
        .expect("valid self-audit pattern")
}

fn oracle_literal(quoted: &Captures<'_, str>) -> &'static str {
    let literal = &quoted[0];
    match &literal[1..literal.len() - 1] {
        "-h" => "-h",
        "--help" => "--help",
        _ => "_quoted_",
    }
}

pub fn judge(command: &str, background: bool) -> Result<Findings, fancy_regex::Error> {
    let mut facts = CommandFacts {
        selfaudit: command.contains("selfaudit"),
        trailing_amp: false,
        mentions_wait: false,
        background,
        long_command: false,
        sleep: false,
        task_path: false,
    };
    if !facts.selfaudit {
        let body = HEREDOC.try_replacen(command, 0, "")?;
        let normalized = QUOTED.try_replacen(&body, 0, " ")?;
        facts.trailing_amp = normalized.split('\n').any(|line| {
            line.trim_end_matches(|c: char| c.is_whitespace() || matches!(c, '\x1c'..='\x1f'))
                .ends_with('&')
        });
        facts.mentions_wait = normalized.contains("wait");
        facts.long_command = !background
            && (LONG.is_match(&*normalized)?
                || ORACLE_LONG.is_match(&*QUOTED.try_replacen(&body, 0, oracle_literal)?)?);
        facts.sleep = SLEEP.is_match(&*normalized)?;
        facts.task_path = facts.sleep && TASK_PATH.is_match(&*normalized)?;
    }
    Ok(classify(facts))
}
