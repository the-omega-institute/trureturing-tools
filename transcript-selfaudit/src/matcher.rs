use std::sync::LazyLock;

use fancy_regex::{Regex, RegexBuilder};

use crate::policy::{CommandFacts, Findings, classify};

static HEREDOC: LazyLock<Regex> = LazyLock::new(|| pattern(r"(?s)<<'?([A-Z]+)'?.*?\n\1(\n|\z)"));
static QUOTED: LazyLock<Regex> = LazyLock::new(|| pattern(r#"'[^']*'|"(?:[^"\\]|\\.)*""#));
static LONG: LazyLock<Regex> = LazyLock::new(|| {
    pattern(concat!(
        r"(^|;|&&|\|)[\s\x1c-\x1f]*(",
        r"bash [^\n]*(land\.sh|run-codex-worker\.sh)",
        r"|make (lean|gate|ingest|cover|deposit|emit|test)(?![\pL\pN_])",
        r"|python3 [^\n]*(nyx\.py ask|run-oracle-worker\.py)(?![^\n;|&]*--help)",
        r"|dotnet test(?![^\n;|&]*--help))",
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
        facts.long_command = !background && LONG.is_match(&*normalized)?;
        facts.sleep = SLEEP.is_match(&*normalized)?;
        facts.task_path = facts.sleep && TASK_PATH.is_match(&*normalized)?;
    }
    Ok(classify(facts))
}
