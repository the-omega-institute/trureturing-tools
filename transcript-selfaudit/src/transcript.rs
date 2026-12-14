use std::error::Error;
use std::fs::File;
use std::io::{self, BufRead, BufReader, Write};
use std::path::Path;
use std::sync::LazyLock;

use fancy_regex::Regex;
use serde_json::Value;

use crate::matcher::judge;
use crate::policy::{blocking_task_output, count_finding, window_start};

pub struct BashCall {
    command: Value,
    background: bool,
}

static NONFINITE_JSON: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#""(?:[^"\\]|\\.)*"|(?<![^ \t\[,:])(?:-?Infinity|NaN)(?![^ \t\],}])"#)
        .expect("valid Python JSON constant pattern")
});

fn parse_record(record: &str) -> serde_json::Result<Value> {
    serde_json::from_str(record).or_else(|error| {
        if !record.contains("NaN") && !record.contains("Infinity") {
            return Err(error);
        }
        // json.loads accepts nonfinite literals. Their only use here is as truthy numbers.
        let adjusted = NONFINITE_JSON
            .try_replacen(record, 0, |parts: &fancy_regex::Captures<'_, str>| {
                let token = parts.get(0).expect("matched token").as_str();
                if token.starts_with('"') {
                    token.to_owned()
                } else {
                    "1e9999".into()
                }
            })
            .map_err(|_| error)?;
        serde_json::from_str(&adjusted)
    })
}

pub fn read(path: &Path) -> Result<(Vec<BashCall>, Vec<Value>), Box<dyn Error>> {
    let mut commands = Vec::new();
    let mut task_outputs = Vec::new();
    let input = File::open(path).map_err(|error| format!("{}: {error}", path.display()))?;
    for line in BufReader::new(input).lines() {
        // Python's text reader splits LF, CRLF and bare CR.
        for record in line?.split('\r') {
            let Ok(event) = parse_record(record) else {
                continue;
            };
            let event = event
                .as_object()
                .ok_or("transcript record is not an object")?;
            let Some(message) = event.get("message").filter(|value| truthy(value)) else {
                continue;
            };
            let message = message.as_object().ok_or("message is not an object")?;
            let Some(content) = message.get("content").filter(|value| truthy(value)) else {
                continue;
            };
            let calls = match content {
                Value::Array(calls) => calls,
                // Iteration over these types only yields strings, never tool calls.
                Value::String(_) | Value::Object(_) => continue,
                _ => return Err("message content is not iterable".into()),
            };
            for call in calls
                .iter()
                .filter(|call| call.get("type").and_then(Value::as_str) == Some("tool_use"))
            {
                match call.get("name").and_then(Value::as_str) {
                    Some("Bash") => {
                        let input = call
                            .get("input")
                            .and_then(Value::as_object)
                            .ok_or("Bash input is missing or is not an object")?;
                        commands.push(BashCall {
                            command: input.get("command").cloned().unwrap_or_else(|| "".into()),
                            background: input.get("run_in_background").is_some_and(truthy),
                        });
                    }
                    Some("TaskOutput") => {
                        task_outputs.push(call.get("input").cloned().unwrap_or(Value::Null));
                    }
                    _ => {}
                }
            }
        }
    }
    Ok((commands, task_outputs))
}

fn truthy(value: &Value) -> bool {
    match value {
        Value::Null => false,
        Value::Bool(value) => *value,
        Value::Number(value) => value.as_f64() != Some(0.0),
        Value::String(value) => !value.is_empty(),
        Value::Array(value) => !value.is_empty(),
        Value::Object(value) => !value.is_empty(),
    }
}

pub fn audit(
    commands: &[BashCall],
    task_outputs: &[Value],
    magnitude: usize,
    negative: bool,
) -> Result<(), Box<dyn Error>> {
    let commands = &commands[window_start(commands.len(), magnitude, negative)..];
    let task_outputs = &task_outputs[window_start(task_outputs.len(), magnitude, negative)..];
    let mut amp = 0;
    let mut legal = 0;
    let mut foreground = 0;
    let mut extra_wait = 0;
    let mut stderr = io::stderr().lock();
    for (index, call) in commands.iter().enumerate() {
        let command = match &call.command {
            Value::String(command) => command,
            // Historical self-exclusion uses Python's membership operation.
            Value::Array(items) if items.iter().any(|item| item.as_str() == Some("selfaudit")) => {
                continue;
            }
            Value::Object(items) if items.contains_key("selfaudit") => continue,
            _ => return Err("Bash command is not a string".into()),
        };
        let flags = judge(command, call.background)?;
        let end = command
            .char_indices()
            .nth(140)
            .map_or(command.len(), |(index, _)| index);
        let excerpt = &command[..end];
        amp = count_finding(amp, flags.amp_without_wait);
        legal = count_finding(legal, flags.amp_with_wait);
        foreground = count_finding(foreground, flags.foreground_long);
        extra_wait = count_finding(extra_wait, flags.extra_wait);
        if flags.amp_without_wait {
            writeln!(stderr, "[i   #{index}] {excerpt}")?;
        }
        if flags.foreground_long {
            writeln!(stderr, "[ii  #{index}] {excerpt}")?;
        }
        if flags.extra_wait {
            writeln!(stderr, "[iii #{index}] {excerpt}")?;
        }
    }
    for (index, input) in task_outputs.iter().enumerate() {
        if truthy(input) && !input.is_object() {
            return Err("TaskOutput input is not an object".into());
        }
        let blocked = blocking_task_output(input.get("block").and_then(Value::as_bool));
        extra_wait = count_finding(extra_wait, blocked);
        if blocked {
            writeln!(stderr, "[iii-a #{index}] TaskOutput block=true")?;
        }
    }
    let count = commands.len();
    writeln!(
        io::stdout().lock(),
        "bash_calls={count} viol_i_amp_no_wait={amp} legal_amp_with_wait={legal} \
         viol_ii_foreground_long={foreground} viol_iii_extra_wait_channel={extra_wait}"
    )?;
    Ok(())
}
