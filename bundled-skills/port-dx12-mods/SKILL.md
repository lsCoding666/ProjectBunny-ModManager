---
name: port-dx12-mods
description: 将 Project Bunny 上的 DX11 角色 Mod 移植到 DX12（v3 NativePaletteViews 单次 PreSkin 标准），或排查已有 DX12 Mod 的几何、蒙皮、双配置叠加爆模、include 正斜杠资源读取失败、DXR 光追掉帧、1-bone/4-bone 崩溃、材质槽、热键、冷启动及 F10 问题。适用于需要关联抓帧、重建资源、性能基线验收或制作 DX12 安装 ZIP 的任务。
---

# DX11 到 DX12 角色 Mod 移植（v3 标准）

以目标游戏版本的 DX12 原生抓帧/指纹为准，以 **v3-Ceiling（`descriptor_native_palette_views = 1` + 单次 PreSkin）** 为默认移植标准。用原 Mod 的 INI 还原网格分段、材质与按键语义；各阶段产物放在工作目录，游戏目录只跑已选定的实机方案。

## 0. 分流判定（先自动，再 AI，明确边界）

收到一个 DX11 Mod 后，**不要立刻冷启动手工抓帧**，先按 v1.4.0 能力分流：

1. **优先免重启建档 + 一键自动转换**：
   - Mod 管理器内置 **66 角色 / 86 套官方皮肤指纹库**（含 `DX12 ↔ DX11 CRC32` 哈希桥接），常规模型/材质/热键/2D HSL 换色 Mod 可直接在管理器点击「一键自动转换并导入」。
   - 若目标角色或新皮肤尚未建档，优先使用运行时 **DX12 Live Skin Probe（免重启实时抓帧）**：游戏里切出目标角色，在管理器「角色指纹库」直接点击免重启建档即可同步采集 `IB ↔ VB ↔ CS` 与 `DX11` 桥接哈希，**无需重启游戏关闭 v3 门控**。
2. **需要 AI 介入的场景**：
   - 含复杂非标准自定义 HLSL（如物理裙摆解算、多级骨骼/顶点自定义 CS）；
   - 远古版本老 Mod 哈希严重过时，需人工比对网格拓扑与贴图；
   - 自动转换后实机出现局部错纹、面部阴影污染或特定菜单分支异常。
3. **当前暂不支持的边界**：
   - **纯 `RabbitFX` / `KatMatcapFX` 特效包**（依赖 DX11 `ShaderRegex` 注入 DXBC，DX12 暂无对应 DXIL 插件）。若模型 Mod 附带了此类调用，可正常移植模型与基础贴图，跳过 FX 段落即可。

## v3 架构硬性准则

