#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/sched.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

/* Observer supplies the already-open fresh group and a private PID pipe. */
int main(int argc, char **argv) {
    if (argc < 4) return 125;
    int group = atoi(argv[1]);
    int announce = atoi(argv[2]);
    struct clone_args args = { .flags = CLONE_INTO_CGROUP, .cgroup = group, .exit_signal = SIGCHLD };
    pid_t pid = syscall(SYS_clone3, &args, sizeof(args));
    if (pid < 0) { perror("clone3(CLONE_INTO_CGROUP)"); return 125; }
    if (pid == 0) {
        close(group);
        close(announce);
        execvp(argv[3], argv + 3);
        perror("exec");
        _exit(126);
    }
    close(group);
    if (dprintf(announce, "%ld\n", (long)pid) < 0) { perror("announce"); return 125; }
    close(announce);
    int status;
    while (waitpid(pid, &status, 0) < 0) {
        if (errno == EINTR) continue;
        perror("waitpid"); return 125;
    }
    return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}
