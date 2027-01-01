---
name: port-dx12-mods
description: 将 Project Bunny 上的 DX11 角色 Mod、2D UI/贴图包与全局功能工具（反虚化/隐藏 UID）移植或自动转换到《绝区零》DX12（Converter V4 图编译器 + v3 NativePaletteViews 单次 PreSkin 运行时标准），或排查已有 DX12 Mod 的几何、蒙皮、RabbitFX/TTLib/ShapeKeys、2D UI 静态/动态替换、ShaderFixes F9 残留屏蔽 ShaderRegex、双配置爆模、include 正斜杠、DXR 光追掉帧、1-bone/4-bone 崩溃、热键与 F10 问题。
---

# DX11 到 DX12 Mod 移植与排障（Converter V4 编译器 + v3 运行时标准）

以目标游戏版本的 DX12 原生抓帧/指纹为准，转换器侧以 **Converter V4 图编译器（`--converter v4`，默认引擎）+ 共享核心 `DX12ModManager\core\pb_core.ini`** 为首选管线，运行时侧以 **v3-Ceiling（`descriptor_native_palette_views = 1` + 单次 PreSkin）** 为满血运行标准。各阶段中间产物放在工作目录，游戏目录只安装已验证的方案。

## 0. 分流判定（先 V4 自动编译，再 AI 定制，明确边界）

收到一个 DX11 Mod 后，**不要立刻冷启动手工抓帧或手写 `port_v2.ini`**，先按 **v2.0+（Converter V4）** 能力分流：