1. **默认启用零全局追踪门控**。在 `d3dx.ini` 配置 `[DX12Gates] descriptor_native_palette_views = 1` 与 `[System] reserve_direct_draw_slots = 1`，消除全局逻辑描述符追踪开销。
2. **PreSkin 使用单次自定义蒙皮 CS，禁止 `handling = skip`**。每个独立顶点缓冲只声明 **1 份** `[TextureOverride_PreSkin_*]`（多个 IB 分段共享同一 VB 时严禁重复声明），通过 `cs_palette_srv_slot = 2`、`cs_preskin_palette_resource`、`cs_preskin_output_resource`、`cs_preskin_command_list` 零拷贝读取原生骨骼调色板，调用 `shaders/generic_lbs_skin_dx12.cso`（4-bone，Blend 步长 32 B）或 `shaders/generic_1bone_skin_dx12.cso`（1-bone，Blend 步长 4 B，含骨骼越界钳位）。**严禁**在 `[TextureOverride_PreSkin_*]` 上写 `handling = skip`——DXR 光追的 BLAS 会读取原生 `u0`，跳过原蒙皮会导致未初始化垃圾坐标使 BVH 耗时暴涨（+7 ms GPU）。
3. **瞬态计算输出缓冲必须池化复用**。凡每帧被 CS 全量覆盖的 `compute_scope = command_list` 输出缓冲（`*_SkinnedOut`、动态骨骼输出等），必须同时设置 `compute_full_write = 1`，避免每帧内核态重建资源卡顿。2D 烘焙/HSL 换色使用的无文件 `RWTexture2D` / `RWTexture2DArray` 依赖 v1.4.0+ 运行时的持久化 UAV 支持。
4. **`NativePaletteViews` 下的材质槽位、通道区分与局部高光回退**。v3 下无需 `deadbeef` 哨兵；常规绘制直接赋值 `ps-t3/4/5/6`。面部纯贴图覆盖（无几何替换，如妆容）须通过 `[ShaderOverride_*] filter_index` 按 `ps == ...` 区分主通道（`ps-t3`）与轮廓/阴影通道（`ps-t2`），防止污染阴影 LUT；单 Draw 内仅部分分段覆写高光槽（如 `ps-t7` 乳胶反射）时，声明空 `[Resource_OriginalT7]` 并在非乳胶分段执行 `ps-t7 = ref Resource_OriginalT7` 回退游戏原生 `t7`。 常规 3D 部位（Body/Hair/披风等）优先使用**排除法 `if ps != 2`**（仅过滤轮廓/阴影通道 `ShaderOverride_PS_CharOutline`）来绑定 `ps-t3/4/5/6`，避免战斗蓄力/特殊技/音擎特效切换全彩 PS 变体时漏写哈希导致贴图闪回原版；若因特殊场景必须采用全彩 PS 白名单，所有共享同材质布局（`t3` Diffuse / `t4` Normal / `t5` LightMap / `t6` MaterialMap）的部位必须**复用同一套已验证的全彩 `filter_index` 集合**，同时将阴影/LUT 等精简通道单独隔离（不可仅凭寄存器号盲配）。
5. **`d3dx.ini` 的 `[Include]` 必须使用反斜杠 `\`，且同角色严禁双挂 INI**。`d3d12.dll` 的 `PathRemoveFileSpecW` 不识别正斜杠 `/`，写 `/` 会把子目录 Mod 的 `sourceDir` 截断回游戏根目录并报 `failed to read resource`；同一角色若同时挂载旧版 `port.ini` 与 v3 `port_v2.ini`，两套 PreSkin/Draw 互抢会导致主体几何爆面。

## 工作步骤（AI 介入移植 / 深度排障）

1. **从待转换队列或本地包盘点原 Mod。** 先通过 `python -B scripts/pbmm_locate.py` 自动定位本机 `pbmm.exe`。若用户从 Mod 管理器下载了待转换 Mod，先调用 `& $pbmm pending list --status pending --json` 读取 `PendingMods` 队列及 `source-meta.json`，并用 `& $pbmm status --json` 核对游戏目录、v3 门控与运行状态。随后用 `scripts/port_audit.py report` 联合扫描包内所有 INI，盘点 `drawindexed` 分段、重叠条件分支、纯贴图覆盖段、条件变量、重复 `global`、Blend 步长（4B 1-bone / 32B 4-bone）及自定义 HLSL 依赖。
2. **获取 DX12 指纹与生产者映射（优先免重启 Live Skin Probe，兜底完整 FrameAnalysis）。**
   - **首选**：直接查阅 `references/profiles/`（或 `%LocalAppData%\DX12ModManager\profiles\`）已有指纹，或让用户在管理器点「免重启抓帧建档」获取 `IB`、`PreSkin t0/t1`、`CS hash` 与 `DX11` 哈希映射。
   - **仅当需要完整 `FrameAnalysis`（如排查贴图槽/多 Pass 轮廓/复杂自定义 CS）时**：先用 `& $pbmm capture-mode status --json` 检查状态，必要时调用 `& $pbmm capture-mode on --json`（冷启动门控，需征求用户同意重启游戏）→ `& $pbmm capture --json` → 抓帧完成后立即 `& $pbmm capture-mode off --json` 恢复满血 v3 性能。
   - 确认映射后用 `stage`（原位无损转 `r16_uint`）和 `generate`（按顶点流去重 PreSkin）生成 v3 单次 PreSkin 几何基线。
3. **先几何，后材质。** 分部位启用几何，核对步长、流长度、最大索引（超 `65535` 须用 `r32_uint`）、索引格式、输出容量（`array = 顶点数`）和 `dispatch = ceil(顶点数 / 64), 1, 1`。几何与动作正常后恢复材质贴图绑定；跨通道或贴墙出现错纹时，用 `scripts/compare_draws.py` 对照两帧。
4. **接入动态计算与热键。** 检查自定义计算（如物理裙摆、2D 变色）的骨骼/贴图输入、执行顺序及性能预算（复杂解算须优化至 `<0.5 ms`，并用 `compute_scope = command_list` + `compute_full_write = 1`）。合并多份 INI 时统一放入单份 `port_v2.ini`，杜绝 `[Constants]` 中重复 `global` 声明。
5. **功能、光追与性能联合验收。** 分项记录：冷启动、角色预览、**开启 DXR 光追**的大世界移动与转镜头、多角色同屏与来回切换（无双配置冲突、1-bone/4-bone 不崩溃）、相关战斗动作及双向 F10 重载（`pbmm reload --json`）。遇到设备丢失先用 `scripts/cold_trial.ps1` 归档日志与校验值，再逐部位隔离。
6. **交付可重建的版本并闭环队列状态。** 用 `scripts/pack_dx12.py`（传入 `--source-meta` 自动带入预览图与来源链接）生成 DX12 安装 ZIP 并核对包内引用；随后使用 `pbmm install <DX12.zip> --enable --json` 安装，并用 `pbmm pending mark <队列ID> --status converted|installed --output-zip <DX12.zip> --json` 回写 `PendingMods` 状态。

## 按任务读取

- [排障与案例](references/排障与案例.md)：覆盖 `include` 正斜杠 `failed to read resource`、同角色双 INI 叠加爆模、DXR 光追掉帧、1-bone 切人崩溃、`compute_full_write` 卡顿、面部 `filter_index` 与 `ps-t7` 回退、裙摆加速、贴墙淡出、设备丢失及 F10 排障。
- [内附脚本与交付](references/脚本与交付.md)：提供 v3 `d3dx.ini` 模板（反斜杠 `\` 规范）、脚本命令、通用蒙皮着色器、三套已验证角色（挽昼·艾尔达 / 林德薇恩 / 蕾米埃尔）v3 重建命令、MCP 抓帧前提及新版 .NET 管理器 / `pbmm.exe` CLI 与 `PendingMods` 协作命令。
