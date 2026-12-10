namespace StrataLint.LeanCacheScript.Tests;

internal static class LeanCacheScriptInputs
{
    internal static string Root => Environment.GetEnvironmentVariable("TRURETURING_LEAN_CACHE_SCRIPT_INPUTS")
        ?? TestRepositoryLayout.FindRoot();
}
