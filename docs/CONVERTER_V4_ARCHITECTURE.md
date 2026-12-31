# Project Bunny DX12 原生 2.0：V4 图编译器与运行时协同架构设计书 (`CONVERTER_V4_ARCHITECTURE.md`)

> **制定日期**：2026-12-20  
> **状态**：架构详细设计已落地（**`v3.2.0` 生产演进注记**：Converter V4 已成为默认引擎，在 M1–M4 基础上新增 **`PB_DXIL_INLINE_V2` 像素级 1:1 实时 DXIL SESE 内联 `ShaderRegex` 引擎**（`KB-096`，16 槽 `space120` `ps_aux_slots` 动态直通 + RabbitFX 协同 + 离屏烘焙自动兜底）、**`MPhysics` 持久化状态骨骼弹簧物理**（`KB-095`）及**两级可选自动贴图压缩引擎**（`KB-097`，`Off` 默认 / `Balanced` / `Compact`）；核心单测已扩展至 **522/522**。）
> **主镜像路径**：`D:\ProjectBunny-Test\ModManager\docs\CONVERTER_V4_ARCHITECTURE.md`  
> **归档副本路径**：`D:\ProjectBunny-Test\docs\Mod移植\架构规划-DX12原生2.0与V4图编译器详细设计-20261220.md`  
> **基线环境**：`ProjectBunny` DX12 运行时 `v1.3.48`（`D:\ProjectBunny-preskin-pr`）+ `ModManager` `v1.12.0`（`D:\ProjectBunny-Test\ModManager`，260 项单测基线）  
> **核心标尺案例**：`Eldreda Sunbringer Night Vine full ver 4.2`（混淆 `a.ini` 10,483 行 + 19 个 `.hlsl` + 11 组 DXBC `ShaderRegex`）与 `velina - elf hot wife v23`（caller-PSO 裸 `SRC_ALPHA` 混合污染）

---

## 1. 背景诊断：为什么 V3 正则脚本管线走到上限？

### 1.1 当前 V3 转换器规模与结构性瓶颈

当前 `ProjectBunny.Core/Services/Converter/` 共 8 个核心文件、总计约 **583 KB** C# 源码（其中 `V3ScheduleEmitter.cs` 单文件达 **293 KB**，`Dx11ModFrontend.cs` 90 KB，`Dx11ProfileMatcher.cs` 76 KB）。该架构通过四阶段多遍行级正则替换，成功覆盖了约 85%~90% 的常规换装、换色与标准 2D 菜单 Mod，但在面对把 3DMigoto 当成“小型自定义渲染管线”编写的复杂 Mod 时，暴露出四大不可调和的瓶颈：

1. **行级正则缺乏真实控制流与跨段数据流语义**
   - INI 控制流（孤立 `elif`、跨 `CommandList` 遮罩/贴图继承、`[Present]` 帧脉冲锁存 `$v003 = $v002; post $v002 = 0`、未覆盖兄弟子部位 Skip）散落在多遍字符串扫描中修补，每修一个边缘案例都要在 293 KB 的发射器中叠新正则。
2. **基于文件名与源码关键词的 HLSL 分类对混淆完全失明**
   - `HlslDx12Shim.cs` 依赖文件名（`Shapes.hlsl`、`anim.hlsl`、`draw_2d.hlsl`）与源码字面量（`shapekey`、`rw_buffer`、`dot(`）猜测着色器用途。
   - 一旦作者开启混淆（如 `Night Vine v4.2` 将全部着色器重命名为 `s001.hlsl` ~ `s019.hlsl`、段落命名为 `CustomShader001` ~ `034`、缓冲命名为 `b001` ~ `b035`），启发式分类器立即全面失明。
3. **本应由 DX12 运行时提供的底层原语缺口被硬塞给离线转换器**
   - 回顾 `Night Vine v4.2` 人工移植踩出的 8 个大坑，其中过半并非 Mod 逻辑不兼容 DX12，而是 `d3d12.dll` 局部视图/语法原语限制逼迫离线侧重写 HLSL 和转换资产：
     - 图形管线 `ps-t*`（含 `[Present]` 离屏 5-MRT 烘焙 `s005.hlsl`）无法读取 `Buffer<uint>`（`ReadNamedView` 仅支持 `Texture*`），迫使人工把 `b032/b033/b034.buf` 封装为 `R32_UINT` `.dds` 并重写 HLSL；
     - `generic_lbs_skin_dx12.cso` 强绑定 `StructuredBuffer<Vertex>`（`stride = 40`），无法直接消费形态键 CS（`s002.hlsl`）产出的 `RWBuffer<uint>`（`R32_UINT`），迫使重写 `s002.hlsl`；
     - `[Present]` 预检 `CanRunAtPresent` 拒绝外部 `run = BuiltInCommandListUnbindAllRenderTargets` 与 `o0 = set_viewport Resource101`；
     - `SetIndexBuffer` 未剥离 `ib = ref ResourceXXX` 的 `"ref "` 前缀导致静默回退原版 IB；
     - 无自定义 PS 的 3D caller-PSO 裸 `blend = ADD SRC_ALPHA INV_SRC_ALPHA` 被广播到全部大世界 GBuffer / MotionVector MRT，引发全身半透明与 DLSS 重影（维琳娜 `elf hot wife v23` 实锤）。
4. **DXBC (`ps_5_0`) `ShaderRegex` 与 DX12 DXIL (`ps_6_0`) 的字节码代差**
   - 复杂 Mod 常使用 `ShaderRegex` 向 DX11 像素着色器注入高槽位贴图读取、服装分层混合、Alpha Coverage 镂空与材质常数覆写。离线 C# 文本替换对 LLVM IR 形态的 `ps_6_0` DXIL 完全无能为力。

---

## 2. 业界路线对标：`myparsleycat/XXMI-Libs-Package-Forked` vs 我们的 DX12 原生 2.0

针对 `myparsleycat/XXMI-Libs-Package-Forked`（基线 `v4.0.0` / `v4.0.1`，2026-12-18）的目录结构（`DirectX11/dx12/` 78 个源文件）与设计文档（`docs/unified-shader.md`、`docs/dx12-present-compute.md`）拆解对比如下：

### 2.1 架构路线对比矩阵

