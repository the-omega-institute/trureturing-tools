use serde_json::Value;
use std::fs::{self, Permissions};
use std::os::unix::fs::{PermissionsExt, symlink};
use std::path::Path;
use std::process::{Command, Output};
use std::time::{Duration, Instant};

const FAKE: &str = r#"#!/bin/sh
set -eu
case "$*" in
  'proxy request oracle api/v1/oracle/pools --output json')
    printf 'pools\n' >> calls
    printf '{"pools":[{"slug":"test","is_active":true,"online_workers":1}]}'
    if [ "${REMOVE_CARRIER:-}" = 1 ]; then rm "$0"; fi
    ;;
  'proxy request oracle api/v1/oracle/openai/v1/chat/completions --method POST --stream --data @out.request.json')
    printf 'chat\n' >> calls
    cmp expected.request.json out.request.json
    if [ "${RECOVER_CARRIER:-}" = 1 ]; then
      if [ ! -f first-attempt ]; then
        touch first-attempt
        printf 'data: malformed\n'
        exit 0
      fi
      printf 'data: {"choices":[{"delta":{"content":"answer"},"finish_reason":"stop"}],"oracle":{"task_id":"task"}}\ndata: [DONE]\n'
      exit 0
    fi
    printf 'data: {"choices":[{"delta":{"content":"partial"}}]}\n'
    printf 'carrier diagnostic\n' >&2
    if [ "${STALL_CARRIER:-}" = 1 ]; then
      printf ': keepalive\n\n'
      exec sleep 8
    fi
    if [ "${SIGNAL_CARRIER:-}" = 1 ]; then kill -TERM "$$"; fi
    exit 4
    ;;
  *)
    exit 99
    ;;
esac
"#;

struct Fixture {
    dir: tempfile::TempDir,
}

impl Fixture {
    fn new() -> Self {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path();
        let carrier = path.join("nyxid");
        fs::write(&carrier, FAKE).unwrap();
        fs::set_permissions(&carrier, Permissions::from_mode(0o700)).unwrap();
        fs::write(path.join("brief"), "brief for mock\n").unwrap();
        fs::write(
            path.join("expected.request.json"),
            r#"{"model": "oracle/test", "stream": true, "messages": [{"role": "user", "content": "brief for mock\n"}]}"#,
        ).unwrap();
        Self { dir }
    }

    fn path(&self) -> &Path {
        self.dir.path()
    }

    fn ask(&self) -> Command {
        let mut command = Command::new(env!("CARGO_BIN_EXE_trureturing-nyx-broker"));
        command
            .env_clear()
            .env("PATH", ".:/usr/bin:/bin")
            .current_dir(self.path())
            .args(["ask", "brief", "out"]);
        command
    }

    fn status(&self) -> Value {
        serde_json::from_slice(&fs::read(self.path().join("out.status.json")).unwrap()).unwrap()
    }

    fn calls(&self) -> String {
        fs::read_to_string(self.path().join("calls")).unwrap()
    }

    fn assert_exit(&self, command: &mut Command, code: i32) -> Output {
        let output = command.output().unwrap();
        assert_eq!(
            output.status.code(),
            Some(code),
            "stdout = {:?}, stderr = {:?}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr),
        );
        output
    }
}

#[test]
fn default_reconnect_bound_is_one_dispatch_plus_one_hundred_reconnects() {
    let fixture = Fixture::new();
    fixture.assert_exit(&mut fixture.ask(), 1);
    let status = fixture.status();
    assert_eq!(status["reconnect_limit"], 100);
    assert_eq!(status["reconnects"], 100);
    assert_eq!(status["attempts"], 101);
    assert_eq!(status["reason_code"], "CARRIER_EXIT_NONZERO");
    assert_eq!(fixture.calls(), format!("pools\n{}", "chat\n".repeat(101)));
    assert_eq!(
        fs::read(fixture.path().join("out.stderr")).unwrap(),
        b"carrier diagnostic\n"
    );
    assert_eq!(
        fs::read(fixture.path().join("out.stream")).unwrap(),
        b"data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n"
    );
    assert!(!fixture.path().join("out").exists());
}

#[test]
fn invalid_bounds_list_once_then_publish_config_failure_without_dispatching() {
    for value in [
        "-1",
        "101",
        "99999999999999999999999999999999",
        "1.0",
        "1__0",
    ] {
        let fixture = Fixture::new();
        fixture.assert_exit(fixture.ask().env("NYX_RECONNECT_ATTEMPTS", value), 1);
        let status = fixture.status();
        assert_eq!(status["reason_code"], "CONFIG_INVALID");
        assert_eq!(status["pool"], "test");
        assert_eq!(status["reconnect_limit"], Value::Null);
        assert_eq!(status["attempts"], 0);
        assert_eq!(fixture.calls(), "pools\n");
        assert!(!fixture.path().join("out.request.json").exists());
    }
}

#[test]
fn invalid_chat_timeouts_are_rejected_before_invoking_the_carrier() {
    for value in [
        "",
        "0",
        "-1",
        "3601",
        "18446744073709551616",
        "1.0",
        "+1",
        " 1",
    ] {
        let fixture = Fixture::new();
        fixture.assert_exit(fixture.ask().env("NYX_CHAT_TIMEOUT_SECONDS", value), 1);
        let status = fixture.status();
        assert_eq!(status["reason_code"], "CONFIG_INVALID", "value = {value:?}");
        assert_eq!(status["attempts"], 0);
        assert_eq!(status["carrier_exit"], Value::Null);
        assert!(!fixture.path().join("calls").exists());
        assert!(!fixture.path().join("out.request.json").exists());
    }
}

