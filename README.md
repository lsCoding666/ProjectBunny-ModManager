# Project Bunny DX12 Mod Manager（绝区零）

**简体中文** | [English](README.en.md)

面向《绝区零》（Zenless Zone Zero, `-use-d3d12`）与 [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) 原生 2.0 / v3 单次 PreSkin 标准的桌面端 Mod 管理器、**Converter V4 图编译器**、CLI 工具（`pbmm.exe`）与配套 AI 移植技能包（`port-dx12-mods`）。

> 底层 DX12 注入加载器基于 [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) 及原生 2.0 / PreSkin 分支（[lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)）。
>
> 🚀 **核心亮点：内置全新 Converter V4 图编译器（默认启用）+ 68 角色 / 103 套官方皮肤 / 807 部位指纹库**，绝大部分 DX11 角色 Mod（含多变体合集、形态键变形、`MPhysics` 骨骼弹簧物理、`PB_DXIL_INLINE_V2` 像素级 1:1 实时 `ShaderRegex` 丝袜/材质内联、双通道薄纱镂空、4K 离屏 PBR 烘焙与 2D 交互菜单）均可**免抓帧、免 AI 一键自动转换并实时热重载生效**！
>
> 📖 **完整上手教程与常见问题请阅读：[使用说明文档（docs/USER_GUIDE.md）](docs/USER_GUIDE.md)** · **了解技术演进：[V3 vs V4 技术路线对比（docs/CONVERTER_V3_VS_V4.md）](docs/CONVERTER_V3_VS_V4.md)**

---

## 界面与实机效果预览

### 1. Converter V4 图编译 · 一键免 AI 自动转换中心（默认引擎）
![Converter V4 图编译引擎与待转换队列](docs/screenshots/convertv4.png)
> 支持顶部切换 **`引擎: V4 图编译（默认） / Auto / V3`**，一键导入本地 DX11 压缩包（`.zip` / `.7z` / `.rar`）或直接转换 GameBanana 下载队列，自动生成 `(DX12 v4)` 安装包、`.conversion-report.json` 转换报告并实时 F10 热重载；纯 DX11 特效包等边界场景自动清晰标注。

### 2. 实机 DX12 渲染效果（一键自动转换 · 耀嘉音 / 星见雅）
| 耀嘉音（免 AI 一键自动转换实机生效） | 星见雅 · General Miyabi |
| --- | --- |
| ![耀嘉音一键自动转换实机效果](docs/screenshots/17-ingame-astra-converted.jpg) | ![实机 DX12 v3 渲染效果](docs/screenshots/07-ingame-dx12-miyabi.jpg) |

### 3. 已安装 DX12 Mod（按角色分组、混搭部件、原版启动与 F10 热重载）
![已安装 DX12 Mod](docs/screenshots/01-installed-mods.jpg)

### 4. 角色皮肤指纹库 & 免重启极速探测建档（68 角色 · 103 官方皮肤 · 807 部位）
| 内置全量角色指纹库 & 在线更新 | 免重启极速探测建档（`Ctrl+Alt+F9`） |
| --- | --- |
| ![角色皮肤指纹库](docs/screenshots/15-character-profiles.jpg) | ![免重启极速探测建档](docs/screenshots/18-live-skin-probe.jpg) |

### 5. 待转换队列一键转换 & 已导入归档
| 待转换队列（一键自动转换 & 自动分流） | 已导入归档（自动归档与原包管理） |
| --- | --- |
| ![待转换队列](docs/screenshots/16-one-click-convert.jpg) | ![已导入归档](docs/screenshots/04-imported-archive.jpg) |

### 6. GameBanana Mod 浏览器（API 直连、角色筛选与 NSFW 模糊遮罩）
![GameBanana Mod 浏览器](docs/screenshots/02-gamebanana-browser.jpg)

### 7. 设置与 DX12 诊断（转换引擎切换、自动代理检测、免重启探针与门控体检）
![设置与 DX12 诊断](docs/screenshots/06-settings-diagnostics.jpg)

---

## 核心特性

