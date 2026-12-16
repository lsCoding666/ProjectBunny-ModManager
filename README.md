# Project Bunny DX12 Mod Manager（绝区零）

**简体中文** | [English](README.en.md)

面向《绝区零》（Zenless Zone Zero, `-use-d3d12`）与 [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) v3 标准（`descriptor_native_palette_views = 1` + 单次 PreSkin）的桌面端 Mod 管理器、CLI 工具（`pbmm.exe`）与配套 AI 移植技能包（`port-dx12-mods`）。

> 底层 DX12 注入加载器基于 [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) 及 v3 PreSkin 分支（[lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)）。
>
> 📖 **完整上手教程与常见问题请阅读：[使用说明文档（docs/USER_GUIDE.md）](docs/USER_GUIDE.md)**

---

## 界面与实机效果预览

### 1. 实机 DX12 v3 渲染效果（一键自动转换 · 耀嘉音 / 星见雅）
| 耀嘉音（免 AI 一键自动转换实机生效） | 星见雅 · General Miyabi |
| --- | --- |
| ![耀嘉音一键自动转换实机效果](docs/screenshots/17-ingame-astra-converted.jpg) | ![实机 DX12 v3 渲染效果](docs/screenshots/07-ingame-dx12-miyabi.jpg) |

### 2. 已安装 DX12 Mod（按角色分组、混搭部件、原版启动与 F10 热重载）
![已安装 DX12 Mod](docs/screenshots/01-installed-mods.jpg)

### 3. 角色皮肤指纹库 & 免重启极速探测建档（66 角色 · 86 官方皮肤）
| 内置全量角色指纹库 & 在线更新 | 免重启极速探测建档（`Ctrl+Alt+F9`） |
| --- | --- |
| ![角色皮肤指纹库](docs/screenshots/15-character-profiles.jpg) | ![免重启极速探测建档](docs/screenshots/18-live-skin-probe.jpg) |

### 4. 下载与转换库（一键自动转换 / AI 移植分流 & 已导入归档）
| 待转换队列（一键自动转换 & 自动分流） | 已导入归档（自动归档与原包管理） |
| --- | --- |
| ![待转换队列](docs/screenshots/16-one-click-convert.jpg) | ![已导入归档](docs/screenshots/04-imported-archive.jpg) |

### 5. GameBanana Mod 浏览器（API 直连、角色筛选与 NSFW 模糊遮罩）
![GameBanana Mod 浏览器](docs/screenshots/02-gamebanana-browser.jpg)

### 6. 设置与 DX12 诊断（自动检测系统代理、免重启蒙皮探针提示与 v3 门控体检）
![设置与 DX12 诊断](docs/screenshots/06-settings-diagnostics.jpg)

---

## 核心特性

- **ZZMI 核心渲染机制 DX12 原生对齐（v1.7.0）**
  - **TTLib 逐像素半透明材质支持**：配套 `d3d12.dll` 通用 Pass 末尾延迟绘制（`defer = end_render_pass`）与 `DX12ModManager\core\pb_core.ini` 共享遮罩捕获/合成着色器，原生还原薄纱、蕾丝、丝袜等半透明材质；
  - **动态贴图槽位路由与共享兜底库**：通过 `CommandList\PB\SetTextures` 按纹理格式/尺寸/Mip 实时识别 Diffuse/NormalMap/LightMap/MaterialMap 槽位，自动补绑全局共享 `FlatNormalMap` / `EmptyGlowMap`，并支持多材质 IB `MaterialGroup` 精确继承防串台；
  - **原生 `F6` 全局总开关 + 轻量 OSD 提示**：游戏内按 **`F6`** 可一键无闪烁切换原版与全部已启用 Mod（同步门控 PreSkin 杜绝炸模），并在画面角落弹出简短状态提示；
  - **统一外部库适配器（`ExternalLibraryAdapter`）**：对 `ZZMI\SetTextures`、`TTL`、`RabbitFX`、旧版 `Shapekeys` 残留等外部库调用执行统一分级路由、安全降级与预检告警。
- **内置 66 角色 / 86 官方皮肤指纹库 & 一键免 AI 自动移植（v1.4.0+）**
  - 内置全量角色皮肤指纹库与原生 `DX12 ↔ DX11` 哈希桥接，支持随时点击 **「在线更新指纹库」**；
  - 四阶段模块化 DX11 → DX12 自动转换管线，常规模型、材质、热键菜单与 2D HSL 换色 Mod 在待转换队列中点一下 **「一键自动转换并导入」** 即可实机生效，**免抓帧、免 AI**；
  - 含复杂自定义 HLSL（如物理裙摆）的 Mod 自动标记为 **「需 AI 移植」** 并提供一键复制指令，无缝衔接内置 `port-dx12-mods` AI Skill；预检结果支持本地磁盘缓存，打开队列零卡顿。
