# Project Bunny DX12 原生 2.0 与 Converter.V4 图编译器实施进度报告

> **更新时间**：2026-12-21  
> **当前阶段**：Step 1（前端 AST + 反射地基与 119 包语料审计）、Step 2（`d3d12.dll` 原语 P1–P5 + Win11 SwapChain 生命周期保护、7 套 WARP GPU 审计）、Step 3（`ConverterV4` 执行图与代码生成、WPF 桌面端双端接入）及 **Step 4（实机联调 10 类通用修复与 279 项单测回归）**全部完成  
> **关联架构与复盘文档**：`D:\ProjectBunny-Test\ModManager\docs\CONVERTER_V4_ARCHITECTURE.md` / `D:\ProjectBunny-Test\docs\Mod移植\复盘-ConverterV4图编译器实机联调与通用改动总结-20261221.md`  
> **关联语料验收台账**：`D:\ProjectBunny-Test\docs\Mod移植\corpus-audit-v4-baseline-20261220.json`（Gate A & Gate B） / `D:\ProjectBunny-Test\docs\Mod移植\corpus-compare-v3-v4-20261221.json`（Gate C & Gate D）

## 1. 总体路线与四步验收总表

| 步骤 / 里程碑 | 核心范围 | 当前状态 | 关键量化验收指标 |
| :--- | :--- | :---: | :--- |
| **前置发布（已完成）** | 修复维琳娜 `velina - elf hot wife v23` 大世界半透明与 DLSS 残影并发布 `ModManager v1.12.1` | ✅ 已完成并发布 | `main @ a5a5676`，Release `v1.12.1` 已上线 |
| **Step 1（Milestone 2）** | `ConverterV4/Ast`（强类型 INI AST + 符号表级 `NamespaceResolver`）+ `ConverterV4/Reflection`（`D3dCompilerInterop` + `DxcCompilerInterop` + `HlslSemanticClassifier`）+ `pbmm corpus-audit` | ✅ 已完成 | **Gate A**：`119/119` 真实 Mod 包 AST Round-Trip 100% 同构，`UnknownStmt = 0`（`203` 份 INI，`12,575` 节，`72,861` 条有效语句）；**Gate B**：`92/92` 自闭环可移植 HLSL 段 **100% 通过零售签名 SM6 DXIL 编译（0 失败）** |
| **Step 2（Milestone 1）** | `D:\ProjectBunny-preskin-pr` 实现 `d3d12.dll` 五大零热路径劣化原生原语 **P1 ~ P5** 与 Win11 SwapChain `LifetimeTrackerWrapper` 生命周期保护 | ✅ 已完成并同步 | **7/7** 套 `dx12_runtime_audit.exe` WARP GPU 套件 `EXIT = 0`（D3D12 Debug Layer `0` 错误）；新版 `d3d12.dll`（`SHA256 = c6fb4030...b1d9`）已同步至 `publish\runtime\` 与游戏根目录 |
| **Step 3 & 4（Milestone 3 + 实机联调）** | `Contracts/` + `Graph/` + `Emit/` + `V4ConverterService`、WPF 桌面端 V4 引擎集成，以及 `Night Vine v4.2` / `朱鸳-Hazeker` / `艾莲-嗨丝JK` / `艾莲-歌手服` 实机联调 10 类通用修复 | ✅ 已完成 | 全解决方案 `0` 警告 `0` 错误，**279/279** xUnit 单测全绿；**Gate C**：`119` 包全量对账 **`UnexpectedRegression = 0`**；**Gate D**：**`117/117`（100%）** V4 实包转换通过离线诊断与严格变量/IB 完整性自检（`0` 失败） |

## 2. Step 1（Milestone 2）成果与 119 包语料基线（Gate A & Gate B）

### 2.1 前端与反射模块落点（`D:\ProjectBunny-Test\ModManager`）

1. **强类型语法树与跨文件命名空间消解（`src/ProjectBunny.Core/Services/ConverterV4/Ast/`）**：
   - `IniAstNodes.cs`：完整建模 `IniDocumentNode`、`IniSectionNode`、`IniVarDeclStmt`、`IniAssignmentStmt`（含 `Phase`、`IniBindModifier`、`NoViewCache`、`UnlessNull`）、`IniRunStmt`、`IniDrawStmt`、`IniClearStmt`、`IniIfChainStmt` 及强类型布尔/算术表达式节点 `IniExprNode`。
   - `IniExprParser.cs` & `IniParser.cs`：手写递归下降解析器，原生容错恢复社区野生方言（顶层孤立 `elif` 自动提权为 `if`、多余 `endif` 丢弃、未闭合 `if` EOF 自动闭合、缺分号装饰线剔除、空参 `drawindexed = , , 0` 剔除、`//[DisabledSection]` 整节跳过与含空格跨文件 `run` 路径），彻底消灭控制流正则。
   - `NamespaceResolver.cs`：两遍符号表跨文件 `namespace` 作用域消解，完整支持多文件共享同一显式 `namespace`（如 `ellen.ini` + `[Include] include = DISABLED*.ini` 跨文件无限定名引用 IB/贴图资源，`symbolsByNamespace` 聚合）、中文等 Unicode 资源/节/变量标识符（`\p{L}\p{Nd}`）、无 `global` 前缀 `persist $var` 声明与段内 `local $var` 局部遮罩、`ResourceXXX->Size` 箭头属性语法保护、`.ini` 文件路径自命名空间根级直通、多无命名空间 INI 同名符号自动隔离及 `modmanageragl` / `managed_slot_id` 外置管理器条件剥离，同时保留 `PB`、`ZZMI`、`TTL`、`RabbitFX`、`SlotFix` 等外部库命名空间。
