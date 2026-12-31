# JNest 开发基线与安全规则

正式版基线以 GitHub 最新正式 Release 及其 Git Tag 为准。运行中 DPI 切换不作为现有版本已修复功能。

当前源码版本为 v2.1.2。

## 任何修改源码之前
1. 先读取 GitHub 最新**正式版** Release（`draft=false`, `prerelease=false`）及对应 Git Tag，核实 `stable` 基于该正式版，当前工程版本不得退回旧版；版本变化时更新此文档。
2. **从 `stable` 新建独立 feature/fix 分支进行开发**。不得默认从旧 `main` 分支开始。旧 `main` 原工程版本为 0.3.33，与 1.0.7 正式版不同。
3. 若 `stable` 与最新正式版不一致，先查明原因并报告，绝不可静默回退、跨分支覆盖或使用 `force push`。
4. `main` 仅作为历史分支保存，确认无未合入的维护数据之前不删除、不强制重置。

## 修改与发布
- 不直接修改或强推 `stable`；开发分支独立提交并创建针对 `stable` 的 PR。
- 合并前运行 Windows WPF Release 编译、ArchitectureProbe、BadgeProbe、RegressionProbe、设置字体检查和与改动对应的回归测试；原生窗口交互需要用户实机验收。
- 用户未批准发布时，不创建正式 Tag、Release、安装包，亦不把未经验收的功能合入稳定源码。
- 正式版发布通过且经用户验收后，同步 `stable` 到该正式版源码，保持 `stable` 与最新正式版本一致或仅有不影响程序的文档/CI 后续提交。禁止破坏正式版可追溯性（`publish-release.yml` 的 `republish` 仅作为最新正式版发布资产损坏时的罕见显式例外，必须经用户批准、严格要求源码领先旧 Tag 并核对 `confirm_version`，日常升级一律发新版本号）。
- `stable` 是未来开发基线，不代表每次功能修改都可直接发布正式版。

## 保留与清理
- 保留全部正式版 Release 和 Git Tag；保留提交历史。
- 历史功能分支可能含有尚未合入的修复，例如 RC7 后台接入非激活处理，未经审查、归档前不得批量删除。
- 清理 GitHub Release、Tag、分支应作为独立维护任务，不与功能版本同时处理。

## 版本策略
- 候选从 `stable` 的正式版基线新建分支，待 Windows PR 检查、用户实机验收和手动正式发布工作流通过后升级正式版。
- 未来每次正式发布后，检查 README、开发基线文档、构建工作流和 `stable` 与最新 Release 的一致性。
