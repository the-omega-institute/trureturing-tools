using StrataLint.Engine;
using StrataLint.Runtime;

namespace StrataLint.Cli;

// Legacy cache callers still use the worktree verb. Management belongs to Chrono.
internal static class WorktreeCommand
{
    internal static CommandResult Run(string repositoryRoot, IReadOnlyList<string> arguments) =>
        Run(repositoryRoot, arguments, new ProductionWorktreeProcessRunner(), new ApfsDirectoryCloner());

    internal static CommandResult Run(
        string repositoryRoot, IReadOnlyList<string> arguments, IWorktreeProcessRunner runner) =>
        Run(repositoryRoot, arguments, runner, new ApfsDirectoryCloner());

    internal static CommandResult Run(
        string repositoryRoot, IReadOnlyList<string> arguments, IWorktreeProcessRunner runner, IDirectoryCloner cloner)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(cloner);
        if (arguments.Count > 0
            && string.Equals(arguments[0], "ensure-cache", StringComparison.Ordinal))
        {
            return LeanCacheEnsureCommand.Run(
                repositoryRoot,
                arguments.Skip(1).ToArray(),
                runner,
                cloner);
        }
        if (arguments.Count > 0
            && arguments[0] is "with-cache-writer" or "with-cache-reader")
        {
            return LeanCacheEnsureCommand.RunWithWriter(
                repositoryRoot,
                arguments.Skip(1).ToArray(),
                runner,
                cloner);
        }

        return new CommandResult(false, string.Empty,
            "USAGE: StrataLint worktree ensure-cache|with-cache-writer|with-cache-reader. Use the host Chrono worktree commands for lifecycle operations.\n", 64);
    }
}