| 维度 | `myparsleycat/XXMI-Libs-Package-Forked`（运行时 DX11 垫片路线） | `ProjectBunny` + `ModManager V4`（DX12 原生编译器 + 轻量原语路线） |
| :--- | :--- | :--- |
| **运行时核心模型** | 伪装 `d3d11.dll`，通过 `Dx12Hooks` + `ShimDevice / ShimContext / DescriptorShadow` 在 DX12 之上实时模拟完整 DX11 状态机，直接加载未转换 DX11 Mod | 原生 `d3d12.dll` + `NativePaletteViews = 1`（零全局 CBV/SRV/UAV 镜像）+ **Single-PreSkin** Compute 直驱管线 |
| **资源哈希与部位定位** | 运行时 CPU/GPU 计算上传资源哈希（`UploadHashGpu.hlsl` + 跨 API 感知哈希 `TextureDHash`），边运行边匹配 DX11 哈希 | **编译期静态确定**：离线 `profiles/*.json` + 离线 `TextureDHash` 映射为精确 DX12 IB/PreSkin 锚点，运行时零上传哈希计算开销 |
| **HLSL 分析与编译** | 运行时按需调 `dxcompiler.dll` 编译；`ShimAnalyzeElementwiseCompute` 分析 DXBC 1D CS 并追踪 Buffer/IniParams 版本自动跳过重复 Dispatch | **离线构建期完成**：V4 编译器调用 `d3dcompiler_47.dll` + `dxcompiler.dll` 提取精确字节码反射图，预编译 SM6 `.cso`；运行时辅以轻量 `IniParams` 脏跳过 |
| **`ShaderRegex` 兼容** | 运行时 `unified_shader = 1` 将 DX11 汇编补丁投影到 `DxilPatch`，按候选特征整数打分（`min_score = 85`, `min_margin = 15`）动态改写游戏 DXIL | **版本级 `ShaderContract` + 离线/预验证 DXIL 模板槽位路由**：针对 ZZZ 固定几款角色主色/面部/描边 PS 预置精确契约与受控 DXIL 扩展变体，拒绝运行时盲猜 |
| **性能与内存表现** | 全量 `DescriptorShadow` 与 `ShimContext` 追踪在 30+ Mod 同屏大世界下 CPU 单线程与 RAM/VRAM 负担重，且保留了 StreamOut/二次蒙皮包袱 | **大世界性能天花板最高**：保留原生光追 BLAS 零爆炸、DLSS 零重投影污染、占卜屋 31 Mod 4K 光追高帧率基线 |

### 2.2 明确取舍：学什么、不学什么

- **坚决不照搬的部分**：
  1. **不做 `ShimContext` / `DescriptorShadow` 全局 DX11 状态模拟层**——这会直接破坏 `NativePaletteViews = 1` 的 CPU 热路径优化成果。
  2. **不做运行时全量纹理/缓冲上传哈希（`UploadHashGpu`）**——保持编译期把重活干完、运行时只跑极简静态调度的核心优势。
- **重点吸收并本土化的 4 项关键技术**：
  1. **基于字节码反射而非文件名的 Shader 分析（Dataflow & Reflection）**：编译字节码读 SRV/UAV/CB 寄存器签名与 `IniParams` 索引，彻底免疫文件名与标识符混淆。
  2. **Elementwise 1D Compute 脏缓存机制**：对仅依赖静态 Mod Buffer + 固定 `IniParams` 槽位的 1D 形态键/烘焙程序，参数未变时自动跳过 Dispatch。
  3. **声明式材质策略（`TexturePolicy` / `ShaderContract`）**：用结构化材质槽位契约替代写死的 `ps-t3..t7` 分支猜测。
  4. **64-bit 感知贴图哈希（`TextureDHash`）**：离线自动对齐 DX11 与 DX12 因压缩格式/Mip 差异导致 CRC32 不同的同源原版贴图。

---

## 3. DX12 原生 2.0 总体架构蓝图（职责重划）

核心设计哲学：**“运行时补齐零开销底层原语，离线侧升级为真正的 AST + 字节码反射图编译器，分级确定性交付。”**

```text
                        ┌───────────────────────────────────────────────────┐
                        │           原始 DX11 Mod (ZIP / 7z / 目录)          │
                        │     (*.ini 混淆/多命名空间 + *.hlsl + *.buf/*.dds)  │
                        └─────────────────────────┬─────────────────────────┘
                                                  │
                                                  ▼
┌───────────────────────────────────────────────────────────────────────────────────────────────────┐
│                         ModManager Converter.V4（离线确定性图编译器）                               │
│                                                                                                   │
│  [Pass 1: INI Lexer & AST]          [Pass 2: HLSL Bytecode Inspector]   [Pass 3: Asset Inspector] │
│  - 完整语法树 (Section/If/Run/Draw)  - d3dcompiler_47 反射 SM5 签名       - 精确实测 fileSize/verts │
│  - 命名空间符号表解析（零正则替换）    - 识别 t*/u*/cb* 维度与 IniParams    - TextureDHash 感知对齐   │
│  - 帧脉冲锁存识别与控制流规范化        - 区分“Mod自闭环”与“读游戏原生cb”    - Blend 4B/8B/16B/32B 校验│
│                 │                               │                               │                 │
│                 └───────────────────────────────┼───────────────────────────────┘                 │
│                                                 ▼                                                 │
│                           [Pass 4: Unified Mod Execution Graph (MEG)]                             │
│  - 统一有向无环图：ResourceNode ↔ ComputeDispatchNode ↔ OffscreenMrtNode ↔ PreSkinNode ↔ DrawNode │
│  - 自动拓扑接入：顶点变形 CS → PreSkin 前置链；离屏烘焙 PS/CS → Present 按需脏触发链                 │
│  - ShaderRegex 意图识别 → 匹配版本级 ShaderContract（Coverage 镂空 / 分层贴图 / MatCap 阵列）       │
│  - 不兼容特效（读游戏相机 cb0/cb1 的 GS 粒子/弹簧）安全剪裁 + 关联过渡状态变量自动钳位至静止完成态     │
│                                                 │                                                 │
│                                                 ▼                                                 │
│                     [Pass 5: DXC SM6 Codegen & Native V4 Package Emitter]                         │
│  - 调用内置 dxcompiler.dll + dxil.dll 预编译 SM6 .cso（可选保留经验证的 UTF-8 .hlsl）               │
│  - 产出标准 port_v2.ini + 结构化转换诊断清单 (.conversion-report.json) + 可选 Recipe 覆盖接口       │
└─────────────────────────────────────────────────┬─────────────────────────────────────────────────┘
                                                  │
                                                  ▼
┌───────────────────────────────────────────────────────────────────────────────────────────────────┐
│                    ProjectBunny d3d12.dll（零热路径损耗的 DX12 原生运行时原语）                      │
│                                                                                                   │
│  P1. Typed/Raw Buffer SRV 桥接（ps-t* 支持 Buffer<uint>，内置 Raw/Typed 自适应 LBS 蒙皮 CS）        │
│  P2. [Present] 离屏 MRT 完整语义支持（UnbindAllRenderTargets + set_viewport Resource + 状态屏障）   │
│  P3. IA/OM 安全防护（SetIndexBuffer 剥离 "ref " + caller-PSO 无自定义 PS 裸 SRC_ALPHA MRT 保护）    │
│  P4. 1D Compute / Offscreen Bake 参数脏跳过（追踪 IniParams 槽位签名，未变化帧 0 GPU Dispatch）     │
│  P5. Texture2DArray 严格维度替换 + ShaderContract 预验证 DXIL 扩展变体按需挂载                      │
└───────────────────────────────────────────────────────────────────────────────────────────────────┘
```