2. **双编译器内存字节码反射与零售签名 SM6 验证（`src/ProjectBunny.Core/Services/ConverterV4/Reflection/`）**：
   - `D3dCompilerInterop.cs`：P/Invoke 系统 `d3dcompiler_47.dll`（`D3DCompile` + `D3DReflect` + VFS 内存 `#include` 解析 + UTF-8/UTF-16 BOM 自动剥离），毫秒级提取输入输出签名、线程组维度、SRV/UAV 维度与步长、CB 槽位与 `IniParams` (`t120`) 访问集。
   - `DxcCompilerInterop.cs`：P/Invoke `publish\runtime\dxcompiler.dll`（同目录预加载 `dxil.dll` 确保零售 DXIL 容器签名，`IDxcUtils` + `IDxcCompiler3` + 压缩包内存 `IDxcIncludeHandler`），对齐 `d3d12.dll` 运行时编译参数验证 `vs_6_0` / `ps_6_0` / `cs_6_0` 编译与签名。
   - `HlslSemanticClassifier.cs`：纯数据流拓扑分类器（100% 免疫 `s001..s019.hlsl` 文件名混淆），基于 `HlslPackageFlowContext` 追踪跨段 `vs/ps/gs/hs/ds-cb*` 污点传播与 `ib = ResourceXXX` 消费边，精确区分 8 类语义。

### 2.2 Gate A & Gate B 全库审计真值（`corpus-audit-v4-baseline-20261220.json`）

- **扫描规模**：**119 / 119** 包成功解包读取（打开失败 `0`），共解析 **203** 份有效 `.ini`、**12,575** 个 Section、**72,861** 条有效语句、**27** 组 `ShaderRegex`。
- **Gate A（野生语法容错与往返同构）**：`UnknownStmt = 0`；`Parse -> FormatDocument -> Parse` 语法树结构同构率 **119 / 119（100%，失败 0）**。
- **Gate B（HLSL 字节码反射与零售签名 SM6 DXIL 编译）**：**92 / 92（100%）** 可移植自闭环 Shader 段通过 DXC `6_0` 编译并具备 `dxil.dll` 零售签名（失败 `0`）；全库语义分布为 `UiOverlay2D = 47`、`VertexMorphCompute = 33`、`GeometryStageEffect = 25`、`CompileFailed = 20`（全部为 `The Regal Mommy - Eidreda V2` 4 份副本中引用缺失 HLSL 文件的死段）、`GameCbCoupledEffect = 10`、`SelfContainedOffscreenBake = 8`、`DynamicIbOrTopologyCompute = 4`、`CustomLbsSkinning = 1`。

## 3. Step 2（Milestone 1）成果：运行时 P1–P5 原语与 7 套 WARP GPU 审计

在不回退 `descriptor_native_palette_views = 1` 与 `Single-PreSkin` 热路径性能的前提下，已在 `D:\ProjectBunny-preskin-pr` 完成五大原生兼容原语 **P1 ~ P5**：

