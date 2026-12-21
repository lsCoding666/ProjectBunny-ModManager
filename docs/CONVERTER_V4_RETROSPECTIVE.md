# 复盘：Project Bunny DX12 原生 2.0 与 Converter V4 图编译器架构改动及实机排障总结（2026-12-21）

> **关联架构与进度文档**：
> - `D:\ProjectBunny-Test\ModManager\docs\CONVERTER_V4_ARCHITECTURE.md`
> - `D:\ProjectBunny-Test\ModManager\docs\CONVERTER_V4_PROGRESS.md`
> - `D:\ProjectBunny-Test\docs\Mod移植\复盘-Eldreda-NightVine-v4.2-DX12移植与转换器踩坑经验-20261220.md`
>
> **覆盖仓库与分支**：
> - **DX12 运行时（`d3d12.dll`）**：`D:\ProjectBunny-preskin-pr`（分支 `dx12-main`，基于上游 `v1.3.46` / `43f3be0`，共 18 个文件改动，`+1,705 / -77` 行）
> - **Mod 管理器与转换器（`ProjectBunnyModManager` / `pbmm`）**：`D:\ProjectBunny-Test\ModManager`（分支 `v4`，基于 `v1.12.1` / `a5a5676`，新增 `ConverterV4` 编译器 19 个源文件与 4 个 `raw40` 蒙皮着色器，修改 27 个既有核心/CLI/WPF/指纹文件）
>
> **实机验证代表样本**：
> 1. `Eldreda Sunbringer Night Vine full ver 4.2.zip`（超复杂混淆多着色器 Mod：5-MRT 4096×4096 PBR 烘焙、形态键 CS、双通道镂空+半透明薄纱 `ShaderRegex`、14 层丝袜 `Texture2DArray`、单骨刚体双角、面部换妆与 2D 交互菜单）
> 2. `朱鸳-清凉尻-Hazeker.7z`（ZZZ 1.0 早期 `merged.ini` 11 变体异构顶点数合集包）
> 3. `艾莲-嗨丝JK.7z`（多文件同命名空间 `namespace = ellen_jk` + `[Include] include = DISABLEDellen_res0.ini` 跨文件无限定名引用 IB 缓冲的拆分包）
> 4. `艾莲-歌手服-有些差分会顶点错误.7z`（跨部位借用 `copy vb0` + `copy vs-cb1` 光腿子绘制与旧版 `EmptyGlowMap` 冲突 ZZZ 3.4 `ps-t7` `Texture2DArray` 丝袜 LUT 的多差分换装包）

## 1. 架构演进概览：从 V3 正则管线到 V4 执行图编译器

V3 转换器面向标准 XXMI/ZZMI 静态网格与简单条件贴图包设计，依靠行级正则处理控制流，遇到自定义 HLSL 着色器、跨节 `ShaderRegex` 注入或复杂间接 `CommandList` 时只能阻断并回退人工介入。V4 在保持与 V3 并存（支持 `V4` / `Auto` / `V3` 三档切换）的前提下，将转换管线重构为五阶段图编译器，并配套补齐 `d3d12.dll` 五项零热路径劣化原生原语（P1–P5）：