---

## 4. 模块一：`d3d12.dll` 需补齐的 5 项原生兼容原语（详细规格）

所有新增原语均遵循**铁律**：**未启用对应特性的常规 Draw / PreSkin 热路径零分支膨胀、零锁竞争、不回退 `NativePaletteViews = 1`。**

### 4.1 原语 P1：图形管线 `Buffer<T>` SRV 绑定与蒙皮顶点流格式自适应

- **痛点溯源**：`Night Vine` 的 5-MRT 烘焙像素着色器 `s005.hlsl` 通过 `ps-t*` 读取 3 个 `Buffer<uint>`（`b032/b033/b034.buf`）；形态键计算着色器 `s002.hlsl` 输出 `RWBuffer<uint>`（`R32_UINT`），而 `generic_lbs_skin_dx12.cso` 仅接受 `StructuredBuffer<Vertex>`（`stride = 40`）。
- **C++ 运行时与内置 Shader 改造点**：
  1. 在 `DX12PresentCommandLists.cpp` / `DX12DrawTextureCaptureUtils::ReadNamedView` 中扩展非纹理命名资源分支：当绑定到 `vs-t*` / `ps-t*` 的 Mod `[Resource*]` 为 `Buffer` / `StructuredBuffer` / `ByteAddressBuffer`（含指定 `format = DXGI_FORMAT_R32_UINT` 等 Typed Buffer）时，按其 `format` 或 `stride` 创建合法的 `D3D12_SRV_DIMENSION_BUFFER` 描述符并拷入瞬态 GPU 描述符堆，不再返回 `OtherResource` 失败。
  2. 新增内置蒙皮着色器变体 `generic_lbs_skin_raw40_dx12.cso`（输入 `ByteAddressBuffer SourceVertices : register(t0)`，按 `i * 40` 字节偏移 `asfloat(Load3/Load4)` 读取 40B 顶点，输出标准 `RWStructuredBuffer<Vertex>`）。同时在 `d3d12.dll` 创建 Buffer SRV/UAV 时，若资源声明了 `type = Buffer` / `RWBuffer` 且被绑定到 `ByteAddressBuffer` 反射槽位，自动生成 `DXGI_FORMAT_R32_TYPELESS` + `D3D12_BUFFER_SRV_FLAG_RAW` 视图。
- **直接收益**：像 `Night Vine` 的 `s002.hlsl` 和 `s005.hlsl` **无需修改一行 HLSL 算法代码，也无需将 `.buf` 转码为 `.dds` 纹理**即可原生编译运行。

### 4.2 原语 P2：`[Present]` 离屏多渲染目标（MRT）语法完全兼容

- **痛点溯源**：`DX12PresentCommandLists.cpp` 的 `CanRunAtPresent` 预检此前要求所有 `o0..o7` / `oD` 操作必须内联在 `CustomShader` 内部（`element == true`）且值以 `Resource` 开头，导致标准 3DMigoto 惯用法 `run = BuiltInCommandListUnbindAllRenderTargets` 和 `o0 = set_viewport Resource101` 整段被拒。
- **C++ 运行时改造点**：
  1. 在 `BuildDx12PresentProgram` 中原生识别 `run = BuiltInCommandListUnbindAllRenderTargets`，将其语义等价展开为清空当前离屏程序的 `o0..o7 = null` 与 `oD = null` 状态。
  2. 在解析 `o0..o7 = ...` 绑定修饰符时，完整解析 `set_viewport` 与 `no_view_cache` 前缀（如 `o0 = set_viewport no_view_cache Resource101`），提取目标 `Resource101` 并置位 `useResourceViewport = true`（复用 `DX12CommandListExecutor.cpp:1545` 已有的按 `rtResources[0]` 宽高设置 Viewport 与自动 `SRV ↔ RTV` 屏障转换逻辑）。

### 4.3 原语 P3：IA 绑定 `"ref "` 规范化与 caller-PSO 裸 `SRC_ALPHA` MRT 保护

- **痛点溯源**：
  1. `DX12CommandListExecutor.h:7655-7663` 中 `SetIndexBuffer` 虽计算了剥离 `"ref "` 后的 `stripped` 名称，但传给 `AppendResourceViews` 的仍是原始 `action.resource`，致使 `ib = ref ResourceXXX` 查表失败并静默回退原版 IB。
  2. 无自定义 `ps` 的 `scope = caller` `CustomShader` 若写了裸 `blend = ADD SRC_ALPHA INV_SRC_ALPHA`，`DX12CustomShaderPipeline.h:632-641` 会将其广播覆写至大世界全部 GBuffer / MotionVector MRT。
- **C++ 运行时改造点**：
  1. `SetIndexBuffer` / `SetVertexBuffer` 统一向 `AppendResourceViews` 传递剥离修饰符后的规范资源名，并为 `ib = ref NonExistent` 输出一次性 `d3d12_log.txt` 明确告警而非静默吞错。
  2. 在 `DX12CustomShaderPipeline.h` 中增加保护规则：当 `CustomShader` 处于 `scope = caller`、未替换 `ps`、且使用未带 `[slot]` 下标的裸 `blend = ...` 时，**仅将混合覆盖应用到 `RenderTarget[0]`**（若 `NumRenderTargets > 1`，自动开启 `IndependentBlendEnable = TRUE` 并保持 `RenderTarget[1..7]` 原生写掩码/混合不变或对非主色 Pass 保护 MotionVector），从引擎底层杜绝 GBuffer/DLSS 污染。