#[test]
fn chat_timeout_preserves_partial_artifacts_and_ends_the_request() {
    let fixture = Fixture::new();
    let started = Instant::now();
    let output = fixture.assert_exit(
        fixture
            .ask()
            .env("NYX_CHAT_TIMEOUT_SECONDS", "1")
            .env("NYX_RECONNECT_ATTEMPTS", "1")
            .env("STALL_CARRIER", "1"),
        1,
    );
    let elapsed = started.elapsed();
    assert!(
        (Duration::from_secs(1)..Duration::from_secs(6)).contains(&elapsed),
        "unexpected broker runtime: {elapsed:?}"
    );
    let status = fixture.status();
    assert_eq!(status["schema_version"], 1);
    assert_eq!(status["status"], "NOT_COMPLETE");
    assert_eq!(status["reason_code"], "CARRIER_TIMEOUT");
    assert_eq!(status["carrier_exit"], -libc::SIGKILL);
    assert_eq!(status["attempts"], 1);
    assert_eq!(status["reconnects"], 0);
    assert_eq!(status["reconnect_limit"], 1);
    assert_eq!(status["request_ref"], "out.request.json");
    assert_eq!(status["stream_ref"], "out.stream");
    assert_eq!(status["stderr_ref"], "out.stderr");
    assert!(
        String::from_utf8_lossy(&output.stdout)
            .starts_with("NYX_RESULT status=NOT_COMPLETE reason=CARRIER_TIMEOUT ")
    );
    assert_eq!(fixture.calls(), "pools\nchat\n");
    assert_eq!(
        fs::read(fixture.path().join("out.stream")).unwrap(),
        b"data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n: keepalive\n\n"
    );
    assert_eq!(
        fs::read(fixture.path().join("out.stderr")).unwrap(),
        b"carrier diagnostic\n"
    );
    assert!(!fixture.path().join("out").exists());
}

#[test]
fn a_configured_chat_timeout_allows_reconnect_after_a_completed_malformed_stream() {
    let fixture = Fixture::new();
    fixture.assert_exit(
        fixture
            .ask()
            .env("NYX_CHAT_TIMEOUT_SECONDS", "3600")
            .env("NYX_RECONNECT_ATTEMPTS", "1")
            .env("RECOVER_CARRIER", "1"),
        0,
    );
    let status = fixture.status();
    assert_eq!(status["status"], "COMPLETE");
    assert_eq!(status["pool"], "test");
    assert_eq!(status["carrier_exit"], 0);
    assert_eq!(status["attempts"], 2);
    assert_eq!(status["reconnects"], 1);
    assert_eq!(status["task_id"], "task");
    assert_eq!(fixture.calls(), "pools\nchat\nchat\n");
    assert_eq!(fs::read(fixture.path().join("out")).unwrap(), b"answer");
}

#[test]
fn a_signalled_carrier_leaves_its_negative_exit_and_stream() {
    let fixture = Fixture::new();
    fixture.assert_exit(
        fixture
            .ask()
            .env("SIGNAL_CARRIER", "1")
            .env("NYX_RECONNECT_ATTEMPTS", "0"),
        1,
    );
    let status = fixture.status();
    assert_eq!(status["carrier_exit"], -15);
    assert_eq!(status["reason_code"], "CARRIER_EXIT_NONZERO");
    assert_eq!(status["attempts"], 1);
    assert_eq!(fixture.calls(), "pools\nchat\n");
}

#[test]
fn failed_process_launch_keeps_diagnostic_refs_and_does_not_reconnect() {
    let fixture = Fixture::new();
    fixture.assert_exit(fixture.ask().env("REMOVE_CARRIER", "1"), 1);
    let status = fixture.status();
    assert_eq!(status["reason_code"], "BROKER_UNAVAILABLE");
    assert_eq!(status["request_ref"], "out.request.json");
    assert_eq!(status["stream_ref"], "out.stream");
    assert_eq!(status["stderr_ref"], "out.stderr");
    assert_eq!(status["carrier_exit"], Value::Null);
    assert_eq!(status["attempts"], 0);
    assert_eq!(fixture.calls(), "pools\n");
    assert!(
        fs::read(fixture.path().join("out.stream"))
            .unwrap()
            .is_empty()
    );
    assert!(!fixture.path().join("out").exists());
}

#[test]
fn artifact_aliases_cannot_destroy_the_brief_or_trigger_the_transport() {
    let fixture = Fixture::new();
    let link = fixture.path().join("out.stream");
    for hardlink in [false, true] {
        if hardlink {
            fs::hard_link(fixture.path().join("brief"), &link).unwrap();
        } else {
            symlink("brief", &link).unwrap();
        }
        let result = fixture.assert_exit(&mut fixture.ask(), 2);
        assert!(
            String::from_utf8_lossy(&result.stderr).contains("artifact would overwrite the brief")
        );
        assert_eq!(
            fs::read(fixture.path().join("brief")).unwrap(),
            b"brief for mock\n"
        );
        fs::remove_file(&link).unwrap();
    }
    assert!(!fixture.path().join("calls").exists());
}
