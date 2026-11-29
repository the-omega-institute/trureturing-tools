# Lean Inspector

按目标准备编译工件并提取报告。目标可以包含登记的 D5 与 Reg 模块。

```sh
make lean-report-prepare LEAN_TARGETS="D5.S0.Diagonal.PigeonholeFiber"
make lean-report-scoped LEAN_TARGETS="D5.S0.Diagonal.PigeonholeFiber"
```

定向报告包含选中目标、所需 utility 输入及 import 闭包的声明、公理和材料。报告 JSON 与摘要、输入证明、来源记录及材料 ZIP 一起发布。PR 和 push 的检查按变更选择目标并读取本次定向报告。

`lean-report-prepare` 使用 Lake 准备所选模块的编译产物和独立读取器。之后 `lean-report-scoped` 默认从已编译的工作区确定范围，读取每个模块的编译导出、报告输入和 Lake trace。报告阶段可以独立运行。读取器或编译输入过期时，命令指出需要重新准备的输入。需要对照两条路径时，可设置 `STRATALINT_SCOPED_REPORT_DRIVER=lake` 运行 Lake 入口。

模块归档位于 `.lake/build/lean-inspector/modules`。当前输入与归档一致时，入口复用该模块。缺少可核验的分类信息时，读取器从编译产物恢复登记信息；缺少有效报告包时才提取报告。多个待提取模块可以共享已加载的依赖。聚合器校验选中模块、声明、材料和来源，发布报告及其配套文件。

独立缓存生产使用 `make lean-cache-prepare FULL_BUILD=1`，准备编译工件、审计程序和登记模块的原生报告。显式设置 `REGENERATE_REPORT_ARTIFACTS=1` 可重提取模块报告，保留已有编译工件。Actions 和 Release 快照运输编译工件与模块报告，定向报告消费恢复的归档时，会核对其与当前输入的对应关系。

[缓存与检查契约](../../docs/develop/spec/golden-ledger-repo-spec.md#a22-ci-cache-flow)
