use std::error::Error;
use std::io::{self, Write};

use crate::matcher::judge;

type Violations = (bool, bool, bool);

const CASES: &[(&str, &str, bool, Violations)] = &[
    (
        "真ii 前台长任务",
        "make lean-report > x.log",
        false,
        (false, true, false),
    ),
    (
        "真ii 前台 dotnet test",
        "cd t && dotnet test proj.csproj",
        false,
        (false, true, false),
    ),
    (
        "真i  尾随&无wait",
        "bash seat.sh dispatch a b > x.log &",
        false,
        (true, false, false),
    ),
    (
        "合法 &+wait",
        "for x in 1 2; do run $x & done; wait",
        false,
        (false, false, false),
    ),
    (
        "负 后台长任务",
        "make lean-report > x.log",
        true,
        (false, false, false),
    ),
    (
        "负 引号内(grep模式)",
        "grep -n 'x\\|make lean' ci.yml",
        false,
        (false, false, false),
    ),
    (
        "负 引号内(命令位置)",
        "echo \"step 1; make lean; step 2\"",
        false,
        (false, false, false),
    ),
    (
        "真ii 前台 oracle 提问",
        "python3 tools/scripts/agent/nyx/nyx.py ask b.md a.txt",
        false,
        (false, true, false),
    ),
    (
        "负 --help 不是长任务",
        "python3 tools/scripts/agent/nyx/nyx.py ask --help 2>&1 | head -3",
        false,
        (false, false, false),
    ),
    (
        "真ii 前台历史 worker",
        "python3 -u /run/run-oracle-worker.py input",
        false,
        (false, true, false),
    ),
    (
        "真ii 前台 mise broker",
        "cd \"main checkout\" && mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask \"brief file\" \"result file\" > log",
        false,
        (false, true, false),
    ),
    (
        "真ii 前台 native broker",
        "/installed/trureturing-nyx-broker ask brief out",
        false,
        (false, true, false),
    ),
    (
        "负 mise 后台任务",
        "mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask b a",
        true,
        (false, false, false),
    ),
    (
        "负 mise broker 帮助",
        "mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask '--help' 2>&1 | head",
        false,
        (false, false, false),
    ),
    (
        "负 mise broker pools",
        "mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker pools",
        false,
        (false, false, false),
    ),
    (
        "负 broker 只是参数",
        "mise --quiet exec http:trureturing-nyx-broker -- echo trureturing-nyx-broker ask b a",
        false,
        (false, false, false),
    ),
    (
        "负 历史 broker 只是参数",
        "python3 wrapper.py tools/scripts/agent/nyx/nyx.py ask b a",
        false,
        (false, false, false),
    ),
    (
        "负 引号内 mise 命令",
        "echo 'mise --quiet exec http:trureturing-nyx-broker -- trureturing-nyx-broker ask b a'",
        false,
        (false, false, false),
    ),
    (
        "负 引号内(py -c体)",
        "python3 -c \"x=1; make test\"",
        false,
        (false, false, false),
    ),
    (
        "真iii sleep 后读任务输出",
        "sleep 90; cat /tmp/p/tasks/babc.output",
        false,
        (false, false, true),
    ),
    (
        "真iii until 轮询任务输出",
        "until [ -s /tmp/p/tasks/bq.output ]; do sleep 5; done",
        false,
        (false, false, true),
    ),
    (
        "负iii 通知后单次读",
        "cat /tmp/p/tasks/babc.output",
        false,
        (false, false, false),
    ),
    (
        "负iii 只sleep不碰任务",
        "sleep 300; gh pr view 123",
        false,
        (false, false, false),
    ),
    (
        "负iii 创建后台作业",
        "make lean-report > /tmp/p/tasks/b.output",
        true,
        (false, false, false),
    ),
];

pub fn run() -> Result<u8, Box<dyn Error>> {
    let mut failed = 0;
    let mut stdout = io::stdout().lock();
    for &(name, command, background, expected) in CASES {
        let flags = judge(command, background)?;
        let actual = (
            flags.amp_without_wait,
            flags.foreground_long,
            flags.extra_wait,
        );
        let status = if actual == expected {
            "ok  "
        } else {
            failed += 1;
            "FAIL"
        };
        writeln!(
            stdout,
            "  {status} {name:22} exp={} got={}",
            tuple(expected),
            tuple(actual)
        )?;
    }
    let status = if failed == 0 { "PASS" } else { "FAIL" };
    writeln!(
        stdout,
        "SELFTEST_{status} cases={} failed={failed}",
        CASES.len()
    )?;
    Ok(u8::from(failed != 0))
}

fn tuple((amp, foreground, extra_wait): Violations) -> String {
    let word = |flag| if flag { "True" } else { "False" };
    format!(
        "({}, {}, {})",
        word(amp),
        word(foreground),
        word(extra_wait)
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn matcher_controls() {
        for &(name, command, background, expected) in CASES {
            let flags = judge(command, background).unwrap();
            assert_eq!(
                (
                    flags.amp_without_wait,
                    flags.foreground_long,
                    flags.extra_wait
                ),
                expected,
                "{name}"
            );
        }
    }
}