| 阶段 | 核心模块 | 关键技术机制 |
| :--- | :--- | :--- |
| **1. 容错语法树与符号消解** | `ConverterV4/Ast/`（`IniParser`、`IniExprParser`、`NamespaceResolver`） | 手写递归下降解析器容错恢复野生 INI 语法（孤立 `elif` 提权、未闭合 `if` 自动补齐、空参绘制剔除）；两遍符号表消解跨文件共享/跨命名空间引用、中文 Unicode 标识符、段内 `local $var` 局部遮罩及多无命名空间 INI 同名资源隔离。 |
| **2. 双编译器字节码反射** | `ConverterV4/Reflection/`（`D3dCompilerInterop`、`DxcCompilerInterop`、`HlslSemanticClassifier`） | 内存调用 `d3dcompiler_47.dll` 提取 SRV/UAV/CB 槽位与线程组维度，调用 `dxcompiler.dll` + `dxil.dll` 编译并校验零售签名 SM6 DXIL；按纯数据流拓扑将 HLSL 划分为 8 类语义，完全免疫文件名混淆。 |
| **3. 契约匹配与执行图优化** | `ConverterV4/Contracts/` + `ConverterV4/Graph/`（`ModExecutionGraph` 等 5 个 Pass） | 识别五类 `ShaderRegex` 意图；提升自闭环 MRT 离屏烘焙至 `[Present]`；串联 `VertexMorphCompute` 与 `generic_*_skin_raw40_dx12.cso` 零拷贝蒙皮；剥离 `GS` / 引擎 `cb0/cb1` 耦合死段；将单帧清零脉冲改写为时间窗口防抖锁存。 |
| **4. 代码生成与离线门禁** | `ConverterV4/Emit/`（`V4IniCodeGenerator`）+ `PortIniValidator` | 输出 `port_v2.ini`、签名 `v4_*.cso` 与 `.conversion-report.json`，强制执行 `ModDiagnosticService`、`PortIniValidator(strictVariables: true)`（含替换 `IB` 缺失拦截 `v3-missing-replacement-ib`）与 `PreSkin` / `IB` 独立非空守卫。 |
| **5. 桌面端与 CLI 双端集成** | `ProjectBunny.App` + `ProjectBunny.Cli` | WPF 管理器支持持久化 `ConverterEngineMode`（`PendingMods` 顶部工具栏与“设置与诊断”双向同步），覆盖拖拽导入、安装转换、预检队列与详情诊断弹窗 4 个入口；CLI 支持 `--converter v4` 与 `corpus-audit --compare-v3-v4`。 |

## 2. 实机联调暴露的 10 类核心问题与通用修复机制

所有实机缺陷均在 `d3d12.dll` 运行时、`ConverterV4` / `V3ScheduleEmitter` 编译器或 `pb_core.ini` 核心模板层实施通用修复，严禁针对单个已安装 Mod 手改 `port_v2.ini`。

### 2.1 Windows 11 SwapChain 弱指针生命周期导致启动崩溃（`D3D12Core.dll+0x40c33`）

- **故障现象**：挂载新版 `d3d12.dll` 启动游戏创建交换链后台缓冲时触发 `D3D12Core.dll+0x40c33` 访问违例崩溃。
- **底层根因**：Windows 11 `dxgi.dll`（`CDXGISwapChainBuffer`）调用 `CreateSharedResource` 并传入 `pLifetimeTracker` 创建 SwapChain 后台缓冲后，会立即释放自身持有的 COM 引用，仅保存一个无引用计数的 `ID3D12DeviceChild*` 弱指针，完全依赖 `ID3D12LifetimeTracker` 在 `DestroyOwnedObject` 之前维持底层资源存活。当 `DeviceWrapper::TryWrapResource` 包装该资源后，外层 `ResourceWrapper` 在 DXGI 释放临时引用时提前析构，连带销毁底层资源，导致后续 `CreateSharedHandle` / `GetBuffer` 解引用悬垂指针。
- **通用修复**（`DX12DeviceWrapper.h`、`DX12PipelineWrappers.h`、`parity_tests_g.cpp`）：
  - 在 `LifetimeTrackerWrapper` 中维护 `mOwnedWrappers` 生命周期表；凡带 `pLifetimeTracker` 创建并被包装的资源，同步调用 `TrackOwnedWrapper` 持有外层 `ResourceWrapper` 引用；
  - 仅在 `LifetimeTrackerWrapper::DestroyOwnedObject` 或 `~LifetimeTrackerWrapper` 时释放对应包装对象，与 Windows 11 DXGI 生命周期契约严格对齐，并新增 WARP 回归用例覆盖该路径。

### 2.2 3D 绘制内联 5-MRT 离屏烘焙与高寄存器死 SRV 导致躯干全黑

- **故障现象**：`Night Vine v4.2` 2D 菜单恢复正常后，角色身体与服装材质整体呈纯黑。
- **底层根因**：
  1. 原 DX11 Mod 在 3D Draw 期间触发 `CustomShader028`（4096×4096 5-MRT 实时 PBR 贴图烘焙，生成 `Resource101..105`），DX12 3D RenderPass 内无法直接切出执行大尺寸多目标烘焙且缺少脏缓存；
  2. 剥离仅适用于 DX11 SM5.0 DXBC 汇编的 `ShaderRegex` 注入段后，3D `CommandList` 中仍残留为其配套的高槽位（`ps-t30+`）SRV 绑定，干扰原生 DirectDraw 描述符快速路径。
