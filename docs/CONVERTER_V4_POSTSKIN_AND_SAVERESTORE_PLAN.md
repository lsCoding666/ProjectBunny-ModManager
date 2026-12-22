# Converter V4 编译器扩展计划：寄存器 Save/Restore 消除、后置蒙皮形变 CS 自动提升与 SlotFix 外部库补齐

> 编写日期：2026-12-22
> 目标仓库：`D:\ProjectBunny-Test\ModManager`
> 适用引擎：Converter V4 图编译器（`ProjectBunny.Core.Services.ConverterV4`）

---

## 1. 背景与问题根因

近期实测社区 DX11 混淆/进阶 Mod（代表样本：`小挽昼常服.zip` / `DracaeneSkin(OG)Foresta.ini` 及调用 `CommandList\SlotFix\CleanUp` 的 ZZMI Mod）暴露出 3 类**具有高度共性、适合以标准编译器 Pass 通用解决**的问题：

1. **混淆/模板 INI 寄存器 Save/Restore 污染资源提取**
   - 许多混淆器或 3DMigoto 模板会在 VB `[TextureOverride*]` 首尾生成寄存器保存/恢复样板：
     ```ini
     ResourceTmpVb0 = ref vb0
     ...
     if DRAW_TYPE == 1
       vb0 = ResourceRealPos
       draw = 16165, 0
     endif
     vb0 = ref ResourceTmpVb0
     ```
   - 当前 `Dx11ModFrontend` 在解析 `vb0`/`vb1`/`vb2` 时按末尾赋值覆盖，导致空备份资源 `ResourceTmpVb0` 覆盖真实的 `Position`/`Blend`/`Texcoord` 资源。
2. **后置蒙皮顶点形变 CS（Post-Skin Corrective Morph / Pose-Space Deformation）尚未被图编译器自动提升**
   - 现有 `PreSkinChainBuilder` 已支持 **蒙皮前形变**（`RestPos → MorphCS → LBS Skin → SkinnedOut`），但尚未覆盖对称的 **蒙皮后形变**（`RestPos → LBS Skin → so0 → copy → PostMorphCS(t0=Skinned, t1..tN=LUTs, u0=Morphed) → copy → vb0`）。
   - 此类 CS 完全自包含（不依赖 DX11 引擎常量缓冲），常用于关节防穿模/姿态修型；当前在 `UnsupportedEffectPruner` 中未被剪枝，流到 `Dx11ModFrontend` 后触发 `"包含自定义 HLSL 着色器"` 拦截。
3. **ZZMI `SlotFix` 清理命令未注册到外部库适配器**
   - `ExternalLibraryAdapter` 目前仅注册了 `CommandList\ZZMI\SetTextures`，遗漏了 ZZMI 1.5.3 的 `CommandList\SlotFix\CleanUp`（及 `CommandList\SlotFix\SetTextures` 等），导致原 Mod 里的 `run = CommandList\SlotFix\CleanUp` 残留在产物 `port_v2.ini` 中，被 `PortIniValidator` 报 `v3-dangling-run-target` 阻断。

---

## 2. DX12 运行时关键契约核实（避免踩坑）

通过核查 `D:\ProjectBunny-preskin-pr` 运行时源码确认以下硬性约束：

1. **跨 CommandList 可见性与 `cs_preskin_output_resource` 契约**（`DX12CustomCompute.cpp:9326-9331`、`DX12PreSkinRuntime.cpp:5028-5032`）：
   - 绝区零 DX12 中 PreSkin Compute 与 3D Draw 可能位于不同 CommandList。
   - `DX12FindComputeVertexBuffer` 仅查询当前 CommandList 的 `recordingComputeResources`，而 `cs_preskin_output_resource` 对应的输出缓冲由 `DX12PreSkinRuntime` 自动跨 CommandList 映射并重定向到 `vb0`（同时兼容 DXR 光追 BLAS 与运动矢量）。
   - `preSkin->output` 仅由 `CustomShader` 的 UAV 写入填充，且要求最终输出资源为 **`RWStructuredBuffer`（`stride = 40`, `array = vertexCount`）**。
