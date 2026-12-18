use serde_json::{Value, from_str};

pub struct Stream {
    pub parses: bool,
    pub error: Option<Value>,
    pub done: bool,
    pub stopped: bool,
    pub oracle: Option<Value>,
    pub answer: String,
}

impl Stream {
    pub fn task_id(&self) -> Option<&str> {
        self.oracle
            .as_ref()?
            .get("task_id")?
            .as_str()
            .filter(|id| !id.is_empty())
    }
}

struct Chunk {
    error: Option<Value>,
    answer: String,
    stopped: Option<bool>,
    oracle: Option<Value>,
}

fn optional_string(value: &Value) -> Option<Option<&str>> {
    if value.is_null() {
        Some(None)
    } else {
        value.as_str().map(Some)
    }
}

fn parse_chunk(data: &str) -> Option<Chunk> {
    let Value::Object(mut fields) = from_str(data).ok()? else {
        return None;
    };
    let mut chunk = Chunk {
        error: fields.shift_remove("error"),
        oracle: fields
            .shift_remove("oracle")
            .filter(|value| !value.is_null()),
        answer: String::new(),
        stopped: None,
    };
    if chunk
        .oracle
        .as_ref()
        .is_some_and(|value| !value.is_object())
    {
        return None;
    }
    if let Some(choices) = fields.get("choices") {
        for choice in choices.as_array()? {
            let choice = choice.as_object()?;
            if let Some(delta) = choice.get("delta").filter(|value| !value.is_null()) {
                let delta = delta.as_object()?;
                if let Some(content) =
                    optional_string(delta.get("content").unwrap_or(&Value::Null))?
                {
                    chunk.answer.push_str(content);
                }
            }
            if let Some(finish) =
                optional_string(choice.get("finish_reason").unwrap_or(&Value::Null))?
            {
                chunk.stopped = Some(finish == "stop");
            }
        }
    }
    Some(chunk)
}

pub fn observe(raw: &[u8]) -> Stream {
    let mut seen = Stream {
        parses: true,
        error: None,
        done: false,
        stopped: false,
        oracle: None,
        answer: String::new(),
    };
    let Ok(text) = std::str::from_utf8(raw) else {
        seen.parses = false;
        return seen;
    };
    for line in text.split('\n') {
        let line = line.strip_suffix('\r').unwrap_or(line);
        let Some(data) = line.strip_prefix("data:") else {
            continue;
        };
        let data = data.strip_prefix(' ').unwrap_or(data);
        if data == "[DONE]" {
            seen.done = true;
        } else if let Some(chunk) = parse_chunk(data) {
            if chunk.error.is_some() {
                seen.error = chunk.error;
            }
            if let Some(stopped) = chunk.stopped {
                seen.stopped = stopped;
            }
            seen.oracle = chunk.oracle;
            seen.answer.push_str(&chunk.answer);
        } else {
            seen.parses = false;
        }
    }
    seen
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn observes_all_choices_and_uses_the_final_chunk_for_oracle_identity() {
        let stream = observe(concat!(
            ": comment\r\n",
            "data:{\"choices\":[{\"delta\":{\"content\":\"x\u{2028}\"},\"finish_reason\":\"length\"},",
            "{\"delta\":{\"content\":\"y\"},\"finish_reason\":\"stop\"}],\"oracle\":{\"task_id\":\"old\"}}\r\n",
            "data: {\"oracle\":{\"task_id\":\"new\"}}\n",
            "data: [DONE]\r",
        ).as_bytes());
        assert!(stream.parses && stream.stopped && stream.done);
        assert_eq!(stream.answer, "x\u{2028}y");
        assert_eq!(stream.task_id(), Some("new"));
    }

    #[test]
    fn malformed_chunks_are_excluded_entirely_and_the_error_key_is_sticky() {
        let stream = observe(concat!(
            "data: {\"error\":{\"code\":\"old\"}}\n",
            "data: {\"error\":null,\"oracle\":{\"task_id\":\"kept\"}}\n",
            "data: {\"error\":{\"code\":\"ignored\"},\"choices\":[{\"delta\":{\"content\":\"ignored\"}},4]}\n",
        ).as_bytes());
        assert!(!stream.parses);
        assert_eq!(stream.error, Some(Value::Null));
        assert_eq!(stream.task_id(), Some("kept"));
        assert!(stream.answer.is_empty());
    }

    #[test]
    fn a_non_utf8_stream_yields_no_partial_observations() {
        let stream = observe(b"data: [DONE]\n\xff");
        assert!(!stream.parses && !stream.done);
    }
}
