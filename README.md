# Project Bunny DX12 Mod Manager（绝区零）

**简体中文** | [English](README.en.md)

面向《绝区零》（Zenless Zone Zero, `-use-d3d12`）与 [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) v3 标准（`descriptor_native_palette_views = 1` + 单次 PreSkin）的桌面端 Mod 管理器、CLI 工具（`pbmm.exe`）与配套 AI 移植技能包（`port-dx12-mods`）。

> 底层 DX12 注入加载器基于 [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) 及 v3 PreSkin 分支（[lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)）。
>
> 📖 **完整上手教程与常见问题请阅读：[使用说明文档（docs/USER_GUIDE.md）](docs/USER_GUIDE.md)**

---

## 界面与实机效果预览

### 1. 实机 DX12 v3 渲染效果（星见雅 · General Miyabi）
![实机 DX12 v3 渲染效果](docs/screenshots/07-ingame-dx12-miyabi.jpg)

### 2. 已安装 DX12 Mod（按角色分组、热键速览、v3 PreSkin 标签与 F10 热重载）
![已安装 DX12 Mod](docs/screenshots/01-installed-mods.jpg)

### 3. GameBanana Mod 浏览器（API 直连、角色筛选与 NSFW 模糊遮罩）
![GameBanana Mod 浏览器](docs/screenshots/02-gamebanana-browser.jpg)

### 4. 下载与转换库（`PendingMods` 待转换队列 & 已导入归档）
| 待转换队列（一键复制 AI 移植指令） | 已导入归档（自动归档与原包管理） |
| --- | --- |
| ![待转换队列](docs/screenshots/03-pending-queue.jpg) | ![已导入归档](docs/screenshots/04-imported-archive.jpg) |

### 5. AI Skill 管理（内置 `port-dx12-mods` 一键部署与同步）
![AI Skill 管理](docs/screenshots/05-ai-skills.jpg)

### 6. 设置与 DX12 诊断（`d3d12.dll` 自动识别/安装、v3 门控体检与抓帧模式开关）
![设置与 DX12 诊断](docs/screenshots/06-settings-diagnostics.jpg)

---

## 核心特性

- **初次启动自动引导与 `d3d12.dll` 指纹识别**
  - 自动检测游戏目录 `d3d12.dll` 身份（缺失 / 第三方代理 DLL / 旧版 Project Bunny / v3 原生调色板单次 PreSkin 版）；
  - 初次启动引导选择游戏目录后，一键从 GitHub Releases 在线下载（或离线使用发布包内置 `runtime\d3d12.dll`）并自动 UAC 提权安装、自动备份旧 DLL、生成标准 v3 `d3dx.ini`。