2. **SRV/UAV 格式严格匹配**（`DX12CustomCompute.cpp:1022`）：
   - 若 Mod 的 Post-Skin CS 声明 `Buffer<uint> : register(t0)` / `RWBuffer<uint> : register(u0)`，运行时严格要求绑定资源具有 `format = R32_UINT`（非 `RWStructuredBuffer` 的 `DXGI_FORMAT_UNKNOWN`）。
3. **零运行时 C++ 改动闭环方案**：
   - 新增两个 10 行级通用 SM6 桥接计算着色器（预编译带零售签名 `.cso`）：
     - `generic_vb40_to_u32_dx12.cso`：`StructuredBuffer<uint[10]>`（`stride = 40`）→ `RWBuffer<uint>`（`format = R32_UINT`, `array = N*10`）
     - `generic_u32_to_vb40_dx12.cso`：`Buffer<uint>`（`format = R32_UINT`）→ `RWStructuredBuffer<uint[10]>`（`stride = 40`, `array = N`）
   - 在 `[CommandList_PreSkin_<Part>]` 内串联为纯 Compute 多段流水线（零 `copy` 语句、零 RenderPass 打断、全程 `compute_scope = command_list` + `compute_full_write = 1` 池化复用）：
     ```
     CustomShader_<Part>_Skin (writes SkinnedRaw: RWStructuredBuffer stride=40)
       ↓  [若 PostMorph t0 为 Typed Buffer<uint> 则插入 generic_vb40_to_u32_dx12.cso]
     CustomShader_<Part>_PostMorph (Mod 原 HLSL 预编译 SM6 .cso, reads t0 + LUTs, writes PostMorphU32)
       ↓  [若 PostMorph u0 为 Typed RWBuffer<uint> 则插入 generic_u32_to_vb40_dx12.cso]
     Resource_<Part>_SkinnedOut (cs_preskin_output_resource, RWStructuredBuffer stride=40)
     ```
   - 若 PostMorph CS 原生即读写 `StructuredBuffer`（stride 40）或 `ByteAddressBuffer`，则按 HLSL 反射类型自动跳过不需要的桥接步骤。

---

## 3. 架构设计：三个通用编译器 Pass

### Pass 1：`SaveRestoreEliminationPass`（AST 寄存器保存/恢复死代码消除）

- **执行位置**：`V4ConverterService.BuildGraphAndMatch` 中，位于 `UnsupportedEffectPruner.Apply(meg)` **之前**（确保所有后续 Pass 和前端看到的都是干净的真实绑定）。
- **识别规则（严格安全不变量）**：
  1. 扫描文档中所有 `[Resource*]`，识别**纯空占位资源**（无 `filename`、无 `data`、无 `type`、无 `array`、无 `byte_width`、无 `width`/`height`）。
  2. 在每个 `[TextureOverride*]`、`[CommandList*]`、`[CustomShader*]` 内（按语句线性顺序）：
     - 若空资源 `R_tmp` 仅出现如下配对模式：
       - 保存语句：`R_tmp = ref <slot>`（支持 `vb0..vb3`、`so0`、`ib`、`cs-t*`、`cs-u*`、`cs-cb*`、`ps-t*`、`vs-cb*` 等寄存器槽位）
       - 恢复语句：`<slot> = ref R_tmp`（或 `<slot> = R_tmp`）
     - 且 `R_tmp` 在整个工程中**没有**被用作实际数据加载（如 `copy` 目标、非配对槽位读取、持久状态备份）时：
       - 删除该段内的配对保存与恢复语句；
       - 若 `R_tmp` 不再被任何段落引用，将其标记清理避免残留空段。
  3. 同时记录结构化诊断信息 `V4_SAVE_RESTORE_ELIMINATED`。

### Pass 2：`PostSkinMorphHoist`（后置蒙皮形变 CS 提升，扩展 `PreSkinChainBuilder`）