### 4.4 原语 P4：确定性自闭环 Compute / 离屏烘焙的自动 `IniParams` 脏跳过

- **痛点溯源**：DX11 Mod 常在 `[Present]` 或每次 Draw 前无条件 `run = CustomShaderMorph` / `run = CustomShaderBake`。若每帧跑 4096×4096 5-MRT 烘焙或 31 万顶点变形，GPU 开销巨大；若让离线转换器用 INI 变量拼脏检查，遇到多参数数组（如 `IniParams[0..120]`）极易漏判或产生巨量 INI 代码。
- **C++ 运行时改造点（借鉴 `myparsleycat` Phase 2 Compute Cache 并扩展到离屏 Bake）**：
  - 支持在 `[CustomShader*]` 上声明可选元数据 `cache_on_iniparams = auto`（或由运行时根据 DXIL 反射自动推导）：
    - 条件：所有输入 `t*` 均为只读静态 Mod 资源（或版本号未变的持久 Mod 资源），输出 `u*` / `o*` 均为持久 Mod 资源（非 `compute_scope = command_list` 瞬态缓冲），且 Shader 未读取 `time` / 游戏原生 CB/SRV。
    - 机制：运行时通过 DXIL 反射记录该 Shader 访问的 `IniParams` 索引位图（若存在动态索引则保守哈希全部已写 `IniParams` 块）；每次触发时做一次 `O(K)`（通常 `K <= 8` 个 `float4`）内存比对，若输入资源代数（Generation）与对应 `IniParams` 位完全未变，**直接跳过本次 Dispatch / 离屏 Draw**，零 GPU 开销！

### 4.5 原语 P5：`Texture2DArray` 维度严格匹配落库主线

- 将已在 `Night Vine v4.2` 实机验证通过的 `DX12DirectDrawSrv.cpp` `Texture2DArray`（`DepthOrArraySize >= 1` + `SlotKey.viewDimension` 1:1 校验）正式纳入运行时主分支与 5 套 WARP 离线审计用例，原生支持 ZZZ 3.4+ 的 14 层丝袜/材质 MatCap 阵列（`ps-t7`）零开销替换。

---

## 5. 模块二：`ModManager` `Converter.V4` 图编译器详细设计

在 `src/ProjectBunny.Core/Services/ConverterV4/` 下建立全新独立命名空间，与现有 V3 并存直至全面超越验收，**绝不在旧 `V3ScheduleEmitter.cs` 上继续堆叠正则**。

### 5.1 目录与模块划分

```text
src/ProjectBunny.Core/Services/ConverterV4/
├── Ast/
│   ├── IniLexer.cs                 # 词法分析：保留行号、源文件、注释、节头、指令与表达式 Token
│   ├── IniAstNodes.cs              # 强类型语法树节点定义
│   ├── IniParser.cs                # 递归下降解析器（原生支持孤立 elif 恢复、嵌套布尔表达式 AST）
│   └── NamespaceResolver.cs        # 符号表级跨文件 namespace 作用域消解（彻底替代正则替换）
├── Reflection/
│   ├── D3dCompilerInterop.cs       # P/Invoke d3dcompiler_47.dll (D3DCompile + D3DReflect) 解析 DX11 HLSL
│   ├── DxcCompilerInterop.cs       # P/Invoke publish/runtime/dxcompiler.dll + dxil.dll 编译并签名 SM6 CSO
│   ├── HlslReflectionModel.cs      # ShaderStage, BoundResourceDesc(维度/步长/返回类型), IniParamsReadSet
│   └── HlslSemanticClassifier.cs   # 纯数据流分类器（零文件名依赖，100% 免疫 s001..s019 混淆）
├── Graph/
│   ├── ModExecutionGraph.cs        # 统一执行与资源依赖有向图 (MEG)
│   ├── PreSkinChainBuilder.cs      # 识别顶点生产链（静态 VB → Morph CS → PreSkin LBS CS → IB Draw）
│   ├── OffscreenBakeBuilder.cs     # 识别贴图生产链（静态 DDS/Buf → Present/Compute Bake → SetTextures）
│   ├── TemporalLatchPass.cs        # AST 级帧脉冲锁存识别与时间戳/窗口防抖重写
│   └── UnsupportedEffectPruner.cs  # 依赖游戏原生 cb0..cb4 特效的安全剪裁与过渡状态常量折叠
├── Contracts/
│   ├── ZzzShaderContractCatalog.cs # ZZZ 版本级角色 PS 契约与 ShaderRegex 语义映射表
│   ├── ShaderRegexIntentMatcher.cs # 解析原 Mod [ShaderRegex*] 的采样/丢弃/混合意图
│   └── PerceptualTextureMatcher.cs # 64-bit TextureDHash 离线计算与原版贴图跨 API 对齐
└── Emit/
    ├── V4IniCodeGenerator.cs       # 从规范化 AST + MEG 纯净序列化输出 port_v2.ini（< 600 行干净代码）
    ├── ConversionRecipe.cs         # 可选声明式覆盖补丁 (recipe.json)，供 2% 极端特化 Mod 微调
    └── V4DiagnosticReport.cs       # 结构化转换报告（保留项 / 自动桥接项 / 降级剪裁项 / 置信度）
```

### 5.2 Pass 1：强类型 INI AST 与符号表消解（消灭全部控制流正则）

1. **核心 AST 节点模型（`IniAstNodes.cs`）**：
   - `IniDocumentNode` → `IReadOnlyList<IniSectionNode>`（携带 `Namespace`、`SourcePath`、`LineSpan`）
   - `IniSectionNode`（细分 `ConstantsSection`、`PresentSection`、`KeySection`、`TextureOverrideSection`、`CustomShaderSection`、`CommandListSection`、`ResourceSection`、`ShaderOverrideSection`、`ShaderRegexSection`）
   - 函数体语句树 `StmtNode`：
     - `IfChainStmt`（`Branches: List<(ExprNode? Condition, List<StmtNode> Body)>`）——在语法解析期，若在块顶层遇到无前驱 `if` 的 `elif cond`，Parser 直接生成首分支带 `Condition` 的 `IfChainStmt` 并记一条结构化 Info，从根源消灭“孤立 `elif` 误删导致多部件叠画”问题。
     - `VarAssignStmt`（区分 `Pre`/`Post`、全局变量 `$var`、跨命名空间变量 `$\Ns\var`、局部 `local $x`、`IniParams` 槽位 `x88`/`y100`）
     - `ResourceBindStmt`（统一建模 `lhsSlotOrResource`、`BindMode { Direct, Ref, Copy, UnlessNull, SetViewport }`、`rhsTarget`）
     - `RunCallStmt`（目标解析为符号表中的 `SectionSymbol` 指针，而非裸字符串）
     - `DrawStmt`（`DrawIndexed` / `Draw` / `Auto` / `Dispatch`）
     - `RenderStateStmt`（`handling`、`blend`、`alpha`、`write_mask`、`depth_*`、`cull`、`topology`）
