namespace StrataLint.WorktreeContract.Tests;

internal static class WorktreeFixtureInputs
{
    internal static string Root => Environment.GetEnvironmentVariable("TRURETURING_WORKTREE_TEST_INPUTS")
        ?? TestRepositoryLayout.FindRoot();
}