- **通用修复**（`OffscreenBakeBuilder.cs`、`UnsupportedEffectPruner.cs`）：
  - 自动识别 `SelfContainedOffscreenBake`（`VS+PS`），预编译为签名 SM6 `.cso` 并注入 `cache_on_iniparams = auto`，将其调用链安全提升至 `[Present]` 按需脏执行；同时通过跨别名消费者活性分析自动裁减无消费者的多级 Mip 死目标（如 `CustomShader029` 与 `Resource101M*..104M*`）；
  - 在剥离不可移植 `ShaderRegex` 时，同步清理 3D 绘制路径中无主的高寄存器死 SRV 绑定。

### 2.3 局部子部件替换导致未覆盖的原版子区间几何丢失（前额刘海消失）

- **故障现象**：`Night Vine v4.2` 仅替换了 `Legs`（实为长发部件 `baf88643`）的 `LegsA`（`0..33363`），未替换 `LegsB`（`33363..40407` 前额刘海），转换后前额刘海直接消失。
- **底层根因**：当同一 `dx12IbHash` 包含多个子区间（`Part.Ranges`）而 Mod 仅覆盖其中部分子区间时，若该部件启用了 `PreSkin` 输出重定向或未对未覆盖子区间显式保留原版绘制，未覆盖子部件会因顶点流与原版索引失配而丢失。
- **通用修复**（`V3ScheduleEmitter.cs`）：对多子区间部件自动比对 `Part.Ranges` 与已匹配 `MatchedDraws`，为未被 Mod 覆盖的子区间自动生成 `[TextureOverride_<Part>_<Subpart>_VanillaSubpart]` 原版保护节，确保未改动的子部件（如原版刘海、配饰子段）原样正常渲染。

### 2.4 双通道镂空 + 半透明薄纱降维缺失导致胸口布条不透明与 DLSS 动态残影

- **故障现象**：`Night Vine v4.2` 胸口两条垂带本应为蕾丝边缘硬镂空 + 布面半透明薄纱，实机表现为完全不透明黑布，且角色移动或转动视角时在 DLSS/TAA 下拖出严重残影。
- **底层根因**：原 Mod 通过 `[CommandList071]` 驱动两组共享同一网格的 `CustomShader` + `ShaderRegex`（一组绑定不透明参数缓冲写深度与运动矢量，另一组绑定 `alpha = 0.57` 参数缓冲画半透明薄纱）。若简单合并为普通半透明混合并关闭深度/运动矢量写入，会导致背景运动矢量穿透布条产生 DLSS 拖影；若仅按单一镂空贴图处理，则会丢失布面 `0.57` 半透明薄纱质感。
- **通用修复**（`ShaderRegexIntentMatcher.cs`、`UnsupportedEffectPruner.cs`、`V3ScheduleEmitter.cs`、`Dx12ModService.cs`、`PortIniValidator.cs`）：
  - 在 V4 意图匹配器中识别双 `CustomShader` 常量参数缓冲驱动的“实心硬镂空 + 薄纱半透明”复合模式，提取实心镂空贴图（`Resource\PB\TTLCutoutTex`）、薄纱遮罩贴图（`Resource\PB\TTLMaskTex`、反相标志 `ttl_mask_invert`）及薄纱透明度（`$\PB\ttl_alpha = 0.57`），置位 `$\PB\ttl_split_sheer = 1`；
  - 在 `pb_core.ini` 的 `[CommandListTTLDraw]` 中实现双阶段管线：主渲染阶段对实心区域执行硬镂空并完整写入深度与 GBuffer/运动矢量（彻底根除 DLSS 残影），同时通过 `defer = end_render_pass` 模板标记（`stencil_ref = 64`）在当前 RenderPass 末尾对薄纱区域执行无重影 Alpha 混合。

### 2.5 抓帧 `log.jsonl` 未提取 `cs-t2` 骨骼数与紧凑蒙皮越界导致双角塌缩至原点