2. **符号表级命名空间消解（`NamespaceResolver.cs`）**：
   - 第一遍扫描注册每个文件的 `namespace` 与全限定符号（变量、Resource、CommandList、CustomShader）。
   - 第二遍直接在 AST 引用节点上绑定目标符号对象，最后统一生成无冲突扁平唯一名。这使 `Night Vine` 中 `b.ini`（`namespace = NightVineRoster`）与主 `a.ini` 的跨空间读写 `$nvr_*` 100% 精确闭合，绝不会像正则那样误伤子串或漏掉反斜杠路径。

### 5.3 Pass 2：基于字节码反射的 HLSL 语义分类（彻底免疫命名混淆）

不再看 `.hlsl` 叫什么名字，也不搜注释或变量名。`HlslSemanticClassifier` 直接用 Windows 系统自带的 `d3dcompiler_47.dll` 对原 Mod 的 SM5 HLSL 做一次内存编译 + `D3DReflect`（耗时 `< 5 ms`/文件），按**输入输出拓扑签名**做精确数学分类：

| 类别枚举 | 精确字节码反射判定充要条件（与文件名完全无关） | V4 自动处置策略 | 对应 `Night Vine` 实例 |
| :--- | :--- | :--- | :--- |
| **`UiOverlay2D`** | 含 `vs`+`ps`；绑定的 `o0` 为 `bb`（Backbuffer）；无游戏原生 `cb0..cb4` 依赖；拓扑为 Quad/Strip/List（顶点数 3/4/6 或小常数） | 自动用 DXC 编译为 `vs_6_0`/`ps_6_0`，挂入 `[Present]` 尾段渲染 | `s001.hlsl` (`CustomShader002`) |
| **`SelfContainedOffscreenBake`** | `ps`（可带 Quad `vs`）或 `cs`；输出到 1~8 个持久 Mod `Texture2D`（`o0..o7` 或 `RWTexture2D u*`）；所有输入 `t*` 均为 Mod 自有 Texture/Buffer 且仅读 `IniParams` (`t120`) | DXC 编译为 SM6，标记 `cache_on_iniparams = auto`，保留在 `[Present]`（或脏触发），产出贴图接入材质路由 | `s005.hlsl` + `s015.hlsl` + `s007.hlsl`（5-MRT 4K 烘焙）、`s006.hlsl`（Mip 链） |
| **`VertexMorphCompute`** | `cs`；输出 `u0` 的字节总大小 `== 目标部位 VertexCount × PosStride (40B)`（无论声明为 `RWStructuredBuffer` 还是 `RWBuffer<uint>`）；输入 `t*` 引用了该部位的静态基础 Position 或 Delta Buffer + `IniParams` | DXC 编译为 `cs_6_0`，自动编排进该部位 `[CommandList_PreSkin_<Part>]` 头部；若输出为 `R32_UINT` 则自动衔接 `generic_lbs_skin_raw40_dx12.cso` 并启用脏跳过 | `s002.hlsl` (`CustomShader001`) |
| **`CustomLbsSkinning`** | `cs`；`t0/t1/t2` 中含骨骼矩阵缓冲（来自游戏 `vs-cb*` 或 `Buffer<float4>`）+ 静态 Position + Blend，输出蒙皮后 Position `u0` | 剥离原 DX11 蒙皮 Dispatch，提取其静态 Position/Blend 多变体资产，无缝托管至 DX12 原生 Single-PreSkin | 多变体自定义 LBS Mod |
| **`DynamicIbGenerator`** | `cs`；输出 `u0` 被下游 `Draw` 绑定为 `ib = ResourceXXX`（动态裁剪/溶解扫光索引生成） | 若全链路自闭环则编译保留；若下游耦合了需剥离的 GS 粒子过渡，则将过渡控制变量折叠为完成态（`0`），直连静态 `ib` | `s013.hlsl` (`SweepIndices`) |
| **`GameCbCoupledEffect`** | `vs`/`gs`/`ps`/`cs` 显式声明并读取了未由 Mod 赋值的 `cb0..cb4`（游戏相机/骨骼/材质原生常量缓冲），或使用了 DX12 角色管线不支持的 `gs` 粒子 | **精准外科剪裁**：仅摘除该 `CustomShader` 调用节点，保留主模型网格与贴图，并在 `V4DiagnosticReport` 中列出降级原因 | `s003/004`（弹簧物理）、`s008/009`（自定义描边）、`s010..012`（GS 溶解火焰）、`s014`（动态改 `ps-cb3`） |

### 5.4 Pass 3 & Pass 4：统一执行图（MEG）与 `Night Vine` 全自动映射推演

构建 `ModExecutionGraph` 后，用 `Night Vine v4.2` 原版未修改压缩包推演 V4 全自动处理闭环：

1. **混淆部位与缺失指纹定位**：
   - `Dx11ProfileMatcher` 结合已补全的 `eldreda.json`（含 `HairDecorX` `f22a9f08` 与 `眉毛` `e9ec2588`）匹配 5 个 3D 蒙皮部位 + 面部贴图；对 `b.ini` 中不属当前角色且仅写探针标志的 `8242fef3`（`SmallBodySeen`）自动识别为跨角色探针并静默旁路。
   - **资产步长实测铁律**：`AssetInspector` 强制通过 `fileByteLength / vertexCount` 计算每个部位 `vb1`（Texcoord）与 `vb2`（Blend）真实步长——自动算出艾尔妲披风 `b013.buf` 为 `765,624 / 31,901 = 24 B`（绝不盲猜 20 B）。
