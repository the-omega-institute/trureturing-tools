"""Exercise the installed build-lock cleanup against real Darwin process groups."""
from contextlib import closing
from pathlib import Path
import os
import runpy
import select
import signal
import subprocess
import sys


def expect_exit(queue, pid):
    event, = queue.control([], 1, 10)
    assert event.ident == pid and event.fflags & select.KQ_NOTE_EXIT


def on_exit(queue, pid):
    queue.control([select.kevent(pid, filter=select.KQ_FILTER_PROC,
                                flags=select.KQ_EV_ADD | select.KQ_EV_ONESHOT,
                                fflags=select.KQ_NOTE_EXIT)], 0)


def exercise(cleanup, *, exited, with_worker=False):
    child_program = """
import os, signal, sys
worker = os.fork() if sys.argv[1] == 'worker' else None
if worker == 0:
    signal.pause()
    os._exit(0)
print(worker or os.getpid(), flush=True)
sys.stdin.readline()
sys.exit(2)
"""
    with closing(select.kqueue()) as events, subprocess.Popen(
        [sys.executable, '-c', child_program, 'worker' if with_worker else 'alone'],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, start_new_session=True, text=True,
    ) as child:
        member = int(child.stdout.readline())
        assert os.getpgid(member) == child.pid
        if with_worker:
            on_exit(events, member)
        if exited:
            on_exit(events, child.pid)
            child.stdin.write('finish\n')
            child.stdin.flush()
            expect_exit(events, child.pid)
        try:
            cleanup(child)
            assert child.returncode == (2 if exited else -signal.SIGKILL)
            if with_worker:
                expect_exit(events, member)
            assert child.stdin.closed and child.stdout.closed
        finally:
            if child.returncode is None:
                try:
                    os.killpg(child.pid, signal.SIGKILL)
                except (ProcessLookupError, PermissionError):
                    pass


if __name__ == '__main__':
    cleanup = runpy.run_path(str(Path(sys.argv[1])))['LeanBuildLockTests'].cleanup_process
    exercise(cleanup, exited=False)
    exercise(cleanup, exited=True)
    exercise(cleanup, exited=True, with_worker=True)