- **故障现象**：点击 `Night Vine v4.2` 主菜单第 1 个“角”图标时，UI 图标三档明暗状态切换正常，但头顶始终无任何角模型（恶魔角与原版角均不显示）。
- **底层根因**：
  1. `FrameProfileExtractorService.ExtractFromCaptureDirectory` 解析 `log.jsonl` 时未读取 `compute_cbv_srv_uav` 中 `reg = 2`（骨骼矩阵调色板 SRV）的 `num_elements`，导致从抓帧目录生成的 `eldreda.json` 单骨刚体部位 `角`（`cs_hash = 943a90d03368f560`, `blendStride = 4`）的 `boneCount` 为 `null`；
  2. 原 DX11 Mod 导出的 8 字节紧凑缓冲 `b006.buf` 全部 `7,205` 个顶点均为旧导出器格式 `[w0 = 0.0f, bone = 1u]`。因 `liveBoneCount` 为 `null`，`Dx11AssetUpgrader.UpgradeCompactBlendTo32` 将其升级为 `[w0 = 1.0f, i0 = 1u]`；而实机 `Resource_角_LivePalette` 仅有 1 个矩阵（索引 `0`），GPU 读取越界槽位 `LivePalette[1]` 返回零矩阵，导致 `7,205` 个顶点全部塌缩至 `(0, 0, 0)`。
- **通用修复**（`FrameProfileExtractorService.cs`、`Dx11AssetUpgrader.cs`、`profiles/*.json`）：
  - `ExtractFromCaptureDirectory` 自动从 `cs-t2` 提取 `BoneCount`、从 `cs-t0` 提取 `OriginalVertexCount`；
  - `UpgradeCompactBlendTo32` 对 8 字节（无论 `w0` 是否为零）与 16 字节紧凑缓冲统一执行 `boneIndex >= liveBoneCount` 越界钳制与权重重归一化；
  - 核对实测网格缓冲并补齐 `eldreda.json`（`角`、`眉毛`）、`lindverne.json`、`remielle.json`、`robin.json` 中缺失的 `boneCount`。

### 2.6 面部 `ps-t5` 刘海阴影深度图被误判为描边通道导致眼妆切换失效

- **故障现象**：点击 `Night Vine v4.2` 子菜单右下角眼睛图标时，图标正常点亮（`$v195 = 1`），`[TextureOverride_Face_FaceC_6Draw]` 正常触发，但角色眼妆无任何变化。
- **底层根因**：绝区零面部主色/眼口像素着色器（`filter_index = 3`，如 `2be89314d8642787`、`6edb4566066ba8fb`、`3725225f05757e50`）在 `ps-t3` 绑定面部主色贴图、`ps-t4` 绑定 `R16G16B16A16_FLOAT`（`format == 10`，`256×256` 或 `128×128`）面部法线贴图，而在 **`ps-t5` 绑定 `R16_TYPELESS`（`format == 53`）刘海投射阴影深度图**。旧版 `pb_core.ini` 的 `[CommandListSetTextures]` 将 `elif ps-t5->format == 53` 放在了 `ps == 3` 判定之前，导致面部主色绘制被拦截误判为描边 Pass（`$pb_is_outline_pass = 1`），把妆容贴图错误绑到 `ps-t2` 而未替换 `ps-t3`。
- **通用修复**（`Dx12ModService.cs`、`V3ScheduleEmitter.cs`、`V4IniCodeGenerator.cs`）：
  - 对齐 ZZMI `SlotFix.ini` 优先级重写 `Dx12ModService.EnsureSharedCoreFiles` 中的 `[CommandListSetTextures]`：将 `elif ps == 3` 与动态面部主色识别 `elif ps-t3->width > 0 && ps-t4->format == 10 && (ps-t4->height == 256 || ps-t4->height == 128)` 提升至 `ps-t4/t5` 深度图描边分支之前；
  - 为 `ps-t5` 深度描边判定增加 `ps-t4->format != 28 && ps-t4->format != 10` 法线排除保护，并补充 `ps-t4->width == 0 && ps-t2->format == 99` 动态面部描边兜底；
  - 为所有共享 `[ShaderOverride_PS_*]` 节自动注入 `allow_duplicate_hash = true`，消除多角色 Mod 并存时的重复哈希冲突告警。

### 2.7 `merged.ini` 多变体间接 `CommandList` 被误提顶层单 `vb0` 导致网格炸裂

