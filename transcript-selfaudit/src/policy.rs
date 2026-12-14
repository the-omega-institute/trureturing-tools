#![allow(unexpected_cfgs)]

#[cfg(not(verus_keep_ghost))]
use verus_builtin_macros::verus;
#[cfg(verus_keep_ghost)]
use vstd::prelude::*;

verus! {

pub struct CommandFacts {
    pub selfaudit: bool,
    pub trailing_amp: bool,
    pub mentions_wait: bool,
    pub background: bool,
    pub long_command: bool,
    pub sleep: bool,
    pub task_path: bool,
}

pub struct Findings {
    pub amp_without_wait: bool,
    pub amp_with_wait: bool,
    pub foreground_long: bool,
    pub extra_wait: bool,
}

pub fn classify(facts: CommandFacts) -> (findings: Findings)
    ensures
        findings.amp_without_wait <==> !facts.selfaudit && facts.trailing_amp && !facts.mentions_wait,
        findings.amp_with_wait <==> !facts.selfaudit && facts.trailing_amp && facts.mentions_wait,
        findings.foreground_long <==> !facts.selfaudit && !facts.background && facts.long_command,
        findings.extra_wait <==> !facts.selfaudit && facts.sleep && facts.task_path,
        !(findings.amp_without_wait && findings.amp_with_wait),
{
    let amp = !facts.selfaudit && facts.trailing_amp;
    Findings {
        amp_without_wait: amp && !facts.mentions_wait,
        amp_with_wait: amp && facts.mentions_wait,
        foreground_long: !facts.selfaudit && !facts.background && facts.long_command,
        extra_wait: !facts.selfaudit && facts.sleep && facts.task_path,
    }
}

// Each finding raises its own counter once. The input vectors have usize lengths.
pub fn count_finding(previous: u128, found: bool) -> (total: u128)
    ensures
        !found ==> total == previous,
        found && previous < u128::MAX ==> total == previous + 1,
        previous == u128::MAX ==> total == previous,
{
    if found && previous < u128::MAX {
        previous + 1
    } else {
        previous
    }
}

pub fn blocking_task_output(block: Option<bool>) -> (violation: bool)
    ensures violation <==> block == Some(true),
{
    match block {
        Some(value) => value,
        None => false,
    }
}

// Python's records[-N:] keeps a suffix for positive N and drops a prefix for negative N.
pub fn window_start(len: usize, magnitude: usize, negative: bool) -> (start: usize)
    ensures
        start <= len,
        magnitude == 0 ==> start == 0,
        magnitude > 0 && negative ==> start == (if magnitude < len { magnitude } else { len }),
        magnitude > 0 && !negative ==> len - start == (if magnitude < len { magnitude } else { len }),
{
    if negative {
        if magnitude < len { magnitude } else { len }
    } else if magnitude != 0 && magnitude < len {
        len - magnitude
    } else {
        0
    }
}

}