- **执行位置**：`PreSkinChainBuilder.Apply(meg)` 第二阶段（在 Pre-Skin Morph 处理完成后执行）。
- **图模式识别（DAG Pattern Match）**：
  1. 收集所有 VB `[TextureOverride*]` 段的 `so0 = ref <SoBuf>` 映射：`<SoBuf> → (VbSectionName, VbDx11Hash, VertexCount)`。
  2. 收集所有存活且 DXC SM6 编译通过、自包含（`HlslSemanticCategory.VertexMorphCompute`、`Sm6CompileSucceeded == true`）的 `[CustomShader*]`，解析其：
     - 输入 SRV 槽位（`cs-t0..tN`）及其 HLSL 反射类型（`SrvTyped` / `SrvStructured` / `SrvByteAddress`）；
     - 输出 UAV 槽位（`cs-u0`）及其 HLSL 反射类型（`UavRwTyped` / `UavRwStructured` / `UavRwByteAddress`）；
     - `dispatch = gx, gy, gz` 参数。
  3. 扫描 IB `[TextureOverride*]` 及可达 `[CommandList*]`，匹配后置蒙皮形变数据流：
     - 存在 `S_srv = copy <SoBuf>`（或直接 `cs-tK = <SoBuf>`），随后 `run = <PostMorphCS>` 读取 `S_srv` 写入 `U_out`；
     - 随后存在 `Vb_out = copy U_out`（或直接使用 `U_out`）并被绑定到 `vb0 = ref Vb_out`；
     - 识别并解包常见的一次性帧锁存守卫（如 `if $preSkinFlag == 1` + `if $doneFlag == 0 { ... $doneFlag = 1 }`，并保留真实用户热键/开关条件作为可选分支守卫）。
- **AST 与 MEG 变换**：
  1. 用 `DxcCompilerInterop.CompileToSm6` 将 `<PostMorphCS>` 编译为带零售签名的 `shaders\v4_cs_<Name>.cso` 存入 `meg.PrecompiledShaders`。
  2. 在 `meg.PostSkinMorphChainsByVbHash[vbDx11Hash]` 注册 `V4PostSkinMorphChain` 计划（含输入/输出桥接模式、SM6 CS 节、额外 LUT 静态资源列表、可选用户条件守卫）。
  3. 从 AST 中移除 `<PostMorphCS>`（避免被 `Dx11ModFrontend` 误拦截为未适配 HLSL）；重写源 IB Draw 段：
     - 移除已提升的 `copy`、`run = <PostMorphCS>`、懒执行锁存变量赋值；
     - 移除 `vb0 = ref <Vb_out>`、`vb3 = ref <Vb_out>`、`vb0 = ref <SoBuf>`、`vb3 = ref <SoBuf>`（因为 DX12 PreSkin 已经将最终输出写入 `Resource_<Part>_SkinnedOut` 并由运行时自动绑定到 `vb0`）。
  4. 记录结构化诊断信息 `V4_POSTSKIN_MORPH_HOISTED` 与用户可见说明。
- **CodeGen 发射（`V4IniCodeGenerator.ApplyPostSkinMorphChains`）**：
  1. 将原 `[CustomShader_<Part>_Skin]` 的输出从 `Resource_<Part>_SkinnedOut` 改写为中间缓冲 `Resource_<Part>_SkinnedRaw`（`RWStructuredBuffer`, `stride = 40`, `array = N`, `compute_scope = command_list`, `compute_full_write = 1`）。
  2. 按反射契约自动拷贝并生成所需的 `generic_vb40_to_u32_dx12.cso` / `generic_u32_to_vb40_dx12.cso` 桥接段落与池化缓冲（均设 `compute_scope = command_list` + `compute_full_write = 1`）。
  3. 将 `[CommandList_PreSkin_<Part>]` 重写为串联调度（无条件直通，或带用户条件守卫的 `if <guard> ... else run = SkinDirect endif`）。
  4. 通过既有 `EmitMissingResources` 自动打包并声明所有静态 LUT 缓冲资源（如 `Buffer<float4>`、`Buffer<uint>`）。

### Pass 3：`ExternalLibraryAdapter` 补齐 `CommandList\SlotFix\*`

- 在 `src/ProjectBunny.Core/Services/Converter/ExternalLibraryAdapter.cs` 中：
  - `zzmi-slotfix` 的 `SetTextures` 正则同时支持 `CommandList\ZZMI\SetTextures` 与 `CommandList\SlotFix\SetTextures`；
  - 新增 `zzmi-slotfix-cleanup`（`ExternalLibraryDisposition.SafeDegraded`）：匹配 `CommandList\SlotFix\CleanUp` 及 `CommandList\SlotFix\Reset*` 等仅用于 DX11 清理的外部调用，在前端/发射阶段静默剥离，不再残留悬空 `run =` 触发 `PortIniValidator` 报错。

