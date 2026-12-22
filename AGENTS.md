# Project Bunny DX12 Mod Manager — 开发者与 AI 协作指南 (`AGENTS.md`)

本文件为新会话快速建立项目上下文，避免重复探索仓库结构、路径约定与历史踩坑。

---

## 1. 仓库与解决方案结构

解决方案：[ProjectBunnyModManager.sln](ProjectBunnyModManager.sln)（.NET 8 / WPF + CLI）

| 目录 | 职责 |
|---|---|
| `src/ProjectBunny.Core/` | 核心业务层：**Converter V4 图编译器（`Services/ConverterV4/`，默认引擎，含 3D 角色与 Tier-1/Tier-2 2D UI 贴图包自动转换）**、v3 四阶段管线（`Services/Converter/`）、角色指纹库（`CharacterProfileService`、`ZzzCharacterRegistry`）、Live Skin Probe / 抓帧桥接、GameBanana 下载、`d3dx.ini` 管理（含 `ShaderFixes\` `F9` 残留自动归档）与诊断校验 |
| `src/ProjectBunny.App/` | WPF 桌面端（`ProjectBunnyModManager.exe`）：已装 Mod 管理（含置顶「功能工具（全局）」分类）、GameBanana 浏览器、PendingMods 下载转换队列（含磁盘预检缓存）、角色指纹库 UI、热重载与设置 |
| `src/ProjectBunny.Cli/` | 命令行工具（`pbmm.exe`）：供脚本/AI Skill 调用（`status`、`convert --converter v4`、`pending`、`profile probe/learn/promote`、`capture`、`install`、`reload`、`skill` 等） |
| `tests/ProjectBunny.Core.Tests/` | xUnit 单元测试（当前基线 **290 项全通过**，覆盖 Converter V4 图编译器、UI 贴图包转换、四阶段管线测试与 Golden Snapshot 回归） |
| `profiles/` | 内置角色皮肤指纹库（唯一数据源 SSOT；当前 **68 标准角色 / 100 套皮肤 / 762 部位** + `index.json`，另保留旧格式参考 `eldreda-body.json`） |
| `scripts/` | 维护与门禁脚本（含 `check-profiles-release-gate.ps1` 发版前指纹回流门禁） |
| `bundled-skills/port-dx12-mods/` | 随发布包分发的 AI 移植技能与通用 DX12 着色器 |
| `publish/` | 单文件发布产物与 4 件套运行时（`runtime/d3d12.dll`、`dxcompiler.dll`、`dxil.dll`、`runtime-meta.json`） |

核心转换器架构与排障速查请直接阅读：[docs/CONVERTER_PIPELINE.md](docs/CONVERTER_PIPELINE.md)。

---

## 2. 本机关键路径约定

| 用途 | 路径 |
|---|---|
| ModManager 仓库 | `D:\ProjectBunny-Test\ModManager`（GitHub: `lsCoding666/ProjectBunny-ModManager`） |
| DX12 Runtime C++ 仓库 | `D:\ProjectBunny-preskin-pr`（上游 `StarBobis/ProjectBunny`，fork `lsCoding666/ProjectBunny`） |
| 用户本地指纹库（实时抓帧与自动学习落盘处） | `%LocalAppData%\DX12ModManager\profiles-local\`（含 `*.json` 与 `learned-dx11.json`；**不是** Roaming，也**不是** v1.8.0 前旧目录 `profiles\`；`profiles-remote\` 为只读远端缓存） |
| 待转换预检结果缓存 | `%LocalAppData%\DX12ModManager\preflight-cache.json` |
| 待转换队列目录 | `D:\ProjectBunny-Test\PendingMods\` |
| 游戏已装 Mod 目录 | `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game\DX12ModManager\mods\` |

---

## 3. 构建、测试与发布硬性红线

1. **单元测试基线**：任何涉及 `ProjectBunny.Core` 或转换器的改动，必须运行：
   ```powershell
   dotnet test tests/ProjectBunny.Core.Tests/ProjectBunny.Core.Tests.csproj -c Release
   ```
   确保 **290/290（或更多）全部通过、0 warnings、0 errors**。
2. **权限与文件锁定**：
   - `ZenlessZoneZero.exe` 或 `ProjectBunnyModManager.exe` 运行时**严禁强杀或覆盖锁定的 `.exe`/`.dll`**，需请用户先关闭。
   - 若因历史管理员构建导致 `obj\` 无写权限，可用 `-p:IntermediateOutputPath=<临时目录>\` 绕过编译验证。
3. **Runtime 4 件套完整性**：`publish\runtime\` 必须始终同时包含：
   - `d3d12.dll`（Project Bunny v3 运行时）
   - `dxcompiler.dll` + `dxil.dll`（运行时 HLSL/DXIL 编译必需，缺失会导致动态变色/自定义 Shader 失败）
   - `runtime-meta.json`（版本号与 SHA256 元数据）
4. **发版与双仓库同步（必过指纹门禁）**：直接加载全局技能 `release-projectbunny`（`C:\Users\lhwyw\.agents\skills\release-projectbunny\SKILL.md`）。发版前**必须先执行**：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\check-profiles-release-gate.ps1"
   ```
   若有未回流的 `SAFE_ADD` / `CONFLICT`，脚本会以退出码 `1` 阻断发版；先用 `-Apply`（或 `pbmm.exe profile promote`）合入 `profiles-local\` 与 `learned-dx11.json` 并自动重建 `profiles\index.json`，提交推送后再带 `-RequireCleanGit` 复核通过。无需手动复制三处：`ProjectBunny.App.csproj` 构建/发布时自动从 `profiles\*.json` 同步输出。

---

## 4. 已支持范围、已知边界与后续路线图

- **Converter V4 默认已自动支持**：
  - 常规与进阶 3D 角色皮肤 Mod：单次 PreSkin（1-Bone / 4-Bone）、多子网格拼接、**`ShapeKeys` / `LiveMorph` 形态键动画**、**附带模型的 `RabbitFX`（`FXMap` 镂空透明 + `GlowMap` HDR 发光与 HSV/插值）**、**`TransparentTexLib`（`TTLib` 丝袜/薄纱多通道遮罩合成）**、2D 交互调色面板与持久化 `RWTexture2D` HSL 实时换色；
  - **2D UI / 贴图包（`V4UiTexturePackageConverter`）**：Tier-1 纯静态全局 UI 贴图替换（CPU Staging SRV 延迟回填，零每帧开销）与 Tier-2 动态条件 UI 主题包（自动重映射 3D 角色在场被动探针 + 注入 `[ShaderRegex_PbUiSpritePs]`，与同角色 3D 皮肤 Mod 共存不互斥）；
  - **全局功能工具 Mod（`"Utility"` 分类）**：如通用 DX12 反虚化（Censor Remover）、隐藏 UID，独立置顶分组并豁免角色冲突。
- **当前暂不支持**：
  - **无 3D 模型的纯独立 `KatMatcapFX` / 纯 `RabbitFX` 注入脚本包**（依赖 DX11 `ShaderRegex` 改写原生 DXBC，DX12 需专门编写对应 SM6 DXIL 规则）；
  - 含非标准刚体碰撞/自定义物理骨骼解算 HLSL（如复杂物理裙摆）的 Mod 仍需通过 `port-dx12-mods` 技能由 AI 定制移植。
- **待推进的 Runtime / 管理器方向**：
  1. `d3d12.dll` 64 MB Upload Heap 池化（缓解重度战斗 1% Low 微卡顿）；
  2. 多 Mod 显存进一步优化（只读贴图去重共享 `share_duplicate_resources`、预热缓存）；
  3. 探索通用 SM6 DXIL Matcap/特效注入模板。
