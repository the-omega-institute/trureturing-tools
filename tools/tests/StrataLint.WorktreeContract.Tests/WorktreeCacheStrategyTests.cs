using StrataLint.Runtime;
using StrataLint.Engine;

namespace StrataLint.WorktreeContract.Tests;

[Collection("Lean cache environment")]
public sealed class WorktreeCacheStrategyTests
{
    [Fact]
    public void WorktreeToolingKeepsItsPathContractAndNeverWalksTheCacheTreePerFile()
    {
        var root = TestRepositoryLayout.FindRoot();
        var makefile = File.ReadAllText(Path.Combine(root, "Makefile"));
        var init = File.ReadAllText(Path.Combine(root, "tools", "scripts", "worktree-init.sh"));
        var clean = File.ReadAllText(Path.Combine(root, "tools", "scripts", "clean-lanes.sh"));

        if (makefile.Contains("chrono-worktree allocate", StringComparison.Ordinal))
        {
            Assert.Contains("ALLOCATE_PATH := $(if $(DEST)", makefile, StringComparison.Ordinal);
            Assert.Contains("--kind \"$$ALLOCATE_KIND\" --name \"$$ALLOCATE_NAME\"", makefile, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("WORKTREE_DEST = $(if $(DEST)", makefile, StringComparison.Ordinal);
            Assert.Contains("\"$(KIND)\" \"$(NAME)\"", makefile, StringComparison.Ordinal);
        }
        Assert.Contains("[DEST=DIR]", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("$(origin PATH)", makefile, StringComparison.Ordinal);
        Assert.DoesNotContain("BRANCH=", init, StringComparison.Ordinal);
        Assert.Contains("--kind \"$KIND\"", init, StringComparison.Ordinal);
        Assert.Contains("--name \"$NAME\"", init, StringComparison.Ordinal);
        Assert.Contains("chrono-worktree allocate", init, StringComparison.Ordinal);
        Assert.Contains("Meta/worktree-allocator/mise.toml", init, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet run", init, StringComparison.Ordinal);
        Assert.DoesNotContain("case \"$KIND\" in", init, StringComparison.Ordinal);
        Assert.DoesNotContain("NAME must be", init, StringComparison.Ordinal);
        Assert.DoesNotContain("harness/$NAME", init, StringComparison.Ordinal);
        Assert.DoesNotContain("export PATH=", init, StringComparison.Ordinal);
        Assert.DoesNotContain("export PATH=", clean, StringComparison.Ordinal);

    }
}