---

## 4. 涉及文件清单

| 模块 | 文件路径 | 改动内容 |
|---|---|---|
| 通用 DX12 着色器 | `bundled-skills/port-dx12-mods/shaders/generic_vb40_to_u32_dx12.{hlsl,cso}` | 新增 40B StructuredBuffer → R32_UINT Typed RWBuffer 桥接 CS |
| 通用 DX12 着色器 | `bundled-skills/port-dx12-mods/shaders/generic_u32_to_vb40_dx12.{hlsl,cso}` | 新增 R32_UINT Typed Buffer → 40B RWStructuredBuffer 桥接 CS |
| 外部库适配器 | `src/ProjectBunny.Core/Services/Converter/ExternalLibraryAdapter.cs` | 补齐 `CommandList\SlotFix\CleanUp` 安全降级与 `CommandList\SlotFix\SetTextures` 路由 |
| V4 图模型 | `src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs` | 新增 `V4PostSkinMorphChain` 记录与 `PostSkinMorphChainsByVbHash` 字段 |
| V4 Pass 1 | `src/ProjectBunny.Core/Services/ConverterV4/Graph/SaveRestoreEliminationPass.cs` | 新增 AST 寄存器 Save/Restore 消除 Pass |
| V4 Pass 2 | `src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs` | 扩展后置蒙皮形变 CS 图识别、SM6 预编译与 AST 重写 |
| V4 编排 | `src/ProjectBunny.Core/Services/ConverterV4/V4ConverterService.cs` | 在管线首位接入 `SaveRestoreEliminationPass.Apply(meg)` |
| V4 代码生成 | `src/ProjectBunny.Core/Services/ConverterV4/Emit/V4IniCodeGenerator.cs` | 新增 `ApplyPostSkinMorphChains` 发射逻辑与报告计数 |
| V4 报告模型 | `src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DiagnosticReport.cs` | 补充 `PostSkinMorphChainCount` 指标（如有需要） |
| 单元测试 | `tests/ProjectBunny.Core.Tests/ConverterV4GraphCompilerTests.cs` | 新增 Save/Restore 消除、PostSkinMorphHoist 端到端编译与 `SlotFix\CleanUp` 回归测试 |

---

## 5. 验证与交付标准

1. **通用着色器编译校验**：用本机 `dxcompiler.dll` + `dxil.dll`（或 `DxcCompilerInterop`）验证 `generic_vb40_to_u32_dx12.cso` 与 `generic_u32_to_vb40_dx12.cso` 为带零售签名的有效 SM6 DXIL。
2. **全量单元测试**：
   ```powershell
   dotnet test tests/ProjectBunny.Core.Tests/ProjectBunny.Core.Tests.csproj -c Release
   ```
   要求 **全部通过（290+ 项）、0 warnings、0 errors**。
3. **CLI / 发布产物更新**：重新发布 `publish/pbmm.exe`（在不触碰锁定进程前提下；若桌面端运行中则提示或使用独立构建输出）。
4. **实包端到端验证**：
   - 对 `D:\ProjectBunny-Test\待测试mod\mod6\小挽昼常服.zip` 执行 `pbmm.exe convert run --converter v4 --json`；
   - 验证：
     - 匹配角色/皮肤为 `德蕾琪娜 / 晴夜闲游`（Body + Legs 全部 6 个网格命中）；
     - 真实的 `Position` / `Blend` / `Texcoord` 缓冲全部提取正确（无空备份资源污染）；
     - `CustomShaderq4efb3a991efd` 自动预编译为带签名的 SM6 `.cso`，串联进 `[CommandList_PreSkin_Legs]`；
     - 所有中间缓冲均具备 `compute_scope = command_list` 与 `compute_full_write = 1`；
     - `PortIniValidator` 与 `ModDiagnosticService` **0 error** 通过。
   - 同步构造/验证含 `run = CommandList\SlotFix\CleanUp` 的 Mod 通过 V4 转换且 **0 error**。