| 原语编号 | 解决的核心 DX11→DX12 鸿沟 | 关键修改文件 | 实现与验证要点 |
| :---: | :--- | :--- | :--- |
| **P1** | 图形管线 `vs-t*` / `ps-t*` 绑定 `Buffer<T>` / `StructuredBuffer` / `ByteAddressBuffer` SRV | `DX12CustomShaderDevice.h`、`DX12PresentCommandLists.cpp`、`DX12CommandListExecutor.h/.cpp` | DXIL 反射提取 `ReflectedBufferSrvSlot`；初始化空 `BUFFER` 描述符、创建有类型/结构化/Raw 视图并自动插入 `UAV -> ALL_SHADER_RESOURCE` 状态屏障。 |
| **P2** | `[Present]` 离屏多渲染目标（MRT）原生兼容 `BuiltInCommandListUnbindAllRenderTargets` 与 `o0..o7 = set_viewport [no_view_cache] ResourceXXX` | `DX12PresentCommandLists.cpp` | `CanRunAtPresent` 放行非 element `CommandList` 解绑；剥离 `set_viewport` / `no_view_cache` 修饰符并在绑定 `null` 时同步清理 `renderTargetMask`。 |
| **P3** | `ib = ref Resource*` / `vb* = ref Resource*` 去前缀规范化与 caller-PSO 裸 `SRC_ALPHA` MRT 保护 | `DX12CommandListExecutor.h`、`V3ScheduleEmitter.cs` | 统一剥离 `"ref "` 前缀并对缺失 IB 输出一次性 `DX12IaBinding` 日志告警；保留 `blend[0]` 与裸 `blend` MRT 语义契约。 |
| **P4** | 确定性自闭环 Compute 与 `[Present]` 离屏烘焙 `cache_on_iniparams = auto \| <lo-hi,...>` 脏跳过与内容代数失效 | `DX12Config.h`、`DX12CustomShader*.h`、`DX12LoadedResources.cpp`、`DX12CustomCompute.cpp`、`DX12CommandListExecutor.cpp` | 追踪输入/输出资源 `ContentGeneration` 代数与 `IniParams` 访问快照；参数与输入未变帧零 GPU 开销跳过，任何 UAV/RTV/copy/clear 写入立即递增代数失效重算。 |
| **P5** | `NativePaletteViews = 1` 下 `Texture2DArray` 严格维度 DirectDraw 快速路径替换 | `DX12DirectDrawSrv.cpp` | `SlotKey` 记录 `viewDimension`；放开 `TEXTURE2DARRAY` 并与反射维度 1:1 匹配，原生支持 ZZZ 3.4+ 14 层丝袜/MatCap 阵列（`ps-t7`）零开销替换。 |

- **7 套 WARP GPU 审计全绿**：`--h7-59-native-primitives-p1-to-p5`、`--h7-34-present-cbv-mrt-and-capacity`、`default`、`--d3d11on12-interop`、`--device-controls-parity`、`--shader-override-rendering-parity`、`--customshader-remaining-parity`（含 Win11 SwapChain `LifetimeTrackerWrapper` 生命周期回归）全部 `EXIT = 0`（Debug Layer `0` 错误）。
- **已同步二进制指纹**：`d3d12.dll`（`11,044,352` 字节，`SHA256 = c6fb4030f1876d711d3967f29f6055cd7f0d2e44f0ae730062cb2745d39bb1d9`）已同步至 `ModManager\publish\runtime\d3d12.dll`（`runtime-meta.json` = `v1.3.46+native2.0-p1p5`）及绝区零游戏根目录（保留备份 `d3d12.dll.bak-20261221`）。

## 4. Step 3（Milestone 3）闭环成果：`ConverterV4` 执行图编译器与 119 包零回归验收

### 4.1 已落盘模块清单（`ProjectBunny.Core.Services.ConverterV4` 与 CLI 并存双引擎）

1. **内置 Raw40 零拷贝蒙皮着色器（`bundled-skills/port-dx12-mods/shaders/`）**：
   - `generic_lbs_skin_raw40_dx12.{hlsl,cso}`（4 权重 LBS）与 `generic_1bone_skin_raw40_dx12.{hlsl,cso}`（单骨刚体），直接通过 `asfloat(SourceVertices.Load3/Load4)` 消费 `RWBuffer<uint>` / `ByteAddressBuffer` 40B 顶点变形输出。