- **故障现象**：导入早期 11 变体合集包 `朱鸳-清凉尻-Hazeker.7z`（默认 `$swapvar = 5`）后，角色头部与武器正常，但整个躯干炸成碎三角面且贴图错乱。
- **底层根因**：该包通过 `[TextureOverrideZhuYuanBodyPosition]` 调用 `run = CommandListZhuYuanBodyPosition`，按 `$swapvar == 0..10` 切换 11 组不同顶点数的 `(vb0, vb2)`（如 `$swapvar = 0` 为 `27,900` 顶点，默认 `$swapvar = 5` 为 `25,486` 顶点）。V4 的 `PreSkinChainBuilder` 在扫描非形态键间接 `CommandList` 时，误将首个候选 `ResourceZhuYuanBodyPosition.0` 无条件注入顶层 `[TextureOverride]`，导致 `Dx11ModFrontend` 判定顶层已有 `vb0/vb2` 而跳过 `CommandList` 内联，仅生成了第 1 变体的 `27,900` 顶点蒙皮缓冲；而 `IB` 与 `Texcoord (vb1)` 仍按 `$swapvar = 5` 绑定 `25,486` 顶点数据，造成跨变体顶点流错配。
- **通用修复**（`PreSkinChainBuilder.cs`、`Dx11ModFrontend.cs`）：
  - `PreSkinChainBuilder` 改为遍历间接 `CommandList` 内全部分支的 `(vb0, vb1, vb2)` 逐一推导缺失步幅（`stride`），严禁向多候选或含 `if/elif` 条件分支的 `CommandList` 注入顶层无条件 `vb0/vb2`；
  - `Dx11ModFrontend` 将间接 `CommandList` 内联条件放宽为 `vb0` 或 `vb2` 任一缺失即可内联，完整保留 `merged.ini` 全部 `VbVariantPair` 多变体 `PreSkin` 蒙皮调度。

### 2.8 跨文件共享命名空间（`include = DISABLED*.ini`）无限定名 IB 资源未消解导致原版 IB 错配爆面

- **故障现象**：导入 `艾莲-嗨丝JK.7z`（转换产物 `ellen-joe-jk-f53355-v3`）后，艾莲仅未替换的面部（`Face` `34feb859`）渲染正常，头发、双腿、鞋子、JK 上衣、裙摆与双手全部炸成碎裂三角面且 UV 贴图错乱。
- **底层根因**：
  1. 源 DX11 Mod 采用多文件同命名空间拆分：`ellen.ini` 声明 `namespace = ellen_jk`，通过 `[Include] include = DISABLEDellen_res0.ini` 引入绘制子文件，并在 `ellen.ini` 中定义 `[ResourceellenhairAIB]`（`ellenhairA.ib`）与 `[Resourceellenbody_upAIB]`（`ellenbody_upA.ib`）；而 `DISABLEDellen_res0.ini` 同样声明 `namespace = ellen_jk`，仅在本文件内定义贴图 `[Resource*]`，并在 `[TextureOverrideellenhairA]` / `[TextureOverrideellenbody_upA]` 中以同命名空间无限定名直接绑定 `ib = ResourceellenhairAIB` 与 `ib = Resourceellenbody_upAIB`；
  2. `NamespaceResolver.ResolveAndFlatten` 原先仅按单个物理 `.ini` 文件下标（`localSymbolsByDoc[docIdx]`）查找无限定名符号，未聚合共享同一 `effectiveNamespaces`（`ellen_jk`）的兄弟 `.ini` 符号表。导致 `ellen.ini` 中的 IB 资源被重命名为 `[Resource_ns_ellen_jk_ellenhairAIB]` / `[Resource_ns_ellen_jk_ellenbody_upAIB]`，而 `DISABLEDellen_res0.ini` 中的 `ib = ResourceellenhairAIB` / `ib = Resourceellenbody_upAIB` 未被同步重写；下游 `V3ScheduleEmitter` 因查不到未重写的资源名，未拷出 `.ib` 文件且静默丢弃了 `ib = ...` 语句，致使实机使用原版艾莲 `24,321 / 41,160` 索引的 `IB` 去索引 Mod 自定义的 `5,246 / 4,684` 顶点网格；
  3. `V4ConverterService` 原先使用 `diag.IsV3PreSkin || Regex.IsMatch(..., "ib =")`（逻辑或）校验 3D 网格替换，因 `PreSkin` 已生成（`IsV3PreSkin == true`）而短路放行，未能拦截替换 `IB` 丢失的损坏产物。