- **全新 Converter V4 图编译器 × DX12 原生 2.0 运行时（默认开启，免 AI 一键自动转换）**
  - **强类型 INI AST + 跨文件符号消解**：彻底告别脆弱的行级正则，自动容错修复社区野生 INI 语法，完整支持多文件共享命名空间（含 `include = DISABLED*.ini` 拆分包）、中文标识符与早期 `merged.ini` 多变体异构顶点数合集包；
  - **HLSL 字节码反射 + 零售签名 SM6 预编译**：离线调用 `d3dcompiler_47` + `dxcompiler/dxil` 按纯数据流拓扑识别着色器语义（100% 免疫文件名混淆），自动串联形态键/表情变形 CS 与零拷贝 `raw40` 单次 PreSkin，并将 4K 离屏 MRT PBR 烘焙提升至 `[Present]` 按需脏缓存执行（`cache_on_iniparams = auto`，参数未变帧零 GPU 开销）；
  - **`ShaderRegex` 实时内联、物理与材质防错配**：主路径通过 **`PB_DXIL_INLINE_V2`**（16 槽 `space120` `ps_aux_slots` + 六锚点 SESE DXIL 内联，自动回退离屏 3 节点光学基烘焙）像素级 1:1 还原 DX11 `ShaderRegex` 丝袜/油光/边缘光与 RabbitFX 发光纹身协同；原生支持 **`MPhysics` 持久化状态骨骼弹簧物理**、双通道硬镂空 + 半透明薄纱、ZZZ 3.4+ `ps-t7` 14 层丝袜 `Texture2DArray` 替换及 `format == 10` 浮点漫反射守卫，自动重定位跨部位 `vs-cb1` 光腿子绘制与钳制单骨刚体越界权重；
  - **两级可选自动贴图压缩（默认 `Off`）**：设置页与 CLI 支持 `Off` / `Balanced`（4K 上限）/ `Compact`（面部 4K + 其余 3D 2K 非对称上限）——Tier 1 纯 C# 无损剥离 Mip-0，Tier 2 调度内置 `texconv.exe` 并行 GPU DirectCompute BC7 编码，硬豁免 2D UI、`cs-t*` 锁维与 16-bit 精密贴图并严格隔离 PNG sRGB/Linear 色彩空间；
  - **三档引擎切换 + 严格离线门禁**：支持 **V4 图编译（默认） / Auto 智能升级 / V3 经典** 实时切换，V4 产物自动带 `-v4` / `(DX12 v4)` 标识（覆盖安装自动平滑升级旧 `-v3` 目录并继承衣橱预设），每次转换输出 `.conversion-report.json` 并强制通过变量与替换 IB 完整性自检（`v3-missing-replacement-ib`），阻断坏包进游戏；
  - **配套 `d3d12.dll` 五大零热路径劣化原语（P1–P5）**：保持 `descriptor_native_palette_views = 1` 满血帧率的同时，原生支持图形管线 `Buffer<T>` SRV、`[Present]` 多渲染目标离屏烘焙、`Texture2DArray` 直驱替换、Compute 脏缓存与 Windows 11 SwapChain 生命周期保护。
- **内置 68 角色 / 103 官方皮肤 / 807 部位指纹库 & 免重启实时建档**
  - 内置全量角色皮肤指纹库与原生 `DX12 ↔ DX11` 哈希桥接，支持随时点击 **「在线更新指纹库」**；
  - 遇到新角色或新官方皮肤时，无需重启游戏关闭门控；在游戏内切出角色后按 **`Ctrl+Alt+F9`**（或点「免重启极速探测建档」）即可秒级提取纯净角色部件与 DX11 桥接哈希并覆盖入库；
  - 仅极少数无法自动处理的复杂包（如纯 DX11 外部特效或特殊物理脚本）才会标记为 **「需 AI 移植」** 并提供一键复制指令，无缝衔接内置 `port-dx12-mods` AI Skill。
