mod artifacts;
mod policy;
mod stream;
mod transport;

use artifacts::{Artifacts, argument_path, parent, write_atomically};
use policy::Reason;
use serde::Serialize;
use serde_json::{Value, json};
use std::env;
use std::fs;
use std::io::{self, Write};
use std::path::Path;
use std::process::ExitCode;
use std::time::Duration;
use transport::{Transport, choose_pool};
use unicode_general_category::{GeneralCategory, get_general_category};

const MAX_RECONNECTS: u8 = 100;
const DEFAULT_CHAT_TIMEOUT_SECONDS: u64 = 600;
const MAX_CHAT_TIMEOUT_SECONDS: u64 = 3600;
const USAGE: &str =
    "usage: trureturing-nyx-broker ask <brief> <out> | trureturing-nyx-broker pools";

#[derive(Debug)]
enum Error {
    Usage(String),
    Io(io::Error),
    Failure(&'static str, String),
}

impl Error {
    fn broker(detail: String) -> Self {
        Self::Failure("BROKER_UNAVAILABLE", detail)
    }
}

impl From<io::Error> for Error {
    fn from(error: io::Error) -> Self {
        Self::Io(error)
    }
}

#[derive(Serialize)]
struct Status<'a> {
    schema_version: u8,
    status: &'static str,
    reason_code: &'static str,
    pool: Option<String>,
    carrier_exit: Option<i32>,
    task_id: Option<String>,
    model: Option<Value>,
    broker_error: Option<Value>,
    brief_ref: &'a Path,
    request_ref: Option<&'a Path>,
    stream_ref: Option<&'a Path>,
    stderr_ref: Option<&'a Path>,
    reconnect_limit: Option<u8>,
    attempts: u8,
    reconnects: u8,
    #[serde(skip_serializing_if = "Option::is_none")]
    answer_ref: Option<&'a Path>,
}

impl<'a> Status<'a> {
    fn new(brief: &'a Path) -> Self {
        Self {
            schema_version: 1,
            status: "NOT_COMPLETE",
            reason_code: "INTERNAL_ERROR",
            pool: None,
            carrier_exit: None,
            task_id: None,
            model: None,
            broker_error: None,
            brief_ref: brief,
            request_ref: None,
            stream_ref: None,
            stderr_ref: None,
            reconnect_limit: None,
            attempts: 0,
            reconnects: 0,
            answer_ref: None,
        }
    }

    fn publish(&self, path: &Path) -> io::Result<u8> {
        let mut bytes = serde_json::to_vec_pretty(self)?;
        bytes.push(b'\n');
        write_atomically(path, &bytes)?;
        let model = self
            .model
            .as_ref()
            .and_then(|model| model.get("model_label"));
        let error = self
            .broker_error
            .as_ref()
            .map(|value| value.get("code").unwrap_or(value));
        let error = match error {
            None | Some(Value::Null) => "-".into(),
            Some(value) => compact_json(value)?,
        };
        writeln!(
            io::stdout().lock(),
            "NYX_RESULT status={} reason={} pool={} task={} model={} attempts={} reconnects={} broker_error={} status_file={}",
            self.status,
            self.reason_code,
            self.pool.as_deref().unwrap_or("-"),
            self.task_id.as_deref().unwrap_or("-"),
            model
                .filter(|value| truthy(value))
                .map_or_else(|| "-".into(), display_value),
            self.attempts,
            self.reconnects,
            error,
            path.display(),
        )?;
        Ok(u8::from(self.status != "COMPLETE"))
    }
}

fn log(message: std::fmt::Arguments<'_>) {
    let _ = writeln!(io::stderr().lock(), "nyx: {message}");
}

struct SpacedJson;

impl serde_json::ser::Formatter for SpacedJson {
    fn begin_array_value<W: ?Sized + Write>(
        &mut self,
        writer: &mut W,
        first: bool,
    ) -> io::Result<()> {
        if first {
            Ok(())
        } else {
            writer.write_all(b", ")
        }
    }
    fn begin_object_key<W: ?Sized + Write>(
        &mut self,
        writer: &mut W,
        first: bool,
    ) -> io::Result<()> {
        self.begin_array_value(writer, first)
    }
    fn begin_object_value<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        writer.write_all(b": ")
    }
}

