namespace StrataLint.LeanReportScript.Tests;

internal static class LeanReportScriptInputs
{
    internal static string Root => Environment.GetEnvironmentVariable("TRURETURING_LEAN_REPORT_TEST_INPUTS")
        ?? TestRepositoryLayout.FindRoot();
}