2. **5-MRT 4K 贴图烘焙链自动闭环**：
   - MEG 追踪到 `CustomShader028`（`s005.hlsl`）读取 25 张 DDS + 3 个 `Buffer<uint>`（`b032..b034`），输出 `o0..o4 = Resource101..105`。
   - 依托 `d3d12.dll` **原语 P1 + P2 + P4**，V4 编译器直接用 `dxcompiler.dll` 将 `s005.hlsl` + `s007.hlsl` 编译为 SM6，保留 `Buffer<uint>` 原生绑定，自动加上 `cache_on_iniparams = auto`，只在首次加载或菜单换装/换色改变 `IniParams` 时烘焙一次 4096×4096 贴图。
3. **形态键与 Single-PreSkin 自动串联**：
   - MEG 追踪到 `CustomShader001`（`s002.hlsl`）输出 `Resource044`（`314,537 × 40 B`），且 `Resource044` 在 DX11 中被绑为 Body 的 `vb0`。
   - `PreSkinChainBuilder` 自动生成：`[CommandList_PreSkin_Body]` → `run = CustomShader001`（带 `cache_on_iniparams = auto` 脏跳过）→ `run = CustomShader_Body_Skin`（选用 `generic_lbs_skin_raw40_dx12.cso` 读取 `Resource044` 写入 `Resource_Body_SkinnedOut`）。
4. **帧锁存防抖自动改写（`TemporalLatchPass`）**：
   - 在 `[Present]` AST 中匹配到经典的 DX11 在场检测模式（`$latch = $pulse` + `post $pulse = 0` 且 `$pulse` 由 3D Override 置 `1`），自动改写为 8 帧宽限计数器（或 `time - $seen < 0.25` 时间窗口），彻底根治 2D 菜单 5% 透明度残影闪烁。

### 5.5 Pass 4 专项：版本级 `ShaderContract` 与 `ShaderRegex` 意图映射

针对最难的 DX11 `[ShaderRegex*]`，V4 采用**“意图识别 + 版本级预验证契约映射”**双层机制，既不瞎丢导致黑块/无镂空，也不在运行时盲改未知 DXIL 引发崩溃：

1. **`ShaderRegexIntentMatcher` 离线识别 4 类标准语义意图**：
   - **Intent A — `AlphaCutout / CoverageDiscard`**：正则 `InsertDeclarations` + `Replace` 中包含采样高槽位贴图（如 `t44/t45`）并执行 `discard` / `clip`。
     - *V4 映射*：自动提取该遮罩贴图资源与通道，接入 `pb_core.ini` 的 `CommandList\PB\TTLDraw`（或 `RFXCutoutDepth + RFXCutoutColor` 硬件深度镂空通道）。
   - **Intent B — `MatCapArrayOverride`**：正则在角色主色 PS 中拦截尼龙/丝袜 MatCap 数组采样并重定向至高槽位 `Texture2DArray`（如 `Night Vine` 的 `ShaderRegex009` 注入 `d062.dds`）。
     - *V4 映射*：查 `ZzzShaderContractCatalog`（登记 ZZZ 3.4 主色 PS `36b2c3c37e57ca47` 的原生 MatCap 数组位于 `ps-t7`），依托 **原语 P5** 直接在主色 Pass（`ps == 1`）输出 `ps-t7 = ref Resource026`，并对配套的 `s014` 材质常数行缩放自动给出 HDR 切片增益补偿或预置契约选项。
   - **Intent C — `BakedMrtRouting`**：正则将主色 PS 的 Diffuse / Normal / Light / Material 采样源替换为动态烘焙出的高槽位 `Resource101..104`（如 `Night Vine` 的 `ShaderRegex001..004`）。
     - *V4 映射*：MEG 数据流追踪发现高槽位 `ps-t30..34` 绑定的正是 `OffscreenBake` 产出的 4 张标准 PBR/卡通贴图（Diffuse/Material/Light/Normal），直接将其重定向回 `Resource\PB\Diffuse / NormalMap / LightMap / MaterialMap` + `run = CommandList\PB\SetTextures`！**无需修改游戏一行原生 DXIL 就能 100% 还原动态烘焙贴图上身！**
   - **Intent D — `CustomProceduralOverlay`**：无法归入 A/B/C 的罕见逐像素数学注入。
     - *V4 映射*：若匹配 `ZzzShaderContractCatalog` 中预编译签名的扩展 `ps_6_0` 变体则挂载变体；否则安全降级并在 `V4DiagnosticReport` 中生成可供 `recipe.json` 挂载的精确钩子摘要。

### 5.6 跨 API 感知贴图哈希（`PerceptualTextureMatcher`）

- 为彻底解决纯贴图 Mod、妆容 Mod 与兄弟贴图归属因 DX11/DX12 贴图 CRC32 不同而漏配的问题：
  - 在 `FrameProfileExtractorService`（抓帧建档工具）导出角色 `profiles/<char>.json` 时，顺带为每个部位的原版 Diffuse / LightMap / MaterialMap 计算一个 **64-bit `dHash`（9×8 灰度横向梯度位图，仅 1 个 `ulong` 十六进制串）** 存入 Profile。
  - V4 转换纯贴图或未登记贴图哈希的 Mod 时，若精确哈希未命中，自动解码 Mod 贴图顶层 Mip 算 `dHash`，当汉明距离 `<= 6` 且同角色下唯一时自动精准归入对应部位与语义槽位。

---

## 6. 分级兼容能力目标与 `Recipe` 扩展机制

重构完成后，所有 DX11 Mod 在导入 `ModManager` 时将按确定性分级处理：

| 等级 | 覆盖占比预估 | 包含的 Mod 类型 | V4 处理结果 |
| :---: | :---: | :--- | :--- |
| **Tier 1** | ~85% | 常规网格替换、多变体热键、TTLib 半透明、RabbitFX 发光/镂空、纯贴图/妆容 | **100% 全自动无损直出**（零人工干预，零正则猜测错误） |
| **Tier 2** | ~13% | 混淆 INI/HLSL、自闭环 2D 交互菜单、多区域形态键 CS、实时多通道贴图烘焙（含 `Night Vine v4.2` 核心功能） | **全自动编译直出可玩完整包**（自动桥接 Buffer/MRT、自动串入 PreSkin、自动转换烘焙贴图路由与帧锁存防抖；对读游戏相机 CB 的次级粒子特效自动安全剪裁并报告） |
| **Tier 3** | ~2% | 强依赖游戏私有 `vs-cb0/ps-cb3` 偏移的物理解算或极端自定义光照 PS | 自动产出 **静态/烘焙保真基础包 + `.conversion-report.json`**，并支持读取同目录下的声明式 **`pb_recipe.json`**（仅几十行 JSON 指定槽位覆盖、HDR 增益系数或预编译 DXIL 补丁），无需手改数千行 `port_v2.ini`，同作者同模板系列 Mod 可直接复用同一份 Recipe |