- **DX12 v3 Mod 生命周期管理**
  - 拖拽或选择 DX12 ZIP 安装包，按角色分组展示预览图、来源链接与 INI 热键表；
  - 写入 `d3dx.ini` 时自动将 `[Include]` 路径规范为 Windows 反斜杠 `\`（规避 `PathRemoveFileSpecW` 正斜杠截断导致的 `failed to read resource`）；
  - 启用 Mod 时自动识别同目录、同角色或共享 `TextureOverride` 目标哈希的冲突项并互斥停用，防止双配置爆模；
  - 通过 Project Bunny 命名管道支持运行中 F10 热重载与一键 `-use-d3d12` 启动游戏。
- **v3 门控体检与抓帧安全隔离模式**
  - 实时检测 `[DX12Gates] descriptor_native_palette_views` 与 `[System] reserve_direct_draw_slots`，并读取运行中游戏 `STAGE_GATES` 区分“配置文件状态”与“当前进程生效状态”；
  - 一键切换抓帧模式：开启时自动暂挂当前全部已启用 Mod（防止与全局描述符镜像冲突引发 `0x887a002b` 崩溃或污染原生抓帧）并置 `descriptor_native_palette_views = 0`、`reserve_direct_draw_slots = 0`、`hunting = 2`；关闭时恢复 v3 门控并智能合并还原之前暂挂的 Mod。
- **内置 GameBanana 浏览器、`PendingMods` 转换库与 `--profile` 隔离模式**
  - 通过 GameBanana API v11 检索并下载原版 DX11 Mod 至 `PendingMods/`（自动记录 `source-meta.json` 与 `preview.jpg`，导入后自动归档至「已导入归档」）；
  - 搭配内置 `port-dx12-mods` AI Skill 与 `pbmm.exe` CLI，实现“下载 DX11 原包 → 安全抓帧移植 → 打包 DX12 v3 ZIP → 一键导入并闭环队列状态”；
  - 支持 `--profile <name> [--reset-profile] [--isolated-skills]` 隔离配置档，方便录屏演示或干净测试。
- **双语界面与零本机路径硬编码（开箱可移植）**
  - 原生支持**简体中文 / English** 实时切换（默认跟随操作系统语言：非中文系统自动启用英文界面），可在设置页随时切换免重启；
  - 首次启动自动向 `%LOCALAPPDATA%\DX12ModManager\runtime.json` 登记本机安装路径，Skill 与脚本跨盘符/跨机器自动定位 `pbmm.exe`；
  - 设置页提供一键将 `pbmm.exe` 加入当前用户 `PATH`（免管理员权限）。

---

## 快速上手（普通用户）

> 详细图文步骤、安全抓帧与 AI 移植全流程、以及常见报错排查请见 **[完整使用说明文档](docs/USER_GUIDE.md)**。

1. 前往本仓库 [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) 下载 `ProjectBunny-ModManager-*-win-x64.zip` 并解压到任意英文路径（需系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)）；
2. 双击运行 **`ProjectBunnyModManager.exe`**（启动时会请求一次管理员权限，点「是」即可）；
3. 按初次启动引导选择《绝区零》游戏目录（包含 `ZenlessZoneZero.exe`），确认自动下载/安装 Project Bunny DX12 v3 运行时（`d3d12.dll` 与 `d3dx.ini`）；
4. 如需使用 AI 自动移植 DX11 Mod，在左侧 **「AI Skill 管理」** 一键安装内置 `port-dx12-mods` 技能，并在 **「设置与诊断」** 点击 **「加入用户 PATH」**。

---

## `pbmm.exe` CLI 常用命令

所有命令均支持 `--json` 输出结构化结果与标准退出码，供脚本与 AI Agent 直接调用：

```powershell
# 查看环境健康状态、v3 门控、运行 PID 与待转换队列统计
pbmm status --json

# Project Bunny DX12 运行时（d3d12.dll）检测 / 安装 / 卸载
pbmm runtime status --json
pbmm runtime install --online --json
pbmm runtime install --bundled --json
pbmm runtime uninstall --json

# 抓帧模式切换与纯命名管道原生抓帧（无需 C++ 源码仓库）
pbmm capture-mode status --json
pbmm capture-mode on --json
pbmm capture --json
pbmm capture-mode off --json

# Mod 安装、启停、修复 v3 门控、热重载与启动游戏
pbmm list --json
pbmm install <DX12-Mod.zip> --enable --json
pbmm enable <modId> --json
pbmm disable <modId> --json
pbmm uninstall <modId> --json
pbmm repair-v3 --json
pbmm reload --json
pbmm launch --json

# GameBanana 与 PendingMods 待转换队列
pbmm gb search "miyabi" --json
pbmm gb download 751770 --json
pbmm pending list --status pending --json
pbmm pending mark gb-751770 --status installed --output-zip <DX12.zip> --installed-id <modId> --json

# AI Skill 与用户 PATH
pbmm skill install-bundled port-dx12-mods --json
pbmm install-path --json
```

---

## 仓库结构

```text
├── ProjectBunnyModManager.sln
├── src/
│   ├── ProjectBunny.Core/     # d3dx.ini 解析、Mod 生命周期、运行时安装、管道通信、GameBanana 客户端
│   ├── ProjectBunny.App/      # .NET 8 WPF Fluent UI 桌面管理器
│   └── ProjectBunny.Cli/      # pbmm.exe 命令行工具
├── tests/
│   └── ProjectBunny.Core.Tests/  # xUnit 单元测试
└── bundled-skills/
    └── port-dx12-mods/        # 内置 DX11 -> DX12 v3 AI 移植技能与脚本
```

## 从源码构建

需要 **.NET 8 SDK**（Windows x64）：

```powershell
# 运行单元测试
dotnet test ProjectBunnyModManager.sln

# 发布 CLI 与桌面端到 publish/
dotnet publish src/ProjectBunny.Cli/ProjectBunny.Cli.csproj -c Release -o publish --no-self-contained
dotnet publish src/ProjectBunny.App/ProjectBunny.App.csproj -c Release -o publish --no-self-contained
```

---

## 致谢

- [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) — DX11 / DX12 Modding 底层加载框架
- [WPF-UI](https://github.com/lepoco/wpfui) & [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)