fn compact_json(value: &Value) -> io::Result<String> {
    let mut bytes = Vec::new();
    value.serialize(&mut serde_json::Serializer::with_formatter(
        &mut bytes, SpacedJson,
    ))?;
    Ok(String::from_utf8(bytes).expect("JSON serializer writes UTF-8"))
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

fn display_value(value: &Value) -> String {
    match value {
        Value::Null => "None".into(),
        Value::Bool(true) => "True".into(),
        Value::Bool(false) => "False".into(),
        Value::String(value) => value.clone(),
        Value::Number(value) => value.to_string(),
        Value::Array(items) => format!(
            "[{}]",
            items
                .iter()
                .map(display_repr)
                .collect::<Vec<_>>()
                .join(", ")
        ),
        Value::Object(fields) => {
            let fields: Vec<_> = fields
                .iter()
                .map(|(key, value)| format!("{}: {}", string_repr(key), display_repr(value)))
                .collect();
            format!("{{{}}}", fields.join(", "))
        }
    }
}

fn string_repr(value: &str) -> String {
    let quote = if value.contains('\'') && !value.contains('"') {
        '"'
    } else {
        '\''
    };
    let mut representation = String::new();
    representation.push(quote);
    for character in value.chars() {
        match character {
            '\\' => representation.push_str("\\\\"),
            '\n' => representation.push_str("\\n"),
            '\r' => representation.push_str("\\r"),
            '\t' => representation.push_str("\\t"),
            c if c == quote => {
                representation.push('\\');
                representation.push(c);
            }
            c if c.is_control() => {
                use std::fmt::Write as _;
                let _ = write!(representation, "\\x{:02x}", u32::from(c));
            }
            c => representation.push(c),
        }
    }
    representation.push(quote);
    representation
}

fn display_repr(value: &Value) -> String {
    match value {
        Value::String(value) => string_repr(value),
        value => display_value(value),
    }
}

fn decimal_digit(character: char) -> Option<u8> {
    if let Some(digit) = character.to_digit(10) {
        return Some(digit as u8);
    }
    if get_general_category(character) != GeneralCategory::DecimalNumber {
        return None;
    }
    // Unicode decimal sets are consecutive groups of ten, ordered by value.
    let codepoint = u32::from(character);
    let first = (0..codepoint)
        .rev()
        .map_while(char::from_u32)
        .take_while(|&previous| get_general_category(previous) == GeneralCategory::DecimalNumber)
        .count();
    Some((first % 10) as u8)
}

fn reconnect_limit() -> Result<u8, Error> {
    let Some(raw) = env::var_os("NYX_RECONNECT_ATTEMPTS").filter(|value| !value.is_empty()) else {
        return Ok(MAX_RECONNECTS);
    };
    let raw = raw.to_string_lossy();
    let raw = raw.trim();
    let (negative, digits) = match raw.strip_prefix('-') {
        Some(digits) => (true, digits),
        None => (false, raw.strip_prefix('+').unwrap_or(raw)),
    };
    let invalid = || {
        Error::Failure(
            "CONFIG_INVALID",
            "NYX_RECONNECT_ATTEMPTS must be an integer".into(),
        )
    };
    let mut value = 0u8;
    for group in digits.split('_') {
        if group.is_empty() {
            return Err(invalid());
        }
        for character in group.chars() {
            let digit = decimal_digit(character).ok_or_else(invalid)?;
            value = value.saturating_mul(10).saturating_add(digit);
        }
    }
    if (negative && value != 0) || value > MAX_RECONNECTS {
        return Err(Error::Failure(
            "CONFIG_INVALID",
            format!("NYX_RECONNECT_ATTEMPTS must be between 0 and {MAX_RECONNECTS}"),
        ));
    }
    Ok(value)
}

fn chat_timeout() -> Result<Duration, Error> {
    let Some(raw) = env::var_os("NYX_CHAT_TIMEOUT_SECONDS") else {
        return Ok(Duration::from_secs(DEFAULT_CHAT_TIMEOUT_SECONDS));
    };
    raw.to_str()
        .filter(|value| value.bytes().all(|byte| byte.is_ascii_digit()))
        .and_then(|value| value.parse::<u64>().ok())
        .filter(|seconds| (1..=MAX_CHAT_TIMEOUT_SECONDS).contains(seconds))
        .map(Duration::from_secs)
        .ok_or_else(|| {
            Error::Failure(
                "CONFIG_INVALID",
                format!(
                    "NYX_CHAT_TIMEOUT_SECONDS must be an ASCII decimal integer between 1 and {MAX_CHAT_TIMEOUT_SECONDS}"
                ),
            )
        })
}

fn dispatch<'a>(brief: &Path, paths: &'a Artifacts, status: &mut Status<'a>) -> Result<(), Error> {
    let text = String::from_utf8(fs::read(brief)?).map_err(|error| {
        Error::Failure(
            "BRIEF_INVALID",
            format!("the brief is not UTF-8: {}", error.utf8_error()),
        )
    })?;
    let timeout = chat_timeout()?;
    let cwd = parent(&paths.answer);
    let carrier = Transport::resolve().map_err(Error::broker)?;
    let pools = carrier.pools(cwd).map_err(Error::broker)?;
    let explicit = env::var_os("NYX_POOL").filter(|value| !value.is_empty());
    let pool = choose_pool(&pools, explicit.as_deref())
        .ok_or_else(|| Error::broker("no eligible active pool with an online worker".into()))?;
    status.pool = Some(pool.into());
    let limit = reconnect_limit()?;
    status.reconnect_limit = Some(limit);

    let request = json!({
        "model": format!("oracle/{pool}"),
        "stream": true,
        "messages": [{"role": "user", "content": text}],
    });
    fs::write(&paths.request, compact_json(&request)?)?;
    status.request_ref = Some(&paths.request);
    let request_name = paths.request.file_name().expect("request has a filename");

    for reconnects in 0..=limit {
        status.reconnects = reconnects;
        if reconnects == 0 {
            log(format_args!("broker call starting: pool {pool}"));
        } else {
            log(format_args!(
                "broker reconnect {reconnects}/{limit}: pool {pool}"
            ));
        }
        let (stream_file, stderr) = paths.start_attempt()?;
        status.stream_ref = Some(&paths.stream);
        status.stderr_ref = Some(&paths.stderr);
        let outcome = carrier
            .chat(cwd, request_name, stream_file, stderr, timeout)
            .map_err(Error::broker)?;
        status.attempts = reconnects + 1;
        status.carrier_exit = Some(outcome.exit);
        if outcome.timed_out {
            status.broker_error = None;
            return Err(Error::Failure(
                "CARRIER_TIMEOUT",
                format!(
                    "chat attempt exceeded its {}-second deadline",
                    timeout.as_secs()
                ),
            ));
        }

        let mut seen = stream::observe(&fs::read(&paths.stream)?);
        status.broker_error = seen.error.take();
        let task_id = seen.task_id();
        let reason = policy::decide(
            outcome.exit,
            seen.parses,
            status.broker_error.is_some(),
            seen.done,
            seen.stopped,
            task_id.is_some(),
        );
        status.reason_code = reason.code();
        if let Reason::Complete = reason {
            let oracle = seen
                .oracle
                .as_ref()
                .expect("complete stream has oracle identity");
            write_atomically(&paths.answer, seen.answer.as_bytes())?;
            status.status = "COMPLETE";
            status.task_id = task_id.map(str::to_owned);
            status.answer_ref = Some(&paths.answer);
            status.model = Some(json!({
                "model_label": oracle["model_label"],
                "observed_model_switcher": oracle["observed_model_switcher"],
                "observed_model_effort": oracle["observed_model_effort"],
            }));
            break;
        }
    }
    Ok(())
}

