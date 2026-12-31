# Project Bunny DX12 Mod Manager 使用说明

**简体中文** | [English](USER_GUIDE.en.md) · [← 返回 README](../README.md)

本指南面向《绝区零》（Zenless Zone Zero）DX12 玩家与 Mod 移植者，基于实录教学流程编写，覆盖从**首次解压安装 `d3d12.dll`、网络代理自动检测、GameBanana 下载原版 DX11 Mod、一键自动移植 / AI 辅助移植，到最终进游戏验收、原版启动切换与热键速查**的完整步骤。

## 目录

- [一、环境准备与首次初始化](#一环境准备与首次初始化)
- [二、移植角色 Mod 的两种方式：V4 图编译一键自动转换 vs AI 辅助移植](#二移植角色-mod-的两种方式v4-图编译一键自动转换-vs-ai-辅助移植)
- [三、日常管理已安装 DX12 Mod、原版启动与热键速查](#三日常管理已安装-dx12-mod原版启动与热键速查)
- [四、下载与转换库（`PendingMods`）使用技巧](#四下载与转换库pendingmods使用技巧)
- [五、`pbmm.exe` 命令行与 `--profile` 隔离模式](#五pbmmexe-命令行与---profile-隔离模式)
- [六、常见问题排查（FAQ）](#六常见问题排查faq)

---

## 一、环境准备与首次初始化

### 1. 运行环境要求
- **操作系统**：Windows 10 / Windows 11（64 位）
- **运行库**：[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- **游戏本体**：已安装的《绝区零》PC 客户端（包含 `ZenlessZoneZero.exe`）
- **AI 助手（可选，仅复杂 Mod 需要）**：绝大多数常规角色 Mod 现已支持**免 AI 一键自动移植**；仅在移植含自定义 HLSL（如物理裙摆解算）等复杂 Mod 时，才需要支持 `~/.agents/skills` 规范的 AI 编程工具（如 Antigravity、Codex、Claude Code 等）

### 2. 下载、解压与首次启动
1. 前往 [GitHub Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) 下载最新的 `ProjectBunny-ModManager-v*-win-x64.zip`，解压到**纯英文目录**（例如 `D:\Tools\ProjectBunnyModManager\`）。
2. 双击主程序 **`ProjectBunnyModManager.exe`**。
   - 程序内嵌 Windows 管理员清单（`requireAdministrator`），启动时会弹出一次 UAC 授权提示，点 **「是」** 即可。后续写入 `Program Files`、`d3dx.ini` 与 `~/.agents/skills` 都不会中途报权限不足。
3. **选择游戏目录并安装 `d3d12.dll` 运行时**：
   - 首次打开时，按提示定位到包含 `ZenlessZoneZero.exe` 的游戏目录（例如 `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game`）。
   - 如果游戏目录尚未安装 Project Bunny DX12 v3 加载器，管理器会自动弹出安装确认框：

   ![首次启动自动引导安装 d3d12.dll](screenshots/08-first-run-runtime.jpg)

   - 点击 **「是(Y)」**，管理器会自动下载/部署 v3 `d3d12.dll` 并生成标准 v3 `d3dx.ini`（完成后底部弹出绿色成功提示）。
   - > **网络与代理自动检测**：在线安装 `d3d12.dll`、更新角色指纹库及浏览 GameBanana 需要访问 GitHub / GameBanana。管理器现已默认开启 **「自动检测系统代理（推荐）」**，会自动读取 Windows 系统代理并在运行中实时热切换（开关代理软件无需重启管理器）；你也可以在 **「设置与诊断 → 网络代理模式」** 中手动填写 HTTP 代理或切为直连。离线环境下可直接使用发布包内自带的 `runtime\d3d12.dll`。

### 3. 一键部署 AI Skill（如需使用「AI 辅助移植」方式）
1. 点击左侧导航栏 **「AI Skill 管理」**。
2. 找到内置技能卡片 **`port-dx12-mods`**，点击右侧 **「一键安装到 ~/.agents」**，将移植技能与通用 DX12 蒙皮着色器部署到 `%USERPROFILE%\.agents\skills\port-dx12-mods`。

![AI Skill 管理](screenshots/05-ai-skills.jpg)

3. 建议顺手到 **「设置与诊断」** 底部点击 **「加入用户 PATH」**，这样 AI Agent 在任意终端都能直接调用 `pbmm` 命令。

---

## 二、移植角色 Mod 的两种方式：V4 图编译一键自动转换 vs AI 辅助移植

在 **「GameBanana 浏览」** 下载或本地导入原版 DX11 Mod 后，管理器会自动使用默认的 **Converter V4 图编译引擎** 预检并分流：

| 移植方式 | 适用场景 | 是否需要抓帧 / AI |
|---|---|---|
| **方式一：V4 图编译一键自动转换（默认推荐）** | 绝大多数 DX11 角色 Mod（含换装、多变体 `merged.ini`、跨文件共享命名空间拆分包、形态键/表情变形与 `MPhysics` 骨骼弹簧物理 CS、`PB_DXIL_INLINE_V2` 像素级 1:1 实时 `ShaderRegex` 丝袜/油光/边缘光与 RabbitFX 发光纹身协同、双通道薄纱镂空、4K 离屏 PBR 烘焙、14 层丝袜 `Texture2DArray` 与 2D 交互菜单；内置 **68 角色 / 103 套官方皮肤 / 807 部位指纹库**） | **免抓帧、免 AI**，点一下自动编译为 `(DX12 v4)` 包并导入生效 |
| **方式二：AI 辅助移植** | 仅极少数无法自动处理的特殊自定义物理脚本、远古缺失哈希或深度定制排障场景 | 需要 AI 助手（`port-dx12-mods` 技能）介入 |

> **边界说明**：纯 `RabbitFX` / `KatMatcapFX` 外部发光或 Matcap 特效包（依赖 DX11 `ShaderRegex` 注入 DXBC，不含 3D 网格）当前暂不支持，待转换队列会自动标注 **`暂不支持（纯 RabbitFX 发光包）`**。

### 共同第 1 步：在 GameBanana 浏览器下载或本地导入原版 DX11 Mod
1. **在线下载**：点击左侧 **「GameBanana 浏览」**，通过顶部角色下拉框筛选目标角色，打开详情抽屉点击 **「下载到待转换」**（自动校验 MD5 并缓存封面图）：

![GameBanana 详情抽屉与一键下载](screenshots/09-gb-detail-download.jpg)

2. **本地导入**：如果你已有本地下载的 DX11 压缩包（`.zip` / `.7z` / `.rar`），直接在 **「下载与转换库」** 点击右上角 **「+ 导入 DX11 压缩包...」**（或直接拖入管理器窗口）即可自动识别角色与皮肤并进入 V4 转换流程。

> **NSFW 模糊遮罩**：带有敏感内容评级的卡片默认高斯模糊显示，点开详情后点击封面可临时解除；右上角与设置页可随时切换 `模糊遮罩 / 全部隐藏 / 直接显示`。

---

### 方式一：V4 图编译一键自动转换（默认推荐，免抓帧、免 AI）

管理器默认启用 **Converter V4 图编译引擎**，并内置全量 **角色皮肤指纹库**（收录 **68 个角色、103 套官方皮肤、807 个部位**及对应的 `DX12 ↔ DX11` 哈希映射，支持随时点击顶部 **「在线更新指纹库」** 同步新版本数据）：

![Converter V4 图编译引擎与下载与转换库](screenshots/convertv4.png)

> **三档转换引擎切换**：在「下载与转换库」顶部工具栏（或「设置与诊断」）可随时切换引擎模式（详细技术区别见 [V3 vs V4 技术路线对比](CONVERTER_V3_VS_V4.md)）：
> - **`引擎: V4 图编译`（默认推荐）**：基于强类型 INI AST、HLSL 字节码反射 + SM6 零售签名预编译、`ShaderRegex` 意图降维与严格离线自检（含替换 `IB` 完整性拦截），输出 **`(DX12 v4)`** 包与 `.conversion-report.json` 转换报告；
> - **`引擎: Auto 智能升级`**：常规包走 V3，遇到自定义 HLSL 或未命中网格时自动升级到 V4；
> - **`引擎: V3 经典`**：保留传统四阶段转换管线，便于回归对比。
>
> **可选自动贴图压缩（`Off` 默认 / `Balanced` / `Compact`）**：可在 **「设置与诊断 → 自动贴图压缩」** 中按需开启（或通过 CLI `--texture-compression off|balanced|compact` 指定）。`Balanced` 将超大 8K / 未压缩贴图收敛至 4K 上限；`Compact` 采用面部 4K + 其余 3D 通道 2K 非对称上限。转换时先执行 Tier 1 纯 C# 无损 Mip-0 剥离，再按需调用内置 `texconv.exe` 执行 Tier 2 GPU DirectCompute BC7 编码，自动豁免 2D UI / 菜单、`cs-t*` 锁维贴图与 16-bit 精密贴图，并严格隔离 PNG sRGB/Linear 色彩空间。

1. 进入左侧 **「下载与转换库 → 待转换队列」**，可一键转换的条目会显示 **「可免 AI 转换」** 标签与亮黄色 **「一键自动转换并导入」** 按钮（需要 AI 或暂不支持的条目也会清晰标出原因）：

![待转换队列：一键自动转换与自动分流状态](screenshots/16-one-click-convert.jpg)

2. 点击 **「一键自动转换并导入」**，等待数秒即可自动完成 AST 消解、SM6 着色器预编译、资产升级、零错误离线诊断并导入启用（覆盖更新旧版 `-v3` Mod 时会自动平滑升级为 `-v4` 目录并保留衣橱预设）；若游戏正在运行，会自动通过 F10 管道实时热重载生效：

![耀嘉音一键自动转换后实机生效效果](screenshots/17-ingame-astra-converted.jpg)

3. **遇到刚上线的新角色或新官方皮肤怎么办？（免重启实时建档）**
   - 无需重启游戏关闭门控！在游戏内切到目标角色的「衣装预览」界面，回到管理器 **「角色指纹库」** 点击 **「抓帧建档 / 补全」**，点击 **「免重启极速探测建档 (`Ctrl+Alt+F9`)」** 即可秒级提取该皮肤的全部纯净部件与 DX11 桥接哈希，核对后点 **「覆盖并入库」**，之后即可直接用 V4 一键转换该皮肤的 Mod：

![角色皮肤指纹库](screenshots/15-character-profiles.jpg)

![免重启极速探测建档弹窗](screenshots/18-live-skin-probe.jpg)

---

### 方式二：AI 辅助移植（仅极少数复杂包需要，以艾莲为例）

当待转换队列提示 **「需 AI 移植」** 或需要针对特殊需求手动深度调优时，可采用 AI 辅助移植：

#### 第 1 步：复制 AI 移植指令发送给 AI
1. 在 **「下载与转换库 → 待转换队列」** 中，点击目标条目右侧的 **「复制 AI 移植指令」**，直接粘贴发送给你的 AI 助手（指令中已自动带上原包路径、角色名、GameBanana 来源与队列 ID）：

![待转换队列与复制 AI 移植指令](screenshots/03-pending-queue.jpg)

2. AI 收到后会自动调用 `port-dx12-mods` 技能盘点原包结构（网格、分段、贴图、热键、1-bone/4-bone 蒙皮与自定义 HLSL 依赖）。

#### 第 2 步：免重启复用指纹（绝大多数情况无需重启游戏抓帧）
- **优先直接复用内置指纹库**：管理器已内置 **68 角色 / 103 套官方皮肤 / 807 部位指纹**，AI 移植时会直接读取对应角色的 DX12/DX11 映射，**无需重启游戏、也无需开关抓帧模式**。
- **遇到新角色/新皮肤**：直接在游戏内切出角色，打开「角色指纹库 → 抓帧建档 / 补全」使用 **「免重启极速探测建档 (`Ctrl+Alt+F9`)」** 即可秒级补齐，同样**无需重启游戏**。
- **仅极少数深度排障兜底（可选）**：只有当 AI 明确需要完整 `FrameAnalysis`（例如排查复杂多 Pass 贴图槽或特殊自定义着色器）时，才需要到「设置与诊断」临时开启传统冷启动 **「抓帧模式」**（自动暂挂全部 Mod 防止崩溃 → 重启游戏切出角色 → AI 执行 `pbmm capture` → 抓完退出游戏并关闭抓帧模式恢复 v3 门控）：

![设置与诊断：免重启蒙皮探针提示、自动代理检测与原版启动](screenshots/06-settings-diagnostics.jpg)

#### 第 3 步：导入生成的 DX12 安装包并启用
- 如果你的 AI 终端拥有足够权限，AI 会直接调用 `pbmm install <DX12.zip> --enable` 自动完成导入；
- **如果 AI 运行在普通权限终端（无法自动提权写入 `Program Files` 游戏目录）**：完全不用重新跑移植——AI 已经把最终的 DX12 `.zip` 打包好了并会在回复里给出压缩包路径。你只需：
  1. 定位到 AI 生成的 DX12 `.zip` 安装包；
  2. 在管理器 **「已安装 Mod」** 点右上角 **「安装 DX12 ZIP」**（或直接把 `.zip` 拖进管理器窗口），或者在「下载与转换库」点对应条目的 **「选择已转换 ZIP 导入...」**；
  3. 导入完成后，把该 Mod 右侧开关拨到 **「已启用」**，游戏运行中会自动触发 F10 热重载生效（仅在开启过传统冷启动抓帧模式时，才需先退出游戏关闭抓帧模式再重启）：

![导入生成的 DX12 安装包并启用](screenshots/14-imported-ellen-mod.jpg)

![艾莲 DX12 v3 实机渲染效果](screenshots/10-ingame-dx12-ellen.jpg)

---

## 三、日常管理已安装 DX12 Mod、原版启动与热键速查

![已安装 DX12 Mod](screenshots/01-installed-mods.jpg)

### 1. 原版启动（一键无损切回纯净游戏）
在游戏未运行时，左侧底部游戏控制区提供 **「启动游戏」** 与 **「原版启动」** 两个入口：
- **「启动游戏」**：自动确保 `d3d12.dll` 加载器就绪并以 DX12（`-use-d3d12`）启动游戏加载已启用 Mod。
- **「原版启动」**：自动安全**暂存**代理 `d3d12.dll`，将游戏目录临时还原为无加载器、无 Mod 的纯净状态后再启动（沿用 DX12 启动参数）。适合版本更新、排查游戏本体问题或临时想玩纯净版时使用；下次再点 **「启动游戏」** 会自动恢复 `d3d12.dll`，无需重新安装 Mod。

### 2. 防冲突互斥与反斜杠保护
- **自动互斥**：启用新 Mod 时自动检测并停用同角色、同目录或共用 `TextureOverride` 目标哈希的已启用配置，彻底杜绝双配置叠加爆模。
- **反斜杠规范**：写入 `d3dx.ini` 时强制使用 Windows 反斜杠 `\` 并自动修复历史遗留正斜杠 `/`，防止 `failed to read resource`。
- **F10 热重载**：正常 v3 模式下，游戏运行期间在管理器里开关 Mod 会自动通过 Project Bunny 命名管道触发实时热重载；也可随时点左下角 **「热重载 (F10)」** 手动重载。
- **F6 全局总开关与 OSD 提示**：游戏内按 **`F6`** 可一键切换“原版 / 全部已启用 Mod”（同步门控 PreSkin 缓冲，无炸模风险），并在屏幕角落弹出轻量 OSD 状态提示，方便快速对比原版与 Mod 效果。

### 3. 查看 Mod 详情、原帖链接与完整热键表
点击任意已安装 Mod 卡片左侧的**封面图**或右侧 **「热键/详情」** 按钮，即可打开详情弹窗：

![Mod 详情与热键速查弹窗](screenshots/11-mod-hotkeys-dialog.jpg)

- **自动解析热键**：自动读取入口 INI 里的全部 `[Key*]` 段并格式化按键（如 `↑`、`CTRL + ↓`、`→`）与常见部位中英对照，支持 **「复制热键表」** 一键复制。
- **封面与来源维护**：从「下载与转换库」导入的 Mod 会自动继承封面图与 GameBanana 原帖链接；你也可以在弹窗中随时更换本地封面、修改名称/角色分组、补充原帖链接与备注。
- **安全卸载**：支持一键卸载托管 Mod；游戏根目录残留的旧版 `port.ini` 也可安全单文件删除（不会影响游戏目录其他文件）。

---

## 四、下载与转换库（`PendingMods`）使用技巧

| 待转换队列 | 已导入归档 |
| --- | --- |
| ![待转换队列](screenshots/03-pending-queue.jpg) | ![已导入归档](screenshots/04-imported-archive.jpg) |

- **双分栏管理**：
  - **「待转换队列」**：仅展示尚未导入游戏的皮肤，保持视野干净；
  - **「已导入归档」**：皮肤转换并导入游戏后自动移入归档，随时可重新导入或点右上角 **「清空已导入原包」** 释放磁盘空间（不会影响游戏内已安装的 DX12 Mod）。
- **导入后自动清理（可选）**：如果不打算保留下载过的原版 DX11 压缩包，可在 **「设置与诊断」** 打开 **「导入游戏后自动删除 PendingMods 原包」** 开关。

---

## 五、`pbmm.exe` 命令行与 `--profile` 隔离模式

### 1. `--profile` 隔离配置档（录屏演示 / 干净测试）
桌面端与 `pbmm.exe` 均支持隔离配置档参数，完全不碰你日常使用的 `settings.json` 与 `PendingMods`：

```powershell
# 启动独立演示配置档（独立 settings.json 与 PendingMods-demo）
ProjectBunnyModManager.exe --profile demo

# 启动前自动清空 demo 配置档，每次重拍一键回到全新未初始化状态
ProjectBunnyModManager.exe --profile demo --reset-profile

# 连 AI Skill 目标目录也一并隔离（无损演示“未安装 -> 一键安装 Skill”）
ProjectBunnyModManager.exe --profile demo --reset-profile --isolated-skills

# CLI 同样支持对应隔离配置档
pbmm --profile demo --isolated-skills status --json
```

### 2. `pbmm.exe` 常用命令速查
所有命令支持 `--json` 输出与标准退出码，供脚本与 AI Skill 集成：

| 场景 | 命令示例 |
| --- | --- |
| 环境体检与状态 | `pbmm status --json` |
| V4 一键预检与转换 | `pbmm convert check <dx11.7z> --converter v4 --json`<br>`pbmm convert run <dx11.7z> --converter v4 --texture-compression off --install --enable --json` |
| stdio MCP 服务 | `pbmm mcp [--profile <name>]`（供 AI Agent 直接调用，无需开启 GUI） |
| 已装 Mod 诊断与语料回归 | `pbmm diagnose <modId> --json`<br>`pbmm corpus-audit <modsDir> --compare-v3-v4 --json` |
| 运行时 `d3d12.dll` 管理 | `pbmm runtime status\|install --online\|install --bundled\|uninstall --json` |
| 安全抓帧模式切换 | `pbmm capture-mode status\|on\|off --json`（高级调试可加 `--keep-mods`） |
| 触发原生抓帧 | `pbmm capture --json` / `pbmm capture --metadata --json` |
| Mod 安装 / 启停 / 卸载 | `pbmm list --json`<br>`pbmm install <DX12.zip> --enable --source-url <url> --preview <jpg> --json`<br>`pbmm enable\|disable\|toggle\|uninstall <modId> --json` |
| 启动游戏 & 热重载 | `pbmm launch --json`（默认 `-use-d3d12`，加 `--no-d3d12` 可关闭）<br>`pbmm reload --json` |
| GameBanana & 待转换队列 | `pbmm gb categories\|list\|search <词>\|detail <id>\|download <id> --json`<br>`pbmm pending list --status pending --json`<br>`pbmm pending mark <id> --status installed --output-zip <zip> --json` |
| AI Skill 管理 | `pbmm skill list\|install-bundled\|install <zip/dir>\|export <name> <zip>\|uninstall <name> --json` |
| 配置与 PATH | `pbmm config get\|set --game <dir> --pending-dir <dir> --texture-compression off\|balanced\|compact --lang System\|zh-CN\|en-US --proxy <url> --json`<br>`pbmm install-path --json` |

---

## 六、常见问题排查（FAQ）

### 1. 首次下载 `d3d12.dll`、更新指纹库或访问 GameBanana 失败 / 很慢？
- 管理器现已支持 **「网络代理自动检测」**（默认开启）：在 **「设置与诊断 → 网络代理模式」** 中默认选择 **「自动检测系统代理（推荐）」**，会自动读取 Windows 系统代理并在运行中实时热切换；
- 如果系统代理未生效或需要指定单独端口，可切换为手动代理并填入本地地址（如 `http://127.0.0.1:7890`）后点 **「保存全部设置」**；离线环境下可直接使用发布包内自带的 `runtime\d3d12.dll` 本地安装。

### 2. AI 移植完成后提示无权限自动导入到游戏目录？
- 这是因为游戏装在 `Program Files` 受保护目录而 AI 终端是普通权限。直接按 AI 回复给出的最终 DX12 `.zip` 路径，回到已提权的管理器里点击 **「安装 DX12 ZIP」**（或拖拽 `.zip` 到窗口）并启用即可。

### 3. 开启抓帧模式进图时游戏崩溃（`0x887a002b`）？
- 务必使用 `v1.1.0` 及以上版本的「安全隔离抓帧模式」：开启抓帧前必须暂挂所有 v3 Mod 并置 `reserve_direct_draw_slots = 0`；如果从旧版本升级上来发现首页横幅提示“抓帧模式下仍有 Mod 挂载”，先点 **「暂挂 Mod 安全隔离」** 再重启游戏抓帧。抓完后记得退出游戏并关闭抓帧模式。

### 4. 启动游戏后还是 DX11，或者 Mod 没生效？
- 在「设置与诊断」确认开启了 **「强制 DX12 (`-use-d3d12`)」**，实际启动命令预览应为 `ZenlessZoneZero.exe -use-d3d12`（注意是**单横杠 `-use-d3d12`**，不是 `--use-d3d12`）。

### 5. 游戏内开关 Mod 没反应 / 什么时候需要重启游戏？
- 日常开关 Mod 时看左下角是否显示 **「热重载就绪」**，也可切回游戏直接按 **`F10`**。
- 使用 **「免重启极速探测建档 (`Ctrl+Alt+F9`)」** 建档**无需重启游戏**；仅当你手动开启了传统冷启动 **「抓帧模式（`descriptor_native_palette_views = 0`）」** 时，开启和关闭后才需要重启《绝区零》。

### 6. 游戏弹出「检测到新版本，请返回登录界面获取最新版本」循环？
- 这是《绝区零》客户端热更校验问题，与 Mod 管理器无关。建议先**临时关闭系统代理/加速器**（避免国服热更 CDN 与登录服版本号不一致），或打开一次**米哈游启动器**检查客户端更新。