- **免重启运行时蒙皮探针建档（Live Skin Probe）**
  - 遇到新角色或新官方皮肤时，无需重启游戏关闭 v3 门控；在游戏内切出角色后按 **`Ctrl+Alt+F9`**（或点「免重启极速探测建档」）即可秒级提取纯净角色部件与 DX11 桥接哈希并覆盖入库；
  - 保留传统冷启动安全隔离抓帧模式作为复杂多 Pass 深度排障兜底。
- **原版启动 & DX12 v3 Mod 生命周期管理**
  - 新增 **「原版启动」** 按钮：一键暂存代理 `d3d12.dll` 还原纯净无 Mod 状态启动游戏（适合版本更新或排查原生问题），下次点「启动游戏」自动恢复加载器；
  - 拖拽或选择 DX12 ZIP 安装包，按角色分组展示预览图、来源链接、混搭部件与 INI 热键表；写入 `d3dx.ini` 强制使用 Windows 反斜杠 `\`，自动互斥停用同角色冲突项，并通过命名管道支持运行中 F10 热重载。
- **网络代理自动检测与实时热切换**
  - 默认启用 **「自动检测系统代理（推荐）」**，自动读取 Windows 系统代理并在运行中实时生效（开关代理软件无需重启管理器），同时支持手动 HTTP / SOCKS5 代理、一键重新检测与连通性测试。
- **初次启动自动引导、`d3d12.dll` 四件套部署与 `--profile` 隔离模式**
  - 自动检测并一键部署最新版 Project Bunny DX12 v3 运行时（含 `d3d12.dll`、`dxcompiler.dll`、`dxil.dll`）与标准 `d3dx.ini`；
  - 内置 GameBanana API v11 浏览器（角色筛选、NSFW 模糊遮罩、MD5 校验与自动归档），支持 `--profile <name> [--reset-profile] [--isolated-skills]` 隔离配置档。
- **双语界面与零本机路径硬编码（开箱可移植）**
  - 原生支持**简体中文 / English** 实时切换（默认跟随操作系统语言），自动登记本机路径至 `%LOCALAPPDATA%\DX12ModManager\runtime.json`，并支持一键将 `pbmm.exe` 加入当前用户 `PATH`。

---

## 快速上手（普通用户）

> 详细图文步骤、安全抓帧与 AI 移植全流程、以及常见报错排查请见 **[完整使用说明文档](docs/USER_GUIDE.md)**。

1. 前往本仓库 [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) 下载 `ProjectBunny-ModManager-*-win-x64.zip` 并解压到任意英文路径（需系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)）；
2. 双击运行 **`ProjectBunnyModManager.exe`**（启动时会请求一次管理员权限，点「是」即可）；
3. 按初次启动引导选择《绝区零》游戏目录（包含 `ZenlessZoneZero.exe`），确认自动安装 Project Bunny DX12 v3 运行时（`d3d12.dll` 与 `d3dx.ini`）；
4. 在 **「GameBanana 浏览」** 下载喜欢的 DX11 Mod，切到 **「下载与转换库」** 点击 **「一键自动转换并导入」** 即可直接进游戏体验（仅含自定义 HLSL 等复杂 Mod 时，才需在 **「AI Skill 管理」** 安装 `port-dx12-mods` 并交给 AI 辅助移植）。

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
- [tonewright/overtone-releases](https://github.com/tonewright/overtone-releases) — 面向《鸣潮》的 Overtone 项目，其内置角色指纹库方案为本项目提供了核心设计思路
- [myparsleycat/XXMI-Libs-Package-Forked](https://github.com/myparsleycat/XXMI-Libs-Package-Forked) — 面向《鸣潮》与《绝区零》的 DX12 垫片与运行时方案，为本项目提供了运行时蒙皮自动探测、DX11↔DX12 哈希桥接与静态 DXIL 反射的核心设计灵感
- [annesixed-commits/XXMI-Libs-Package-Forked](https://github.com/annesixed-commits/XXMI-Libs-Package-Forked) — 针对《绝区零》DX12 的专项性能调优参考与帧率对比基线
- [SpectrumQT/XXMI-Libs-Package](https://github.com/SpectrumQT/XXMI-Libs-Package) & [bo3b/3Dmigoto](https://github.com/bo3b/3Dmigoto) — 3DMigoto / XXMI / ZZMI 生态规范与配置格式标准
- [WPF-UI](https://github.com/lepoco/wpfui) & [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) — .NET 桌面端 Fluent UI 与 MVVM 框架

---

## 开源协议

- **Project Bunny DX12 Mod Manager（本仓库源码）**：采用 [MIT License](LICENSE) 开源。
- **随发布包聚合分发的运行时组件**：
  - `runtime/d3d12.dll` 基于 [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) 修改编译，遵循 **GPL-3.0** 协议，完整修改版源码公开于 [lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)（随包附带 `LICENSE.txt`）。
  - `runtime/dxcompiler.dll` 与 `runtime/dxil.dll` 来自 Microsoft DirectX Shader Compiler，遵循 **University of Illinois/NCSA Open Source License**（随包附带 `dxc-LICENSE.TXT`）。
