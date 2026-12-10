namespace StrataLint.WorkflowScript.Tests;

public sealed partial class MakeWorkflowTests
{
    private const string PlaybookWorkflowScriptPath =
        "tools/scripts/workflow/playbook-workflows.sh";

    [Fact]
    public void BundledDepositAddsOnlyTheSelectedModule()
    {
        var root = TestRepositoryLayout.FindWorkflowScriptRoot();
        var script = File.ReadAllText(Path.Combine(root, PlaybookWorkflowScriptPath));

        Assert.Contains(
            "ledger-align --add \"$MODULE_PATH\" --candidate-lean-report \"$REPORT\"",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("run_cli ledger-align --candidate-lean-report \"$REPORT\"", script, StringComparison.Ordinal);
    }
}
