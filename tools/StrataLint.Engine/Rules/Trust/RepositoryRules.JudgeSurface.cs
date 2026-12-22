using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace StrataLint.Engine;

internal static partial class RepositoryRules
{
    // SL-030 —— 判官面不得物化非 HEAD 修订的文件。
    //
    // CLAUDE.md 第 19 条「base 判官永久禁止」(τ=0 owner 2026-09-03 裁决)的机器投影:
    // 为判决候选而 checkout / restore / 编译 / 执行 base(或任何非受审 HEAD 修订)之代码
    // 的机制一律禁止;base 只以数据参与,而那条数据通道是候选判官自己的快照读者
    // (GitRepositorySnapshotReader),不是 shell。四次有案可查的 base 判官都长在这一层:
    //   `git worktree add --detach … "$ENGINEERING_BASE"`(2026-08-13 原型,483fb12e12^),
    //   `git show "HEAD^1:tools/scripts/workflow/engineering-base-floor.py" > … && python3 …`(#5210),
    //   `git show "HEAD^1:${ADMISSION_PLANE_CLASSIFIER_PATH}" > "$classifier"`(#5210 → #5285),
    //   `git show "HEAD^1:${PURE_REVERT_CLASSIFIER_PATH}" > "$classifier"`(3a2a11e34b → 7ffc6b054a)。
    // 故判据不是「执行了什么」(文本上不可判),而是「有没有把另一修订的文件物化进 shell」:
    // 能物化修订文件的 git 动词(show <rev>:<path>、cat-file、archive、worktree add、checkout <rev>、
    // restore --source、read-tree、checkout-index)在判官面上只许指向 HEAD;修订为变量时 fail-closed。
    // Scope includes .github/** and tools/scripts/workflow/**.
    // 这是四次案例全部发生的面。`tools/scripts/ingest.sh` 一类本地 producer 与 `tools/scripts/agent/**`
    // 不在面内:它们在 lane 里把 base 当数据读,不判决候选。
    private static bool JudgeSurfaceScoped(RepositoryFile artifact, RuleApplicabilityContext context) =>
        IssuedCoordinates.Enabled ? IssuedJudgeInputs.Any([artifact.Path.Value]) :
            JudgeSurfaceRevisionScanner.IsJudgeSurfacePath(artifact.Path.Value);

    private static bool JudgeSurfaceAffected(DeltaRuleContext context) =>
        IssuedCoordinates.Enabled ? IssuedJudgeInputs.Any(context.Changes.Paths.Select(path => path.Value).ToArray()) :
            Changed(context, JudgeSurfaceRevisionScanner.IsJudgeSurfacePath);

    private static ImmutableArray<RuleFinding> JudgeSurfaceRevisionMaterialization(
        DeltaRuleContext context)
    {
        if (IssuedCoordinates.Enabled) return IssuedJudgeInputs.Findings(context);
        var findings = ImmutableArray.CreateBuilder<RuleFinding>();
        foreach (var (path, file) in context.Current.Files
            .OrderBy(static item => item.Key.Value, StringComparer.Ordinal))
        {
            if (!JudgeSurfaceRevisionScanner.IsJudgeSurfacePath(path.Value)
                || file.IsOpaque
                || !context.IsBaseFactAffected(path.Value))
            {
                continue;
            }

            foreach (var message in JudgeSurfaceRevisionScanner.Scan(path.Value, file.Text))
            {
                findings.Add(new RuleFinding(path.Value, message));
            }
        }

        return findings.ToImmutable();
    }

    private static class IssuedJudgeInputs
    {
        private enum Pass { Any, Materialize }
        private enum Step { Opaque, Affected, Shell, Yaml }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Exchange(Step step, int index);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Evaluate(Pass pass, [In] nint[] names, [In] int[] sizes, int count, Exchange? exchange);

        private static readonly Lazy<Evaluate> Rule = new(() =>
            Marshal.GetDelegateForFunctionPointer<Evaluate>(NativeLibrary.GetExport(
                NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "trureturing-engineering")),
                "trureturing_judge_inputs_v1")));

        private static int Run(Pass pass, string[] names, Exchange? exchange)
        {
            var sizes = names.Select(name => name.Length).ToArray();
            return IssuedPaths.WithPointers(names, pointers =>
                Rule.Value(pass, pointers, sizes, names.Length, exchange));
        }

        internal static bool Any(string[] names) => Run(Pass.Any, names, null) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException("invalid native judge scope result"),
        };

        internal static ImmutableArray<RuleFinding> Findings(DeltaRuleContext context)
        {
            var findings = ImmutableArray.CreateBuilder<RuleFinding>();
            var files = context.Current.Files.ToArray();
            var names = files.Select(item => item.Key.Value).ToArray();
            ExceptionDispatchInfo? failure = null;
            var status = Run(Pass.Materialize, names, Respond);
            failure?.Throw();
            if (status != 0) throw new InvalidDataException("invalid native judge inputs result");
            return findings.ToImmutable();

            int Respond(Step step, int index)
            {
                if (failure is not null) return -1;
                try
                {
                    var name = names[index];
                    switch (step)
                    {
                        case Step.Opaque: return files[index].Value.IsOpaque ? 1 : 0;
                        case Step.Affected: return context.IsBaseFactAffected(name) ? 1 : 0;
                        case Step.Shell:
                        case Step.Yaml:
                            foreach (var message in JudgeSurfaceRevisionScanner.ScanContent(
                                step == Step.Yaml, files[index].Value.Text))
                                findings.Add(new RuleFinding(name, message));
                            return 0;
                        default: throw new InvalidDataException("invalid native judge inputs query");
                    }
                }
                catch (Exception error)
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                    return -1;
                }
            }
        }
    }
}