2. **契约与 `ShaderRegex` 意图降维器（`Contracts/`）**：
   - `ZzzShaderContractCatalog.cs`：主色 PS（`36b2c3c37e57ca47`、`bfff786484e2c872` → `filter_index = 1`）、描边 PS（`6ca74992200d35ca` → `filter_index = 2`）、面部与面部描边契约，以及 `$\SlotFix\is_*` 谓词确定性重写（完整保护 `DRAW_TYPE == 1` 实时表情重映射分支）。
   - `ShaderRegexIntentMatcher.cs`：五类意图优先级匹配（`NativeDrawChainArm` → `MatCapArrayOverride` → `BakedMrtSurfaceOverlay` → `AlphaCutoutDiscard` → `CustomProceduralInjection`）。
3. **统一执行图与五大编译优化遍（`Graph/`）**：
   - `ModExecutionGraph.cs`：统一承载消解后 AST、资源图、调用图、HLSL 反射分类、ShaderRegex 意图及 SM6 预编译产物。
   - `UnsupportedEffectPruner.cs`：将 `AlphaCutoutDiscard`（双通道混合与单通道内联丢弃）自动转译至 `CommandList\PB\TTLDraw`，将 `MatCapArrayOverride`（高槽 `ps-t38`）降维至原生 `ps-t7` Direct-Draw SRV，外科剥离 `GeometryStageEffect` / `GameCbCoupledEffect` / `DynamicIbOrTopologyCompute` 并折叠死分支与过渡计时器。
   - `PreSkinChainBuilder.cs`：跨间接 `CommandList` 追踪 `VertexMorphCompute` -> `vb0` 变形链并预编译为零售签名 SM6 `.cso`（注入 `cache_on_iniparams = auto`），串联 `generic_*_skin_raw40_dx12.cso` 双态 PreSkin；按实测字节数反推 `vb1`/`vb2` 精确步长，并基于唯一顶点数自动关联混淆数字命名的 `VLR + VB + Texcoord` 三元组（如 `Night Vine` 720 顶点 `HairDecorX`）。
   - `OffscreenBakeBuilder.cs`：预编译 `SelfContainedOffscreenBake`（`VS+PS`）为签名 SM6 `.cso`，将 3D Draw 内调用的离屏 MRT 烘焙器（如 `Night Vine` 4096×4096 5-MRT `CustomShader028`）安全提升至 `[Present]` 按需脏执行，并基于跨别名传递消费者活性自动裁减无消费者多级 Mip 死目标（如 `CustomShader029` 与 `Resource101M*..104M*`）。
   - `TemporalLatchPass.cs`：自动识别 `[Present]` 单帧脉冲清零竞态并重写为 8 帧防抖锁存，消除 DX12 多帧并发录制下 UI 闪烁。
4. **代码生成、离线诊断门禁与 CLI 集成（`Emit/` & `V4ConverterService.cs`）**：
   - `V4DiagnosticReport.cs`、`V4IniCodeGenerator.cs`、`V4ConverterService.cs`：保持默认 `EngineVersion = V3` 零破坏并存，支持 `pbmm convert <check|run> ... --converter v4` 与 `pbmm corpus-audit --compare-v3-v4`（6 线程并行审计），生成 `port_v2.ini` + `.conversion-report.json` + 签名 `v4_*.cso`，并强制执行 `ModDiagnosticService` + 严格 `PortIniValidator(strictVariables: true)`（含替换 IB 缺失静态拦截 `v3-missing-replacement-ib`）+ `expectsPreSkin` / `expectsReplacementIb` 双重独立非空守卫。

### 4.2 Gate C & Gate D 全库 119 包双引擎对账与实机联调零改动验收真值

全量运行 `publish\pbmm.exe corpus-audit D:\ProjectBunny-Test\PendingMods D:\ProjectBunny-Test\待测试mod --compare-v3-v4 --out D:\ProjectBunny-Test\docs\Mod移植\corpus-compare-v3-v4-20261221.json`（耗时 `284.2 s`）：