- **ZZMI 核心渲染机制 DX12 原生对齐**
  - **TTLib 双阶段硬镂空 + 逐像素半透明材质**：通过 `d3d12.dll` Pass 末尾延迟绘制（`defer = end_render_pass`）与 `DX12ModManager\core\pb_core.ini` 共享着色器，原生还原薄纱、蕾丝、丝袜等半透明材质且无 DLSS 动态拖影；
  - **动态贴图槽位路由与共享兜底库**：对齐 ZZMI `SlotFix` 优先级，通过 `CommandList\PB\SetTextures` 精准区分面部主色/刘海阴影深度/身体描边与 2D/Array 槽位，自动补绑共享 `FlatNormalMap` / `EmptyGlowMap`；
  - **原生 `F6` 全局总开关 + 轻量 OSD 提示**：游戏内按 **`F6`** 可一键无闪烁切换原版与全部已启用 Mod（同步门控 PreSkin 杜绝炸模），并在画面角落弹出简短状态提示。
- **原版启动 & DX12 Mod 生命周期管理**
  - **「原版启动」**：一键暂存代理 `d3d12.dll` 还原纯净无 Mod 状态启动游戏（适合版本更新或排查原生问题），下次点「启动游戏」自动恢复加载器；
  - 拖拽 DX11 或 DX12 压缩包均可直接识别处理（DX11 包自动走 V4 转换导入），按角色分组展示预览图、来源链接、混搭部件与 INI 热键表；写入 `d3dx.ini` 强制使用 Windows 反斜杠 `\`，自动互斥停用同角色冲突项，并通过命名管道支持运行中 F10 热重载。
- **网络代理自动检测、运行时四件套部署与 `--profile` 隔离模式**
  - 默认启用 **「自动检测系统代理（推荐）」**，自动读取 Windows 系统代理并在运行中实时热切换（开关代理软件无需重启管理器）；
  - 自动检测并一键部署最新版 Project Bunny DX12 运行时组件（`d3d12.dll`、`dxcompiler.dll`、`dxil.dll`、`runtime-meta.json`、`texconv.exe` 及开源协议声明）与标准 `d3dx.ini`；
  - 内置 GameBanana API v11 浏览器（角色筛选、NSFW 模糊遮罩、MD5 校验与自动归档），原生支持**简体中文 / English** 双语切换与 `--profile <name> [--reset-profile] [--isolated-skills]` 隔离配置档。

---

## 快速上手（普通用户）

> 详细图文步骤、V4 引擎说明、免重启建档与常见报错排查请见 **[完整使用说明文档](docs/USER_GUIDE.md)**。

1. 前往本仓库 [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) 下载 `ProjectBunny-ModManager-*-win-x64.zip` 并解压到任意英文路径（需系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)）；
2. 双击运行 **`ProjectBunnyModManager.exe`**（启动时会请求一次管理员权限，点「是」即可）；
3. 按初次启动引导选择《绝区零》游戏目录（包含 `ZenlessZoneZero.exe`），确认自动安装最新版 Project Bunny DX12 运行时（`d3d12.dll` 四件套与 `d3dx.ini`）；
4. 在 **「GameBanana 浏览」** 下载 DX11 Mod（或在 **「下载与转换库」** 点击 **「+ 导入 DX11 压缩包...」** / 直接将 DX11 压缩包拖进窗口），确认顶部引擎为 **`V4 图编译`**，点一下 **「一键自动转换并导入」** 即可直接进游戏体验（运行中自动 F10 热重载生效）。

---

## `pbmm.exe` CLI 常用命令

所有命令均支持 `--json` 输出结构化结果与标准退出码，供脚本与 AI Agent 直接调用：

```powershell
# 查看环境健康状态、v3 门控、运行 PID 与待转换队列统计
pbmm status --json

# Converter V4 一键预检、自动转换并安装启用（支持 .zip / .7z / .rar / 目录 / PendingId 与可选贴图压缩）
pbmm convert check <dx11-mod.7z> --converter v4 --json
pbmm convert run <dx11-mod.7z> --converter v4 --texture-compression off --install --enable --json

# 启动 stdio MCP Server（供 AI Agent 直接调用，无需开启 GUI）
pbmm mcp

# 已装 Mod 离线诊断（含变量声明与替换 IB 完整性检查）与批量语料回归对账
pbmm diagnose <modId> --json
pbmm corpus-audit <modsDir> --compare-v3-v4 --json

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

更完整的构建、测试与排障说明见 [docs/BUILD.md](docs/BUILD.md)（[English](docs/BUILD.en.md)）。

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