1. **优先免重启建档 + Converter V4 一键自动转换（覆盖 95%+ 常规与进阶 Mod）**：
   - **3D 角色皮肤 Mod**：内置 **68 标准角色 / 103 套皮肤 / 807 部位指纹库**（含 `DX12 ↔ DX11 CRC32` 桥接与本地增量学习 `learned-dx11.json`）。Converter V4 基于 AST + `ModExecutionGraph` + HLSL/DXBC/DXIL 反射自动处理：
     - 多部位几何拼接（`generic_concat_*_vb40_dx12.cso`）、1-Bone/4-Bone 单次 PreSkin、**多寄存器 10+ 通道 `ShapeKeys` / `LiveMorph` 形态键动画（`generic_shapekey_*_dx12.cso`）**与 **`MPhysics` / 内置自动挂载 `KatJiggerPhysic` 持久化状态骨骼弹簧物理**；
     - **`PB_DXIL_INLINE_V2` 像素级 1:1 实时 DXIL `ShaderRegex` 内联**（16 槽 `space120` `ps_aux_slots` + 六锚点 SESE 拼接，覆盖各向异性油光丝袜、`ddx/ddy` 接缝边缘光及 RabbitFX 发光纹身协同；超 16 槽自动回退离屏 3 节点光学基烘焙）；
     - 共享 `pb_core.ini` 材质路由（`CommandList\PB\SetTextures`，含 `format == 10` 浮点漫反射守卫与 26 个 ZZZ 3.4 全局 PS 过滤器）、**原生 DX12 `KatMatcapFX` 三层湿身/油光/乳胶/丝袜 MatCap（`pb_kmc_apply.hlsl`，无需安装独立 `KatMatcapFX` 脚本包）**、**带模型 `RabbitFX`（`FXMap` 镂空透明 + `GlowMap` HDR 发光与 HSV/插值）**、**`TransparentTexLib`（`TTLib` 丝袜/薄纱遮罩合成）**；
     - **两级可选自动贴图压缩**（默认 `Off`，可选 `Balanced` / `Compact`，支持 CLI `--texture-compression`）：Tier 1 纯 C# 无损 Mip-0 剥离 + Tier 2 内置 `texconv.exe` GPU BC7 编码，硬豁免 2D UI、`cs-t*` 锁维与 16-bit 贴图并严格隔离 PNG sRGB/Linear 色彩空间；
     - **2D 自定义交互调色菜单**（`generic_draw_2d_dx12.hlsl`）与持久化 `RWTexture2D` HSL 实时换色，以及 **`pbmm mcp`** 无 GUI stdio MCP Server 接入；
     - 跨帧状态锁存（`TemporalLatchPass`）与不支持外部通知（`ShaderFixes\help.ini`）无损剪枝。
   - **UI / 2D 贴图包（`V4UiTexturePackageConverter`，自动归入 `"Utility"` / `功能工具（全局）` 分类）**：
     - **Tier-1 纯静态全局 UI 包**（按键图标、表情贴纸等无条件 `this = Resource...`）：无需注入任何 `ShaderRegex`，由 `d3d12.dll` 在 `NativePaletteViews = 1` 下通过 CPU Staging SRV 延迟回填零开销替换（自动兼容 DX11 `v0` `width * height` 截断哈希与分条 `PLACED_FOOTPRINT` 上传拼合）。
     - **Tier-2 动态条件 UI 主题包**（带热键开关、`[Present]` 状态机或 3D 角色在场探针 `$menu = 1` 的角色主题界面）：V4 自动将 DX11 角色 IB 探针重映射为 DX12 被动在场探针（免除与同角色 3D 皮肤 Mod 的冲突，并在 `IndependentDraw` 缓存命中时自动重放探针变量），同时注入像素着色器正则 `[ShaderRegex_PbUiSpritePs]`（匹配 `ps_6_0..ps_6_7` 首块输入签名含 `; COLOR ` 的全部 2D UI 像素着色器，检查 `ps-t0 / ps-t1 / ps-t2`）。
   - **新角色 / 新皮肤免重启建档**：若目标角色尚未建档，优先用 **DX12 Live Skin Probe**（`pbmm profile probe --character <id> --save --json` 或桌面端「免重启抓帧建档」），落盘至 `%LocalAppData%\DX12ModManager\profiles-local\`，**无需重启游戏关闭 `NativePaletteViews`**。
2. **需要 AI 手工介入的场景**：
   - 含非标准物理骨骼/布料解算 CS（如自定义裙摆刚体碰撞、特殊多 Pass 几何变形 Shader）；
   - 全局 SM6 `ShaderRegex` / DXIL IR 补丁开发（如通用反虚化 Bayer Dither 绕过、隐藏 UID 字库裁剪等全局 `"Utility"` 工具 Mod）；
   - 远古版本老 Mod 网格拓扑大改或自动转换后局部贴图/通道异常的深度诊断（修复应优先沉淀回 `Services/ConverterV4/` 或 `profiles/*.json`，而非手改单个已装 `port_v2.ini`）。
3. **当前暂不支持的边界**：
   - **无 3D 模型的纯独立 `KatMatcapFX` / 纯 `RabbitFX` 注入脚本包单独转换**（依赖 DX11 `ShaderRegex` 直接改写游戏原生 DXBC；注：**附带在 3D 角色 Mod 上的 `KatMatcapFX` 三层 MatCap、`KatJiggerPhysic` 胸臀弹簧物理与 `RabbitFX` 发光/镂空贴图均已由 V4 + `pb_core.ini` 原生支持，无需安装这些外部脚本包**）。

## 核心架构硬性准则（V4 编译器 + v3-Ceiling 运行时）

1. **默认启用零全局追踪门控与共享核心 `pb_core.ini`**。`d3dx.ini` 默认开启 `[DX12Gates] descriptor_native_palette_views = 1` 与 `[System] reserve_direct_draw_slots = 1`，并在 `[Include]` 挂载 `DX12ModManager\core\pb_core.ini`（统一持有唯一 `[ShaderRegex_ArmDrawChain] CheckTextureOverride = ib`、角色主色/轮廓 `ShaderOverride` `filter_index`、`CommandList\PB\SetTextures`、`TTLib` 与 `RabbitFX` 管线）。
2. **PreSkin 使用单次自定义蒙皮 CS，严禁 `handling = skip`**。每个独立顶点缓冲只声明 **1 份** `[TextureOverride_PreSkin_*]`（多 IB 分段共享同一 VB 时严禁重复声明），通过 `cs_palette_srv_slot = 2`、`cs_preskin_palette_resource`、`cs_preskin_output_resource`、`cs_preskin_command_list` 零拷贝读取原生骨骼调色板，按 `Blend` 步长调用 `generic_lbs_skin_dx12.cso`（32 B 4-bone）或 `generic_1bone_skin_dx12.cso`（4 B 1-bone，内置骨骼越界钳位）。**严禁**在 PreSkin 段写 `handling = skip`（否则 DXR 光追 BLAS 读到未初始化 `u0` 会导致 GPU 耗时暴涨 +7 ms）。
3. **瞬态计算输出缓冲必须池化复用**。凡每帧被 CS 全量覆盖的 `compute_scope = command_list` 输出缓冲（`*_SkinnedOut`、形态键中间缓冲、物理骨骼输出等），必须同时设置 `compute_full_write = 1`。
4. **材质槽位路由、面部通道隔离与局部高光回退**。
   - **V4 标准写法（挂载 `pb_core.ini` 时）**：3D 角色材质优先写入 `Resource\PB\Diffuse` / `NormalMap` / `LightMap` / `MaterialMap` 并顶层调用 `run = CommandList\PB\SetTextures`（必须在条件子分段 `if $var ... drawindexed` 之前顶层刷入，防止首段使用过期槽位）。
   - **独立移植写法（不依赖 `pb_core.ini` 时）**：常规部位用排除法 `if ps != 2` 过滤轮廓/阴影通道后直接写 `ps-t3/4/5/6`；面部纯贴图覆盖（如面妆）必须按 `filter_index` 区分主色/眼睛（`ps == 3` -> `ps-t3`，含远景面部 PS）与轮廓/阴影（`ps == 4` -> `ps-t2`），严禁无条件写 `ps-t3` 污染阴影 LUT；单 Draw 内局部覆写 `ps-t7`（乳胶反射）后需用空资源 `ps-t7 = ref Resource_OriginalT7` 恢复原生 `t7`。
5. **`[Include]` 反斜杠 `\` 规范、角色冲突互斥与全局 `"Utility"` 豁免**。
   - `d3dx.ini` 的 `[Include]` **必须全部使用反斜杠 `\`**（`PathRemoveFileSpecW` 不识别 `/`）。
   - 同一角色严禁同时挂载两套 3D 几何/材质 INI；但 **`category: "Utility"`（全局功能工具、UI 贴图包）及纯被动在场探针（仅写 `$var = 1` 不改几何/槽位的 `TextureOverride`）免除角色互斥冲突**，可与全部 3D 角色皮肤同时启用。
6. **严防 `ShaderFixes\` 下残留 `F9` 原版导出 `.bin` 屏蔽 `ShaderRegex`**。
   - 游戏内按 `F9` 整帧导出会在 `ShaderFixes\` 生成成对原版 `<hash>-<stage>.bin` + `.asm.txt`；若留在 `ShaderFixes\`，3DMigoto/Project Bunny 会将其视为手工覆盖（`explicitStages != 0`）并**静默屏蔽该着色器上的所有 `[ShaderRegex]`**（导致 UI 包、反虚化甚至 `pb_core.ini` 失效）。执行 `pbmm reload`、启用 Mod 或关闭抓帧模式时，管理器会自动无损归档此类 `F9` 残留至 `DX12ModManager\quarantine\f9-shader-dumps\`。

## 工作步骤（优先 V4 自动流水线 → 按需 AI 深度介入）

1. **在线拉取（可选）、定位 CLI、运行 Converter V4 转换与产物深度审计**：
   - 若用户给出 GameBanana 链接（`gamebanana.com/mods/<id>`），先请求 `https://gamebanana.com/apiv11/Mod/<id>/ProfilePage` 查看附件与依赖说明；遇到大文件单连接限速（`filecache*.gamebanana.com` 支持 `Accept-Ranges: bytes`）可用 12 线程 HTTP `Range` 分段并发下载并校验字节长度。
   - 通过 `python -B scripts/pbmm_locate.py` 定位 `pbmm.exe`，调用 `& $pbmm status --json` 核对游戏目录、v3 门控、`ShaderFixes\` 健康度与运行进程。
   - 先对目标压缩包/目录/`PendingMods` ID 执行 V4 预检与转换（仅评估可先 `--out <DX12.zip>` 不加 `--install --enable`）：
     ```powershell
     & $pbmm convert check <dx11.zip|dir|pendingId> --converter v4 --json
     & $pbmm convert run <dx11.zip|dir|pendingId> --converter v4 --out <DX12.zip> --json
     ```
   - **【必做】产物 `port_v2.ini` 语义抽检（严禁仅凭 `errorCount == 0` 盲信通过）**：解包检查生成的 `.conversion-report.json` 与 `port_v2.ini`，核对：① 多通道 `ShapeKey` 各槽位权重表达式与 `.buf` 是否一一对应无错位；② `MPhysics` / `KatJiggerPhysic` 的 `[CommandList_PreSkin_*]` 是否已消除 `vs-t0->*` 残留并绑定好 `Config/Centroids/HullLeg` `.buf`；③ `RWTexture2D` 烘焙、`KatMatcapFX`（`KMCMc1..3`）与条件面部/2D UI 分支是否完整。若发现编译器共性漏项，优先回到 `Services/ConverterV4/` 通用修复 + 补回归单测 + 重发 `pbmm.exe` 后重转。
2. **获取 DX12 指纹与生产者映射（优先免重启 Live Skin Probe，兜底完整 FrameAnalysis）**：
   - **首选**：查阅 `references/profiles/`（唯一上游源为仓库 `profiles/*.json`，本地新抓落盘于 `%LocalAppData%\DX12ModManager\profiles-local\`），或在线运行 `& $pbmm profile probe --character <id> --save --json` 免重启采集 `IB ↔ VB ↔ CS` 与 `DX11` 桥接哈希，随后重跑 `pbmm convert run --converter v4`。
   - **仅当排查复杂多 Pass 贴图槽或编写自定义 ShaderRegex / CS 时**：用 `& $pbmm capture-mode on --json`（提示用户重启游戏，禁止强杀进程）→ `& $pbmm capture --json` → 抓完立即 `& $pbmm capture-mode off --json`（自动恢复暂挂 Mod 并归档 `F9` 残留）。
3. **AI 手工定制 / 深度排障（仅针对 V4 未覆盖的非标 Mod）**：
   - 用 `scripts/port_audit.py report` 盘点原包 INI、分段、Blend 步长（4B 1-bone / 32B 4-bone）与自定义 HLSL；必要时用 `stage` + `generate` 生成单次 PreSkin 基线。
   - **先几何，后材质，再动态计算**：核对索引上限（`> 65535` 必须 `r32_uint`）、`compute_scope = command_list` + `compute_full_write = 1`、3D caller-PSO 禁裸 `SRC_ALPHA` 混合（防 DLSS/TAA 运动虚影）。
   - 若编写 SM6 DXIL `ShaderRegex`，需在无 `ILDN`/`ILDB` 调试段的零售版游戏 DXIL 上验证汇编通过，且确保不因混合 IA+Descriptor 目标误触发静态空模板缓存。
4. **功能、光追与多 Mod 共存联合验收**：
   - 覆盖：冷启动、角色界面（含动态 UI 主题包与 3D 皮肤同开）、**开启 DXR 光追**的大世界移动/战斗、切换到未打 Mod 角色（无 IB 碰撞串模、显存 LRU 正常回收）以及双向 `F10` 热重载（`& $pbmm reload --json`）与 `& $pbmm diagnose <modId> --json` 零错误校验。
5. **打包交付、队列状态闭环与（仅限按需）R2 云端外链分享**：
   - 手工移植包用 `scripts/pack_dx12.py`（全局功能/UI 包在 `dx12-mod.json` 标注 `"category": "Utility"`，从队列移植加 `--source-meta`）生成 DX12 ZIP；需要本机安装时调用 `& $pbmm install <DX12.zip> --enable --json` 并用 `& $pbmm pending mark <队列ID> --status installed --output-zip <DX12.zip> --json` 同步队列状态。
   - **R2 云存储上传与外链（严格按需触发）**：默认仅保留本地转换包并告知用户本地路径，**严禁未经要求自动上传**；**仅当用户明确要求上传到 R2（`projectbunny`）或生成外部下载直链时**，加载 `mod-report-triage` 技能并按其「附：独立转换包上传 R2 `projectbunny` 并签发 7 天下载外链」流程（`scripts/r2_share.py` + 单对象只读临时凭证）执行上传与 `HTTP 206` 校验。

## 按任务读取

- [排障与案例](references/排障与案例.md)：覆盖 `ShaderFixes\` `F9` 残留屏蔽 `ShaderRegex`、2D UI 静态/动态替换与 3D 皮肤共存、3D caller-PSO 裸 `SRC_ALPHA` 虚影、`include` 正斜杠、同角色双 INI 爆模、DXR 光追掉帧、1-bone 崩溃、面部 `filter_index` 与 `ps-t7` 回退等全量实机案例。
- [内附脚本与交付](references/脚本与交付.md)：提供 `d3dx.ini` + `pb_core.ini` 标准配置模板、全套内置通用 DX12 着色器清单（LBS / 1-Bone / ShapeKey / Concat / 2D UI）、Converter V4 CLI（`pbmm convert --converter v4`）、免重启探针建档与打包命令。