- **通用修复**（`NamespaceResolver.cs`、`PortIniValidator.cs`、`V4ConverterService.cs`）：
  - `NamespaceResolver.ResolveAndFlatten` 新增按 `effectiveNamespaces` 聚合的命名空间级符号表 `symbolsByNamespace`：凡多个 `.ini` 声明同一 `namespace = <ns>`（含自身未声明任何 `[Resource*]` 仅含 `[TextureOverride*]` 的拆分子文件），其无限定名 `$var`、`Resource*`、`CommandList*`、`CustomShader*` 统一在共享命名空间作用域内完整消解；同时补齐 `[Constants]` 内无 `global` 前缀的 `persist $var` 识别、段内 `local $var` 局部遮罩保护及同命名空间跨文件 `[Key_ns_*]` 去重；
  - `PortIniValidator.Validate` 新增 `v3-missing-replacement-ib`（`error` 级）静态编译规则：凡 3D 绘制段设置了 `handling = skip`、替换了自定义 `vb1/vb2` 且显式 `drawindexed` 绘制上界异于原版区间，但直接与传递调用链均未绑定非空 `ib =` 时直接报错阻断（对既有已装损坏包运行 `pbmm diagnose` 同样可精准检出）；
  - `V4ConverterService.ConvertToDx12Zip` 将网格替换门禁拆分为 `expectsPreSkin` 与 `expectsReplacementIb` 双重独立校验，源绘制绑定了非空替换 `IB` 时产物必须实际产出非空 `ib =`。

### 2.9 V4 剪枝器误删跨部位 `vs-cb1` 交换标记导致借用光腿按错误根节点矩阵上移穿模

- **故障现象**：`艾莲-歌手服-有些差分会顶点错误.7z` 在光腿状态（`$legs = 1`）下，整双大腿与臀部模型向上偏移约 14 cm 刺穿腰封与百褶裙腰线。
- **底层根因**：原 DX11 Mod 在 `[TextureOverrideEllenHairA]` 中捕获 `ResourceEllenLegsVB = copy vb0` 与 `ResourceEllenLegsCB1 = copy vs-cb1 unless_null`（`Hair` 渲染器世界矩阵平移 `Y = 0.8674`），并在 `[TextureOverrideEllenBodyA]`（`Body` 渲染器世界矩阵平移 `Y = 1.0049`）中绑定 `vs-cb1 = ResourceEllenLegsCB1` 绘制光腿子段。V4 的 `UnsupportedEffectPruner` 原先无差别剥离了 `[TextureOverride*]` 内全部 `vs-cb1` 捕获与恢复语句，导致下游 `V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws` 看不到 `vs-cb1` 跨部位借用信号而退化走 `so0MergePlan`（`generic_concat_gather_vb40_dx12.cso`），在 `BodyA` 绘制调用中使用 `Body` 的 `vs-cb1` 变换 `Hair` 的腿部顶点。
- **通用修复**（`UnsupportedEffectPruner.cs`）：新增 `CollectCrossPartVsCb1RelocationAliases`——凡在 `[TextureOverride*]` 中成对出现 `ResourceX = copy/ref vs-cb1` 与 `vs-cb1 = ResourceX`（且未被用于 `ResourceX->Size` 属性探测或自定义着色器 SRV 输入）的跨部位根节点矩阵交换别名，在 `UnsupportedEffectPruner` 阶段完整保留，交由 `V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws` 将借用子绘制迁回生产者部件（`HairA`）原生 `vs-cb1` Pass 执行并由 `TranslateDrawBody` 清理残余 `vs-cb1` 语句（同时省去 12.8 万顶点的跨部位合并缓冲与 11 MB 显存）。

### 2.10 `pb_core.ini` 未探测 `ps-t7` 维度将 2D `EmptyGlowMap` 绑入 ZZZ 3.4 丝袜 `Texture2DArray` 导致黑丝全黑，以及 V4 产物 `-v4` 命名标识升级

- **故障现象**：
  1. `艾莲-歌手服-有些差分会顶点错误.7z` 切换至黑丝状态（按 `F` 切 `$legs = 3`）时，双腿呈死黑无任何高光与透肉层次，同时 `pb_pipe_diag.py diag` 显示 `indep_cache.blocked = 584`；
  2. 使用 V4 引擎转换安装的 Mod 目录 ID 与显示名称仍携带 `-v3` / `(DX12 v3)` 后缀。