---

## 7. 本地真实 Mod 全量语料库测试矩阵与差分验证体系（Corpus Harness）

**核心铁律**：**绝不允许只拿 `Night Vine v4.2` 一个 Mod 调解析器或验收转换器。** 社区 3DMigoto INI 存在极多野生方言（缺分号分隔线、孤立 `elif`、跨目录多层 `namespace`、混合括号布尔表达式、第三方 AGL/DMM 管理器槽位包装、空参 `drawindexed = , , 0` 等），AST 解析器与执行图必须在**本机全量真实 Mod 语料库**上通过自动化批量扫盘与 V3↔V4 语义差分比对。

### 7.1 本机三层真实语料池（总计 80+ 款跨 23 名角色原始包 + 已装基线）

直接复用本机现成三大目录，作为 `pbmm corpus-audit` 与 xUnit `[SkippableFact]` 本地语料回归集的输入源：

| 语料池 | 本机路径 | 样本规模与构成 | 核心验证职责 |
| :--- | :--- | :--- | :--- |
| **Pool A：管理器导入队列全量库** | `D:\ProjectBunny-Test\PendingMods\*\*` | **23 个角色目录、65+ 款原始 DX11 包**（涵盖 `Eldreda`、`Velina Airgid`、`Ye Shunguang`、`Yixuan`、`Yuzuha Ukinami`、`Evelyn Chevalier`、`Hoshimi Miyabi`、`Remielle Dan`、`Vivian Banshee` 等） | 验证 **100% 真实社区语法覆盖率**、跨角色指纹匹配稳定性、以及 V3 已跑通包的 **零回归等价性** |
| **Pool B：历史疑难/错包专项库** | `D:\ProjectBunny-Test\待测试mod\能转，但有错误的\`<br>`D:\ProjectBunny-Test\待测试mod\转不了\`<br>`PendingMods` 中带问题标注条目 | 约 **15 款历史典型踩坑包**：<br>- `维琳娜-龙女仆-脸跟头发不见了.7z`<br>- `耀佳音-旗袍-头发阴影不对.7z`<br>- `伊芙琳-兔女郎 / 海伦连衣裙（角色界面切人残影）`<br>- `波可娜-大大大（同伊芙琳残影）`<br>- `伊芙琳-逆兔子-yyzj（贴图错误）`<br>- `11号-紧身装甲士兵.7z`、`简-Exce / og-zzyj.7z`、`仪玄-沙滩夏日.7z` | 检验 V4 AST + 反射图能否**自动根治或精准诊断**此前 V3 转坏、漏部件、跨角色串残影或直接报错拦截的硬骨头 |
| **Pool C：线上已装运行基线库** | `...\ZenlessZoneZero Game\DX12ModManager\mods\*`<br>`%AppData%\XXMI Launcher\ZZMI\Mods\*` | 已装 **40+ 款 DX12 v3 实机包** + ZZMI 对照包 | 作为 V3↔V4 **语义差分审计（Semantic Diff）** 的黄金参照基线，确保已正常游玩的 40+ 款 Mod 升级 V4 后行为零退化 |

### 7.2 八大语法/管线代表性分层抽样标尺（必测 Archetypes）

除全量扫盘外，从本机语料库中锁定 **8 类不同架构流派的代表性样本** 作为每次提交必跑的分层标尺：

1. **混淆全栈渲染管线（5-MRT 烘焙 + 形态键 CS + 11 组 ShaderRegex + 2D 菜单）**：`Eldreda/Eldreda Sunbringer Night Vine full ver 4.2`
2. **滑块形变 + 多命名空间 UI 面板 + 字体/数字绘制**：`Ye Shunguang/Yeshunguang Touch of Dawnlight nude&half nude&slider V1.04`、`Yuzuha Ukinami/709208-Yuzuha_ Naughty Rebel`、`Robin/750612-Robin Mod Toggle GUI`
3. **TTLib 连续多段遮罩继承 + 野生孤立 `elif` / 脏分隔线**：`Eldreda/eldreda sunbringer - hot maid v11`
4. **3D caller-PSO 裸 `SRC_ALPHA` 混合（大世界 DLSS 虚影高危类）**：`Velina Airgid/velina - elf hot wife v23`
5. **纯贴图 / 妆容 / 发光小补丁（无 3D IB 网格，考验 `filter_index` 与 `TextureDHash`）**：`Velina Airgid/745386-Velina Glow Eyes`、`velina stardust makeup 11`
6. **Cosplay 跨角色借衣（标题含其他角色名，防指鹿为马）**：`Vivian Banshee/752911-Vivian wears Lindverne's Skin But Better`
7. **同 IB 多材质子部位（`MaterialGroup` 防串台）**：`Yixuan/599161-YiXuan Skin DECENSORED + Bottom Heavy`、`仪玄-沙滩夏日`
8. **跨角色切换残影 / 贴图错位疑难组**：`Evelyn Chevalier/伊芙琳-兔女郎`、`伊芙琳-逆兔子-yyzj`、`Pulchra Fellini/波可娜-大大大`、`维琳娜-龙女仆`

### 7.3 自动化批量语料验证工具（`pbmm corpus-audit`）四道关卡

在 Milestone 2 起就先在 `ProjectBunny.Cli` 中内置 **`pbmm corpus-audit <dir>`** 批量扫描命令（只读不改原包，十几秒扫完全部 80+ 个压缩包），强制执行四道自动化检查：

1. **Gate A — AST 无损解析与 Round-Trip 自洽（容错与恢复审计）**
   - 对语料库中全部 `.ini`（数万行野生配置）跑 `IniLexer` + `IniParser`：要求 **0 未捕获异常、0 死循环**。
   - 记录所有触发容错恢复的野生语法（如缺分号注释行、孤立 `elif`、非法空参数 `drawindexed`），输出统计表核对是否有合法 3DMigoto 指令被误判为 `UnknownStmt`。
   - **AST 序列化往返测试（Round-Trip）**：`Parse(ini) → FormatAst() → Parse()` 两次生成的语法树结构必须 100% 同构。
