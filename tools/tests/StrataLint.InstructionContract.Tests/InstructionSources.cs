namespace StrataLint.InstructionContract.Tests;

internal static class InstructionSources
{
    internal static string Checkout =>
        Environment.GetEnvironmentVariable("TRURETURING_INSTRUCTION_CHECKOUT") ?? TestRepositoryLayout.FindRoot();

    internal static string Tools =>
        Environment.GetEnvironmentVariable("TRURETURING_INSTRUCTION_TOOLS") ?? Path.Combine(Checkout, "tools");
}