- **扫描包总数**：**119**（已是 DX12：`0`）
- **常规包零回退一致（`ParityMaintained`）**：**116**（含多 INI 中文资源碰撞隔离包 `叶瞬光-镇海旗袍.7z` `23/23`、实时表情重映射包 `lindremi.rar` `8/8`、多文件共享命名空间拆分包 `艾莲-嗨丝JK.7z` `2/2`、空子部件占位包 `Levi_LindverneCityDarling_Demo.7z` `6/6`、间接贴图转发包 `velina_stardust_makeup_11.zip` `3/3` / `星见雅雅-巴菲特.7z` `4/4` / `蕾米埃尔-花爱之舞.7z` `6/6`、注释节禁用包 `耀佳音时装-街头歌手.7z` `2/2`）
- **V4 新解锁超复杂混淆包（`NewlyUnlockedByV4`）**：**1**（`Eldreda Sunbringer Night Vine full ver 4.2.zip`：`V3 = NeedsManualOrAi` → **`V4 = ReadyWithWarnings`，命中 `6/6` 网格，`UnmatchedMeshCount = 0`**）
- **预期跳过（`ExpectedBlocked`）**：**2**（`velinagloweyes_d4134.rar` 纯旧版 DX11 贴图哈希无 3D 网格；`mod4.7z` 无 `.ini` 裸资产包）
- **Gate C（非预期回退 `UnexpectedRegressionCount`）**：**`0`**
- **Gate D（V4 实包端到端转换 + 离线诊断 + 严格变量/IB 完整性校验）**：**`117 / 117`（100% 零错误通过，失败 `0`）**
- **xUnit 自动化测试**：**`279 / 279` 全部通过（`0` 警告，`0` 错误）**
- **`Night Vine v4.2`、`朱鸳-清凉尻-Hazeker`、`艾莲-嗨丝JK` 与 `艾莲-歌手服` 实机联调核验摘要**（完整根因与机制见 `D:\ProjectBunny-Test\docs\Mod移植\复盘-ConverterV4图编译器实机联调与通用改动总结-20261221.md`）：
  - `Night Vine v4.2`：5 个蒙皮部位全部生成原生单次 PreSkin（`Body` 双态串联 `CustomShader001` → `generic_lbs_skin_raw40_dx12.cso`，单骨刚体 `角` `7,205` 顶点 `b006_32b.buf` 归一化至 `i0 = 0`），未覆盖的 `LegsB` 前额刘海自动补发 `VanillaSubpart` 保护；
  - `[CommandList071]` 双通道胸口垂带自动拆分为 `TTLCutoutTex` 硬镂空（写入深度与运动矢量消除 DLSS 残影）+ `defer = end_render_pass` 模板薄纱混合（`$\PB\ttl_split_sheer = 1, ttl_alpha = 0.57`）；`[CommandList225C]` 14 层丝袜阵列直接绑定 `ps-t7 = ref Resource026`；
  - `[Present]` 按需脏触发 `CommandList088` -> `CustomShader028`（4096×4096 5-MRT PBR 离屏烘焙，`cache_on_iniparams = auto`）；`pb_core.ini` `[CommandListSetTextures]` 对齐 ZZMI `SlotFix` 将 `ps == 3` 及 `ps-t4->format == 10` 面部主色路由提前至 `ps-t5` 刘海阴影深度描边分支之前，眼妆与双角三档切换实机全部正常；
  - `朱鸳-清凉尻-Hazeker.7z`：`PreSkinChainBuilder` 与 `Dx11ModFrontend` 完整保留 `merged.ini` 间接 `CommandList` 全部 11 套异构顶点数 `Position/Blend` 变体与按 `$swapvar` 分支的 `PreSkin` 调度；
  - `艾莲-嗨丝JK.7z`：`NamespaceResolver` 通过共享命名空间符号表 `symbolsByNamespace` 完整消解 `ellen.ini` 与 `DISABLEDellen_res0.ini`（同属 `namespace = ellen_jk`）之间的无限定名 `ib = ResourceellenhairAIB` / `Resourceellenbody_upAIB` 跨文件引用，产出 `Hair_HairA_1.ib` / `Body_BodyA_2.ib`（`R16_UINT`），并补齐 `PortIniValidator` `v3-missing-replacement-ib` 静态规则与 `expectsReplacementIb` 强门禁；
  - `艾莲-歌手服-有些差分会顶点错误.7z`：`UnsupportedEffectPruner` 保留跨部位 `vs-cb1` 交换对供 `RelocateCrossPartVsCb1BorrowedDraws` 将借用光腿子绘制迁回 `HairA` 原生根节点矩阵（消除光腿上移 14 cm 腰部穿模并省去 11 MB 合并缓冲）；`pb_core.ini` `[CommandListSetTextures]` 增加 `ps-t7->width > 0` 2D 槽位探测与 `ps-t8` 顺延路由，防止 2D `EmptyGlowMap` 覆盖 ZZZ 3.4 `ps-t7` 丝袜 `Texture2DArray` LUT（消除黑丝全黑并将 `indep_cache.blocked` 从 `584` 降至 `0`）；同时 V4 产物目录后缀与显示名称统一升级为 `-v4` / `(DX12 v4)` 并支持覆盖安装时自动平滑替换旧 `-v3` 目录。

