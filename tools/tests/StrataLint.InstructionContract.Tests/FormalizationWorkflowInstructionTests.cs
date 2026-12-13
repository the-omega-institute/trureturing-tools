namespace StrataLint.InstructionContract.Tests;

public sealed class FormalizationWorkflowInstructionTests
{
    [Fact]
    public void WorktreeDisciplineDoesNotRequireCommittedBlobBeforeDeposit()
    {
        var instructions = File.ReadAllText(Path.Combine(
            TestRepositoryLayout.FindRoot(),
            "CLAUDE.md"));

        Assert.DoesNotContain("未提交 blob", instructions, StringComparison.Ordinal);
        Assert.Contains("repository.ReadCurrent()", instructions, StringComparison.Ordinal);
        Assert.Contains("只改工作树、不自动提交", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void FormalAnswerSkillDoesNotImportRetiredFormalizationReceiptLedger()
    {
        var skill = File.ReadAllText(Path.Combine(
            TestRepositoryLayout.FindRoot(),
            "skills",
            "formal-thinking-and-answer",
            "SKILL.md"));

        Assert.DoesNotContain("receipt-ledger", skill, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "Do not import freezing, deposit, coverage, or truth-DAG publication machinery.",
            skill,
            StringComparison.Ordinal);
    }
}