- **底层根因**：
  1. ZZZ 3.4 角色主色像素着色器（`36b2c3c37e57ca47`、`bfff786484e2c872` 等）已将 **`ps-t7` 固定为 `Texture2DArray`（`view_dimension = 5`，2 层/14 层丝袜与 MatCap 球面光照 LUT，如艾莲 `a37aa3f2`）**；带自发光的角色着色器（如 `87e87c171573b8e7`）将 2D `GlowMap` 后移至 `ps-t8`，仅无 MatCap 阵列的着色器（如 `3d7588909211ec0c`）在 `ps-t7` 绑定 2D `GlowMap`。在 `NativePaletteViews = 1` 下，运行时仅对 `D3D12_SRV_DIMENSION_TEXTURE2D` 记录 `NativeTexture2DSrvRecord`（`Texture2DArray` 槽位的 `ps-t7->width` 恒为 `-2`）。旧版 `pb_core.ini` `[CommandListSetTextures]` 未检查 `ps-t7->width > 0` 便无条件执行 `ps-t7 = ref Resource\PB\GlowMap unless_null`，把旧 Mod 的 2D 全黑 `EmptyGlowMap.dds` 强绑到 `ps-t7` `Texture2DArray` 丝袜 LUT 槽位，既阻断独立描述符缓存又覆盖了丝袜透肉光照 LUT；
  2. `V3ScheduleEmitter.EmitPackage` 原先硬编码了 `suffix: "v3"` 与 `"(DX12 v3)"`。
- **通用修复**（`Dx12ModService.cs`、`V3ScheduleEmitter.cs`、`V4CorpusAuditService.cs`、`Program.cs`）：
  - 在 `Dx12ModService.BuildSharedCoreIniContent`（`pb_core.ini` `[CommandListSetTextures]`）中对 `Resource\PB\GlowMap` 增加 2D 槽位与非深度图格式探测：优先在 `ps-t7->width > 0 && ps-t7->format != 53/54/56` 时绑定 `ps-t7`，若 `ps-t7` 为 `Texture2DArray`（`width <= 0`）且 `ps-t8->width > 0 && ps-t8->format != 53/54/56` 则自动顺延绑定至 `ps-t8`（`$pb_censor == 1` 分支同理探测 `ps-t8` / `ps-t9`），彻底保护原生 `ps-t7` 丝袜 `Texture2DArray`（实机热重载后 `indep_cache.blocked` 立即降至 `0`）；
  - `V3ScheduleEmitter.EmitPackage` 按 `options.EngineVersion` 动态生成 `-v4` / `(DX12 v4)` 与 `-v3` / `(DX12 v3)`；`Dx12ModService.InstallZip` 在 `overwriteExisting = true` 时自动识别并平滑升级同源旧版 `-v3` ↔ `-v4` 目录（完整继承 `.wardrobe.json` 预设与 `d3dx.ini` 启用状态并清理旧条目）。

## 3. 双仓改动台账与验证门禁真值

### 3.1 验证门禁结果

- **DX12 运行时 WARP GPU 审计（`D:\ProjectBunny-preskin-pr`）**：`dx12_runtime_audit.exe` 全部 **7/7** 套测试（含 `--h7-59-native-primitives-p1-to-p5`、`--h7-34-present-cbv-mrt-and-capacity` 及 SwapChain `LifetimeTrackerWrapper` 生命周期回归）均以 `EXIT = 0` 通过，D3D12 Debug Layer `0` 错误。
- **ModManager 单元测试与全量编译（`D:\ProjectBunny-Test\ModManager`）**：`ProjectBunnyModManager.sln` Release 编译与单文件发布均为 **`0` 警告、`0` 错误**；`ProjectBunny.Core.Tests` 全量 **`279 / 279` 通过**（涵盖 AST 容错、共享 `namespace` 跨 `DISABLED*.ini` 子文件 IB 资源消解与 `v3-missing-replacement-ib` 静态拦截、跨部位 `vs-cb1` 光腿子绘制重定位、`pb_core.ini` 2D `GlowMap` 与 `ps-t7` 丝袜 `Texture2DArray` 隔离、V4 `-v4` 包标识平滑升级、HLSL 反射与零售签名 SM6 编译、双通道薄纱 `TTLDraw`、ZZMI `SlotFix` 面部优先路由、紧凑蒙皮越界钳制、抓帧 `cs-t2` 骨骼数提取及 `merged.ini` 多变体 `PreSkin` 调度）。
- **119 包真实语料对账（Gate A–D）**：`119/119` 包 AST 往返同构（`UnknownStmt = 0`），`92/92` 可移植自闭环 HLSL 100% 通过零售签名 SM6 编译，V3/V4 双引擎对账 `UnexpectedRegression = 0`，`117/117` 可转换包 100% 通过 `PortIniValidator(strictVariables: true)` 零错误自检。