## 5. 双仓当前未提交工作区变更与已发布产物台账（按规约未自动提交）

### 5.1 已更新本地发布产物（`D:\ProjectBunny-Test\ModManager\publish\`）
- `publish\pbmm.exe`（单文件 `win-x64`，`4,277,923` 字节）
- `publish\ProjectBunnyModManager.exe`（单文件 `win-x64`，`11,140,037` 字节）
- `publish\runtime\d3d12.dll`（`11,044,352` 字节，`SHA256 = c6fb4030f1876d711d3967f29f6055cd7f0d2e44f0ae730062cb2745d39bb1d9`，与绝区零游戏根目录完全一致）+ `dxcompiler.dll` + `dxil.dll` + `runtime-meta.json`（`v1.3.46+native2.0-p1p5`）
- `publish\bundled-skills\port-dx12-mods\shaders\generic_{lbs,1bone}_skin_raw40_dx12.{hlsl,cso}`

### 5.2 `D:\ProjectBunny-preskin-pr`（DX12 运行时，分支 `dx12-main`，18 项修改待推送 PR）
- `src/DirectX12/Presentation/{DX12DeviceWrapper,DX12PipelineWrappers}.h`
- `src/DirectX12/Config/DX12Config.h`、`src/DirectX12/Core/DX12ModState.h`、`src/DirectX12/Core/ModState/DX12ModIaReplacement.h`
- `src/DirectX12/ModRuntime/DX12CommandListExecutor.{h,cpp}`、`DX12CustomCompute.cpp`、`DX12CustomShader{Device,Element,Pipeline}.h`、`DX12DirectDrawSrv.cpp`、`DX12LoadedResources.cpp`、`DX12ModRuntime{Internal.h,Load.cpp}`、`DX12PresentCommandLists.cpp`
- `src/DirectX12/tests/{parity_tests_g,parity_tests_h7}.cpp`

### 5.3 `D:\ProjectBunny-Test\ModManager`（管理器与转换器，分支 `v4`，待按指示提交发布）
- 修改（27 项）：`src/ProjectBunny.Core/Models/{AppSettings,AutoConvertModels}.cs`、`src/ProjectBunny.Core/Services/{Dx12ModService,Dx11AutoConverterService,FrameProfileExtractorService,PortIniValidator}.cs`、`src/ProjectBunny.Core/Services/Converter/{V3ScheduleEmitter,Dx11AssetUpgrader,Dx11ModFrontend,ModSourceVfs}.cs`、`profiles/{eldreda,lindverne,remielle,robin}.json`、`src/ProjectBunny.Cli/Program.cs`、`src/ProjectBunny.App/{MainWindow.xaml.cs,ViewModels/*,Views/*,Localization/*}`、`tests/ProjectBunny.Core.Tests/{Dx11AutoConverterTests,Dx11ConverterPipelineStageTests}.cs`
- 新增：`src/ProjectBunny.Core/Services/ConverterV4/{Ast/*,Reflection/*,Contracts/*,Graph/*,Emit/*,V4ConverterService.cs,V4CorpusAuditService.cs}`、`bundled-skills/port-dx12-mods/shaders/generic_{lbs,1bone}_skin_raw40_dx12.{hlsl,cso}`、`tests/ProjectBunny.Core.Tests/{ConverterV4FoundationTests,ConverterV4GraphCompilerTests}.cs`、`docs/{CONVERTER_V4_PROGRESS,CONVERTER_V4_RETROSPECTIVE}.md`
