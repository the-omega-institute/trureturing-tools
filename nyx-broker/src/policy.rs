#![allow(unexpected_cfgs)]

#[cfg(not(verus_keep_ghost))]
use verus_builtin_macros::verus;
#[cfg(verus_keep_ghost)]
use vstd::prelude::*;

verus! {

pub enum Reason {
    CarrierExitNonzero,
    StreamMalformed,
    BrokerError,
    StreamNotTerminal,
    TaskIdMissing,
    Complete,
}

/// Classify the observations of one finished carrier attempt.
pub fn decide(
    carrier_exit: i32,
    parses: bool,
    has_error: bool,
    done: bool,
    stopped: bool,
    has_task: bool,
) -> (reason: Reason)
    ensures
        (reason is CarrierExitNonzero) <==> carrier_exit != 0,
        (reason is StreamMalformed) <==> carrier_exit == 0 && !parses,
        (reason is BrokerError) <==> carrier_exit == 0 && parses && has_error,
        (reason is StreamNotTerminal) <==>
            carrier_exit == 0 && parses && !has_error && !(done && stopped),
        (reason is TaskIdMissing) <==>
            carrier_exit == 0 && parses && !has_error && done && stopped && !has_task,
        (reason is Complete) <==>
            carrier_exit == 0 && parses && !has_error && done && stopped && has_task,
{
    if carrier_exit != 0 {
        Reason::CarrierExitNonzero
    } else if !parses {
        Reason::StreamMalformed
    } else if has_error {
        Reason::BrokerError
    } else if !(done && stopped) {
        Reason::StreamNotTerminal
    } else if !has_task {
        Reason::TaskIdMissing
    } else {
        Reason::Complete
    }
}

}

impl Reason {
    pub fn code(&self) -> &'static str {
        match self {
            Reason::CarrierExitNonzero => "CARRIER_EXIT_NONZERO",
            Reason::StreamMalformed => "STREAM_MALFORMED",
            Reason::BrokerError => "BROKER_ERROR",
            Reason::StreamNotTerminal => "STREAM_NOT_TERMINAL",
            Reason::TaskIdMissing => "TASK_ID_MISSING",
            Reason::Complete => "COMPLETE",
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_observation_combination_uses_the_first_failed_condition() {
        let codes = [
            "CARRIER_EXIT_NONZERO",
            "STREAM_MALFORMED",
            "BROKER_ERROR",
            "STREAM_NOT_TERMINAL",
            "STREAM_NOT_TERMINAL",
            "TASK_ID_MISSING",
        ];
        for exit in [0, 1, -15] {
            for mask in 0..32 {
                let [parses, no_error, done, stopped, has_task] =
                    std::array::from_fn(|bit| mask & (1 << bit) != 0);
                let checks = [exit == 0, parses, no_error, done, stopped, has_task];
                let expected = checks
                    .iter()
                    .position(|passed| !passed)
                    .map_or("COMPLETE", |index| codes[index]);
                assert_eq!(
                    decide(exit, parses, !no_error, done, stopped, has_task).code(),
                    expected
                );
            }
        }
    }
}