### 3.2 已发布本地产物指纹（`D:\ProjectBunny-Test\ModManager\publish\`）

| 产物路径 | 字节大小 | 校验 / 说明 |
| :--- | ---: | :--- |
| `publish\ProjectBunnyModManager.exe` | `11,140,037` | 单文件 `win-x64` 框架依赖发布，默认启用 V4 转换引擎（产出 `-v4` / `(DX12 v4)`）并带报告诊断 |
| `publish\pbmm.exe` | `4,277,923` | 单文件 `win-x64` CLI，支持 `convert --converter v4`、`diagnose`（含 `v3-missing-replacement-ib`）与 `corpus-audit --compare-v3-v4` |
| `publish\runtime\d3d12.dll` | `11,044,352` | `SHA256 = c6fb4030f1876d711d3967f29f6055cd7f0d2e44f0ae730062cb2745d39bb1d9`（与游戏根目录一致） |
| `publish\runtime\runtime-meta.json` | `759` | `v1.3.46+native2.0-p1p5`（配套 `dxcompiler.dll` + `dxil.dll` 完整保留） |

### 3.3 双仓核心改动文件清单

1. **DX12 运行时（`D:\ProjectBunny-preskin-pr`，分支 `dx12-main`，18 个文件）**：
   - 交换链生命周期保护：`src/DirectX12/Presentation/DX12DeviceWrapper.h`、`src/DirectX12/Presentation/DX12PipelineWrappers.h`
   - P1–P5 原生兼容原语：`src/DirectX12/Config/DX12Config.h`、`src/DirectX12/Core/DX12ModState.h`、`src/DirectX12/Core/ModState/DX12ModIaReplacement.h`、`src/DirectX12/ModRuntime/DX12CommandListExecutor.{h,cpp}`、`src/DirectX12/ModRuntime/DX12CustomCompute.cpp`、`src/DirectX12/ModRuntime/DX12CustomShader{Device,Element,Pipeline}.h`、`src/DirectX12/ModRuntime/DX12DirectDrawSrv.cpp`、`src/DirectX12/ModRuntime/DX12LoadedResources.cpp`、`src/DirectX12/ModRuntime/DX12ModRuntime{Internal.h,Load.cpp}`、`src/DirectX12/ModRuntime/DX12PresentCommandLists.cpp`
   - 离线 WARP 回归套件：`src/DirectX12/tests/parity_tests_g.cpp`、`src/DirectX12/tests/parity_tests_h7.cpp`
2. **转换器、核心模板与桌面端（`D:\ProjectBunny-Test\ModManager`，分支 `v4`）**：
   - 新增 V4 图编译器（19 个源文件）：`src/ProjectBunny.Core/Services/ConverterV4/{Ast/*,Reflection/*,Contracts/*,Graph/*,Emit/*,V4ConverterService.cs,V4CorpusAuditService.cs}` 及 `bundled-skills/port-dx12-mods/shaders/generic_{lbs,1bone}_skin_raw40_dx12.{hlsl,cso}`
   - 共享核心与下沉发射层：`src/ProjectBunny.Core/Services/{Dx12ModService.cs,Dx11AutoConverterService.cs,FrameProfileExtractorService.cs,PortIniValidator.cs}`、`src/ProjectBunny.Core/Services/Converter/{V3ScheduleEmitter.cs,Dx11AssetUpgrader.cs,Dx11ModFrontend.cs,ModSourceVfs.cs}`
   - 角色皮肤指纹库修正：`profiles/{eldreda,lindverne,remielle,robin}.json`
   - WPF 桌面端与 CLI：`src/ProjectBunny.Cli/Program.cs`、`src/ProjectBunny.Core/Models/{AppSettings,AutoConvertModels}.cs`、`src/ProjectBunny.App/{MainWindow.xaml.cs,ViewModels/*,Views/*,Localization/*}`
   - 回归测试集：`tests/ProjectBunny.Core.Tests/{ConverterV4FoundationTests,ConverterV4GraphCompilerTests,Dx11ConverterPipelineStageTests,Dx11AutoConverterTests}.cs`