2. **Gate B — 全量 HLSL 真编译器普查（`d3dcompiler_47` + `DXC` 批量反射）**
   - 自动提取 80+ 个 Mod 包内的**所有 `.hlsl` 文件**，批量跑 `D3DCompile + D3DReflect` 与 `HlslSemanticClassifier`：
     - 输出全库 HLSL 分类分布表（多少个 `UiOverlay2D`、多少个 `VertexMorphCompute`、多少个 `OffscreenBake`、多少个 `CustomLbsSkinning`、多少个 `GameCbCoupledEffect`）；
     - 凡被归入可移植类（前 4 类）的 Shader，必须 **100% 通过内置 `dxcompiler.dll` SM6 编译且 0 错误**。
3. **Gate C — V3 vs V4 结构化语义差分（Semantic Diff Harness）**
   - 对 Pool A 中 V3 已成功转换的全部常规 Mod，同时跑 V3 与 V4，自动提取双方的**核心语义指纹**做结构化对比（而非脆弱的文本逐行 diff）：
     - 命中的 `(CharacterId, SkinId)` 与全部 `[TextureOverride_PreSkin_*]` / `[TextureOverride_*Draw]` 的 `(Hash, FirstIndex, IndexCount)` 集合；
     - 每个部件的 `VertexCount`、`PosStride`、`TexcoordStride`、`BlendStride` 与生成的 `.ib`/`.buf` 二进制 SHA256；
     - `[Key*]` 热键绑定的键位、循环变量值域与活跃门控条件；
     - 每个 Draw 分支下的语义贴图绑定目标与 `drawindexed` `(Count, Start, Base)` 三元组序列。
   - **判定准则**：凡 V3 与 V4 出现任何语义差异，必须在差分报告中逐条列明——只有确认为“V4 修复了 V3 旧 Bug（如剥离裸 `SRC_ALPHA`、修正 `vb1` 实测步长、补齐防抖锁存）”的差异才允许加入白名单放行，杜绝“修好复杂 Mod 却搞坏普通 Mod”。
4. **Gate D — 生成产物静态诊断零红线**
   - 全量 V4 产出的 `port_v2.ini` 必须 100% 通过 `PortIniValidator` 与 `ModDiagnosticService` 严格校验（0 未定义段落引用、0 悬空 Resource、0 重复全局变量、0 正斜杠路径）。

---

## 8. 平滑演进路线图与验收门禁（不破不立、双轨切换）

为确保现有 `ModManager` 随时可发版、零回归风险，严禁直接拆毁现有 `V3` 代码，按 **4 个独立里程碑（Milestone M1 ~ M4）** 推进：

### Milestone 1：`d3d12.dll` 五大原生兼容原语补齐（C++ 运行时侧）
- **开发内容**：在 `D:\ProjectBunny-preskin-pr` 实现第 4 节的 **P1 ~ P5**（图形 `ps-t*` 支持 `Buffer<T>` SRV、`generic_lbs_skin_raw40_dx12.cso`、`[Present]` `UnbindAllRenderTargets` + `set_viewport Resource`、`SetIndexBuffer` `"ref "` 剥离 + caller-PSO 裸 `SRC_ALPHA` MRT 保护、`cache_on_iniparams = auto` 脏跳过、`Texture2DArray` 正式合入）。
- **强制门禁**：
  1. 在 `runtime_audit.cpp` 与 `parity_tests_*.cpp` 为 P1~P5 各补齐开启 D3D12 Debug Layer 的真实 WARP GPU 渲染/回读断言；
  2. 5 套 `dx12_runtime_audit.exe` 全绿（0 错误）；
  3. 占卜屋门口 31 Mod 基准测试帧率零回退（保持 `~48+ FPS` / `NativePaletteViews = 1` 热路径零劣化）。

### Milestone 2：`ConverterV4` 前端地基 + 全量语料库 AST/HLSL 扫盘（`corpus-audit` Gate A & B）
- **开发内容**：在 `ModManager` 新建 `ConverterV4/Ast`、`ConverterV4/Reflection` 及 CLI `pbmm corpus-audit` 命令。
- **强制门禁**：
  1. **全量扫盘**：在 `PendingMods`（65+ 包）+ `待测试mod`（15+ 包）共 **80+ 款真实 Mod 语料库**上跑通 Gate A（AST 解析 0 崩溃 + Round-Trip 100% 同构，野生方言恢复率 100%）与 Gate B（全库自闭环 HLSL 分类准确且 DXC SM6 编译全绿）；
  2. **抗混淆单测**：在遮蔽文件名（`s001..s019.hlsl`）条件下，精确识别 UI / Morph / OffscreenBake / CustomLBS / GameCbEffect。

### Milestone 3：`ModExecutionGraph`、V4 代码生成与全库 V3↔V4 差分验收（Gate C & D）
- **开发内容**：实现 `Graph/`、`Contracts/` 与 `V4IniCodeGenerator.cs`；支持 `pbmm convert --converter v4` 与 `pbmm corpus-audit --compare-v3-v4`。
- **强制门禁**：
  1. 现有 **260 项回归单测**全绿；
  2. **全库差分审计（Gate C & D）**：65+ 款 `PendingMods` 常规包 V3↔V4 语义 0 意外回归，历史错包库（`伊芙琳残影`、`逆兔子贴图`、`龙女仆缺脸发`、`耀佳音头发阴影` 等）给出自动修复或精确根因诊断；
  3. **复杂标尺实机验收**：对 `Night Vine v4.2`、`叶瞬光 Touch of Dawnlight V1.04`、`柚叶 Naughty Rebel`、`维琳娜 elf hot wife v23` 等 8 大流派代表包执行零人工干预一键转换并进游戏 `F10` 实测通过。

### Milestone 4：离线 `TextureDHash`、默认切换 V4 与 V3 旧正则退役
- **开发内容**：合入 `PerceptualTextureMatcher` 与 `pb_recipe.json` 覆盖层；将 UI 默认转换引擎切至 `ConverterV4`，确认一个大版本周期全量语料与玩家反馈稳定后，整块归档移除 293 KB 的 `V3ScheduleEmitter.cs` 旧正则栈。

---

## 9. 下一步开工建议（待确认后再动手）

规划文档已补充全量真实 Mod 语料库验证方案并落盘。后续准备动手时，甚至可以把 **`Milestone 2` 的 `pbmm corpus-audit` 语料扫描器 + INI AST 解析器** 作为第一刀：先拿本机这 80+ 个真实 Mod 包把所有野生 INI 方言和 HLSL 形态一次性摸排建档，做到心里有 100% 的底，再写后续转换 Pass 与 C++ 运行时原语。