fn ask(brief: &Path, out: &Path) -> Result<u8, Error> {
    let brief = argument_path(brief);
    let paths = Artifacts::check(&brief, argument_path(out)).map_err(Error::Usage)?;
    paths.clear()?;
    let mut status = Status::new(&brief);
    match dispatch(&brief, &paths, &mut status) {
        Err(Error::Failure(code, detail)) => {
            status.reason_code = code;
            log(format_args!("{code}: {detail}"));
        }
        result => result?,
    }
    Ok(status.publish(&paths.status)?)
}

fn pools() -> Result<u8, Error> {
    let mut output = io::stdout().lock();
    let listed = match Transport::resolve().and_then(|carrier| carrier.pools(Path::new("."))) {
        Ok(listed) => listed,
        Err(detail) => {
            log(format_args!("BROKER_UNAVAILABLE: {detail}"));
            writeln!(output, "NYX_POOLS chosen=<none>")?;
            return Ok(1);
        }
    };
    let explicit = env::var_os("NYX_POOL").filter(|value| !value.is_empty());
    let chosen = choose_pool(&listed, explicit.as_deref());
    writeln!(
        output,
        "{:<32} {:<7} {:>6} chosen",
        "pool", "active", "online"
    )?;
    for pool in listed.iter().filter_map(Value::as_object) {
        let slug = pool.get("slug").unwrap_or(&Value::Null);
        let mark = if slug.is_null() && chosen.is_none()
            || slug.as_str().is_some_and(|slug| Some(slug) == chosen)
        {
            "yes"
        } else {
            "no"
        };
        writeln!(
            output,
            "{:<32} {:<7} {:>6} {mark}",
            display_value(slug),
            display_value(pool.get("is_active").unwrap_or(&Value::Null)),
            display_value(pool.get("online_workers").unwrap_or(&Value::Null))
        )?;
    }
    writeln!(output, "NYX_POOLS chosen={}", chosen.unwrap_or("<none>"))?;
    Ok(u8::from(chosen.is_none()))
}

fn run() -> Result<u8, Error> {
    let args: Vec<_> = env::args_os().skip(1).collect();
    match args.as_slice() {
        [command, brief, out] if command == "ask" => ask(Path::new(brief), Path::new(out)),
        [command] if command == "pools" => pools(),
        _ => Err(Error::Usage("unrecognized arguments".into())),
    }
}

fn main() -> ExitCode {
    let code = match run() {
        Ok(code) => code,
        Err(Error::Usage(detail)) => {
            log(format_args!("{detail}\n{USAGE}"));
            2
        }
        Err(Error::Io(error)) => {
            log(format_args!("local I/O error: {error}"));
            2
        }
        Err(Error::Failure(code, detail)) => {
            log(format_args!("{code}: {detail}"));
            1
        }
    };
    ExitCode::from(code)
}
