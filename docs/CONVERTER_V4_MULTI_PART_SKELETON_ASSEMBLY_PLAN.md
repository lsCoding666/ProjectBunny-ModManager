# Converter V4 通用多部位骨骼合并（Multi-Part Skeleton Assembly）设计方案与实施计划

> **文档状态**：方案评审中（仅落盘设计计划，尚未修改生产代码）  
> **基线提交**：`ModManager @ 178215a`（323/323 xUnit 通过），`d3d12.dll @ d04f98f`  
> **适用范围**：Project Bunny DX12 Converter V4（`ProjectBunny.Core/Services/ConverterV4` 及 `Converter/Dx11ProfileMatcher.cs`）

---

## 1. 背景与问题抽象

在 DX11（ZZMI / 3DMigoto）生态中，越来越多高复杂度角色 Mod 采用**跨部位骨骼合并 + 自定义计算着色器管线**来突破游戏单部位骨骼数量上限或实现跨部位无缝权重过渡。这类 Mod 在单角色/单皮肤内呈现出一套高度规整、与具体 Mod/作者无关的通用计算图模式：

1. **多部位骨骼捕获（Multi-Part `vs-t0` Capture）**  
   在游戏原版预蒙皮阶段（`DRAW_TYPE == 1`），多个不同绘制部位（例如 `PartA` 45 根骨骼、`PartB` 216 根骨骼）分别通过 `ResourceSkelA = copy vs-t0`、`ResourceSkelB = copy vs-t0` 捕获各自的骨骼矩阵调色板。
2. **骨骼调色板汇编（Multi-Source Bone Palette Assembly）**  
   一个或多个 Compute Shader 将多个捕获到的骨骼缓冲（`Buffer<float4>` / `StructuredBuffer`）按区间拼接或重映射，写入一个合并后的全局骨骼缓冲（如 `45 + 216 = 261` 根骨骼，783 行 `float4`）。
3. **预蒙皮类型化顶点变形（Typed-Buffer Pre-Skin Vertex Morph / Resize）**  
   在蒙皮之前，通过 `RWBuffer<float>`（`R32_FLOAT`）等类型化 UAV 缓冲，结合稀疏增量表（Shape/BlendShape）或权重缩放表（Resize）对基础 Position 流执行纯静态/参数驱动的顶点变形（不依赖游戏深度图、不依赖 Geometry Shader）。
4. **基于合并骨骼的自研 LBS 蒙皮（Merged-Skeleton Custom LBS Skinning）**  
   Compute Shader 读取合并后的骨骼缓冲、变形后的 Position 流与 Blend 权重流（其中骨骼索引跨越多个原始部位，例如索引范围 `[0, 260]`），输出蒙皮后的顶点流并直接绑定到 3D Draw 阶段的 `vb0`（或 `vb3`）。
5. **伴生的不可移植扩展链（Dead CS Consumer Chains）**  
   部分 Mod 同时携带基于 Geometry Shader（GS）的屏幕态探测/物理交互子系统。当 V4 编译器在 Phase B 裁剪掉不兼容的 GS 阶段后，下游仅消费该 GS 所写 UAV 缓冲的 Compute Shader 链会变成“无存活写入者的死消费者”，若不级联裁剪，会在 DX12 下残留无效 Dispatch 甚至触发资源状态异常。

### 当前 Converter V4 的五大缺口

| 编号 | 所在模块 | 当前行为 | 导致的失败现象 |
| --- | --- | --- | --- |
| G1 | `HlslSemanticClassifier` | `BonePaletteRewriteCompute` 仅面向单源骨骼改写；`VertexMorphCompute` 主要覆盖 `RWByteAddressBuffer` / `RWStructuredBuffer`，对 `RWBuffer<float>` 类型化流与多源合骨识别不足 | 合骨 CS、类型化变形 CS、合骨 LBS CS 被归类为 `Unknown` 或回退为不支持的 Compute |
| G2 | `UnsupportedEffectPruner` | 仅单趟裁剪 GS 及直接引用已裁剪节的语句，未做基于 UAV 数据流的固定点死消费者传播 | GS 被裁后，下游 6–10 个纯消费其 UAV 的物理/交互 CS 残留，触发不支持 Compute 阻断或空跑 |
| G3 | `PreSkinChainBuilder` | 现有 `V4BonePaletteRewriteChain` 与 `V4PreSkinMorphChain` 假设「单部位捕获 → 单部位消费」，无法表达「多部位汇合屏障 → 共享合骨 → 多部位分发蒙皮」 | 无法把合骨与合骨 LBS 提升出 3D Draw 阶段，违背 DX12 Native 2.0 3D Draw 零 Compute Dispatch 约束 |
| G4 | `Dx11ProfileMatcher` | 骨骼越界检查（Lines 451–508）逐部位独立校验 `maxBoneIndex < singlePart.LiveBoneCount` | 跨部位共享合并骨架的 Mesh 被误判为“旧版骨架越界”，整个部位被跳过（模型缺块/隐身） |
| G5 | `V4IniCodeGenerator` | 缺少多部位 PreSkin 到达屏障状态机、`[Present]` 帧标志复位及持久化合骨/蒙皮输出缓冲发射逻辑 | 即使分类通过，也无法生成合法且帧间稳定的 DX12 `port_v2.ini` |

---

## 2. 设计原则与非目标

### 核心原则
1. **100% 通用图编译（Zero Hardcoding）**  
   严禁在编译器中匹配任何特定 Mod 名称、作者前缀（如 `LLMEXT`、`Remielle`、`LEWDHAND` 等）、节名关键词或 Shader 文件名。所有识别必须严格基于 **HLSL 字节码反射（DXBC/DXIL 资源绑定类型与拓扑）+ INI 数据流图（`copy vs-t0`、`cs-t*`、`cs-u*`、`vb0` 消费关系）**。
2. **纯编译器侧优先（Zero `d3d12.dll` Changes First）**  
   优先通过 Converter V4 生成完全符合 DX12 Native 2.0 规范的 `port_v2.ini` 完成闭环，不修改 `d3d12.dll`。仅当 Phase 4 真机验证确认 DX12 运行时对 `RWBuffer<float>` 直接绑定 IA `vb0` 存在不可绕过的驱动/状态限制时，才评估最小化桥接或单点 Runtime 适配（详见第 6 节风险预案）。
3. **不破坏既有 V4 管线与回归基线**  
   单部位 `V4PreSkinMorphChain`、`V4PostSkinMorphChain`、`V4BonePaletteRewriteChain`、`V4VbStreamPreSkinChain` 及 323 个现有单元测试必须保持 100% 绿灯，不改变非合骨 Mod 的输出形态。
4. **安全降级与可解释诊断**  
   若多部位合骨链路中存在无法静态解析的动态控制流或循环依赖，必须输出清晰的图诊断信息并安全降级，不静默吞错或生成损坏的 INI。

### 非目标（本阶段不做）
- 不支持将 DX11 Geometry Shader 物理/游标交互系统移植到 DX12（继续由固定点死消费者裁剪干净剥离）。
- 不在本阶段重构 V3 旧转换器；仅在 Converter V4 图编译管线中实现。

---

## 3. 核心数据流对比：DX11 vs DX12 Native 2.0

### DX11 原始执行时序（依赖 Draw 阶段内联 Compute）
```text
[PreSkin Phase (DRAW_TYPE == 1)]
  Part_A PreSkin ──► ResourceSkel_A = copy vs-t0
  Part_B PreSkin ──► ResourceSkel_B = copy vs-t0
  (Part_A 与 Part_B 触发顺序在不同角色/视角/帧间不固定)

[3D Draw Phase]
  Part_A Draw ──► run AssembleBonesCS(Skel_A, Skel_B -> MergedSkel)
              ──► run CustomLbsCS(MergedSkel, Pos_A, Blend_A -> SkinnedOut_A)
              ──► vb0 = ref SkinnedOut_A ; drawindexed(...)
  Part_B Draw ──► run AssembleBonesCS(...)  (重复/通过帧标志防重)
              ──► run CustomLbsCS(MergedSkel, Pos_B, Blend_B -> SkinnedOut_B)
              ──► vb0 = ref SkinnedOut_B ; drawindexed(...)
```

### DX12 Native 2.0 目标执行时序（PreSkin 屏障提升 + 3D Draw 零 Compute）
```text
[PreSkin Phase — 各部位独立捕获并触发共享屏障]
  [ShaderOverride_<Part_A>_PreSkin]
    ResourceSkel_A = copy vs-t0
    $v4_sa_<id>_cap_0 = 1
    run = CommandList_V4_SkelBarrier_<id>

  [ShaderOverride_<Part_B>_PreSkin]
    ResourceSkel_B = copy vs-t0
    $v4_sa_<id>_cap_1 = 1
    run = CommandList_V4_SkelBarrier_<id>

[Shared Barrier — 当所有必需部位到达时一次性完成变形 + 合骨 + 全部位蒙皮]
  [CommandList_V4_SkelBarrier_<id>]
    if $v4_sa_<id>_done == 0 && $v4_sa_<id>_cap_0 == 1 && $v4_sa_<id>_cap_1 == 1
      ; 1) 可选：拓扑排序后的纯静态/参数驱动 PreSkin 顶点变形（Shape / Resize）
      run = CommandList_V4_PreMorph_<id>
      ; 2) 多源骨骼调色板合并（Skel_0..Skel_N -> MergedSkel）
      run = CommandList_V4_Assemble_<id>
      ; 3) 对所有消费 MergedSkel 的部位执行自研 LBS 蒙皮（-> SkinnedOut_k）
      run = CommandList_V4_LbsSkin_<id>
      $v4_sa_<id>_done = 1
    endif

[3D Draw Phase — 严禁任何 Compute Dispatch]
  [TextureOverride_<Part_k>_Draw]
    vb0 = ref ResourceSkinnedOut_<k>
    (纹理/常量/混合状态绑定)
    drawindexed = ...

[Present Phase — 帧尾复位]
  [Present]
    post $v4_sa_<id>_cap_0 = 0
    post $v4_sa_<id>_cap_1 = 0
    post $v4_sa_<id>_done = 0
```

> **视锥剔除容错（单部位缺席保护）**：  
> `ResourceSkel_*`、`ResourceMergedSkel` 与 `ResourceSkinnedOut_*` 均为跨帧持久 GPU 缓冲。当某一帧个别部位被镜头裁切（其 PreSkin 未执行）时：
> - **方案 A（Phase 1–3 基线）**：屏障条件未全满足时跳过本帧重算，3D Draw 自动复用上一帧持久化 `ResourceSkinnedOut_*`，避免半截骨骼错位或炸模。
> - **方案 B（Phase 3 增强，可选开关）**：额外维护全局 `$v4_sa_<id>_ever_ready`（首次全员到齐后置 1，永不复位）；后续帧若仅部分部位到达，允许在已到达部位的 PreSkin 后直接用“本帧新骨骼 + 其余部位上一帧持久骨骼”执行增量刷新，保证可见部位在局部裁切视角下依然流畅随动。

---

## 4. 五大模块详细改造方案

### 模块一：HLSL 反射与语义分类扩展

**目标文件**：
- `src/ProjectBunny.Core/Services/ConverterV4/Reflection/HlslReflectionModel.cs`
- `src/ProjectBunny.Core/Services/ConverterV4/Reflection/HlslSemanticClassifier.cs`

#### 1.1 新增 / 扩展语义分类
1. **多源骨骼调色板合并（`BonePaletteAssembleCompute`）**
   - 在 `HlslSemanticCategory` 中新增 `BonePaletteAssembleCompute`（并加入 `IsPortableSelfContainedCategory` 白名单），或在现有 `BonePaletteRewriteCompute` 语义上显式区分「单源改写（1 个 `vs-t0` 捕获源）」与「多源合并（$\ge 2$ 个不同部位的 `vs-t0` 捕获源）」。
   - **推荐新增独立枚举值 `BonePaletteAssembleCompute`**，避免与现有单部位 `V4BonePaletteRewriteChain` 逻辑耦合。
   - **判定条件（严格基于反射 + INI 数据流）**：
     - 阶段为 Compute Shader（`cs_*`），无屏幕深度/RT/GS 依赖；
     - 至少存在 **2 个及以上** SRV 槽位（`Buffer<float4>` / `StructuredBuffer` / `ByteAddressBuffer`），其绑定资源均可回溯到不同 `DRAW_TYPE == 1` 钩子中的 `copy vs-t0`（且归属不同 Blend Hash / 部位）；
     - 存在 1 个 UAV 输出槽位（`RWBuffer<float4>` / `RWStructuredBuffer` / `RWByteAddressBuffer`），且该输出资源被下游 `CustomLbsSkinning` 或其他骨骼消费者作为 `cs-t*` 读取。
2. **类型化浮点顶点变形器（`VertexMorphCompute` 扩展）**
   - 放宽 `VertexMorphCompute` 识别条件，支持以下类型化 UAV 签名：
     - 写目标为 `RWBuffer<float>`（`R32_FLOAT`）或 `RWBuffer<float4>` / `RWStructuredBuffer` / `RWByteAddressBuffer`；
     - 读输入均为静态磁盘缓冲（`filename = ...`）、上游同级 `VertexMorphCompute` 的输出、或常量/参数（`IniParams` `t120` / `cb*`），**不读**游戏运行时深度图/RT/GS UAV，也**不读** `vs-t0` 骨骼缓冲；
     - 输出缓冲最终流向 `CustomLbsSkinning` 的 Position 输入或直接作为 `vb0` 静态顶点源。
3. **合并骨骼自研 LBS 蒙皮（`CustomLbsSkinning` 扩展）**
   - 在 `TryClassifySection` 中，将 `CustomLbsSkinning` 的骨骼输入来源判定由 `vsT0Captured.Contains(res)` 扩展为：
     `vsT0Captured.Contains(res) || assembledBoneBuffers.Contains(res)`。
   - 同时放宽顶点/权重输入与蒙皮输出视图类型，支持 `Buffer<float>` (Pos) + `Buffer<float>` (Blend) + `Buffer<float4>` (MergedBone) → `RWBuffer<float>` (SkinnedVB) 的纯类型化 LBS 管线（不再强求 `ByteAddressBuffer` / `StructuredBuffer`）。
   - 在分类结果元数据中标记 `UsesAssembledSkeleton = true` 及 `ConsumedBoneBufferResource`，供 `PreSkinChainBuilder` 精确建图。

#### 1.2 两趟流上下文收集（`CollectPackageFlowContext`）
因为「合骨 CS 的输出」是「合骨 LBS CS 的输入」，`CollectPackageFlowContext` 需支持两趟（或拓扑迭代）收敛：
- Pass 1：收集全部 `copy vs-t0` 源资源及其所属部位（BlendHash → `PartKey`）+ 静态磁盘文件资源集合。
- Pass 2：识别所有输入覆盖 $\ge 2$ 个不同 `vs-t0` 捕获源的 `BonePaletteAssembleCompute`，将其输出 UAV 记入 `AssembledBoneBuffers`；再识别消费 `AssembledBoneBuffers` 的 `CustomLbsSkinning` 以及为其提供变形后 Position 的 `VertexMorphCompute`。

---

### 模块二：固定点死消费者级联裁剪（Dead CS Consumer Pruning）

**目标文件**：
- `src/ProjectBunny.Core/Services/ConverterV4/Graph/UnsupportedEffectPruner.cs`

#### 2.1 问题根因
当 Phase B 裁剪掉不兼容的 Geometry Shader（如 `rzm_gs_probe.hlsl`）或不支持的屏幕探测 Shader 后，原本依赖该 GS 写入的中间 UAV 缓冲（如探测结果、视口布局、屏幕状态等）不再有任何存活写入者。若不向下游传播，后续 6–10 个纯 Compute Shader 仍会留在执行图中，既可能触发“未分类 Compute”阻断，也会在 DX12 下白白调度读全零缓冲的无效 CS。

#### 2.2 通用不动点裁剪算法
在 `UnsupportedEffectPruner.cs` 的 Phase B 裁剪主循环末尾引入**不动点迭代（Fixed-Point Cascade）**：

1. **分类资源来源**：
   - `ExternalSeedResources`：具备有效初始数据源的资源集合，包括：
     - 带 `filename =` 的磁盘静态资源；
     - 由游戏运行时捕获填充的资源（`copy vs-t0`、`copy vb*`、`copy ps-t*`、`ref vb*` 等）；
     - 系统/框架内置资源（`IniParams` `t120`、`StereoParams` `t125` 等）。
2. **构建存活写入映射**：
   - 遍历当前未被裁剪的 `CustomShader*` / `CommandList*`，记录每个非 `ExternalSeedResources` 缓冲的 `LiveWriters[resourceName]`（含 `cs-u*`、`u*`、`store` / `copy` 目标）。
3. **不动点迭代**：
   ```text
   do {
     changed = false
     for each surviving ComputeShader section S (非 UI / 非外部可移植白名单例外):
       for each SRV/UAV read resource R of S:
         if R not in ExternalSeedResources
            && LiveWriters[R] is empty
            && R was originally written by at least one PrunedSection:
           mark S as Pruned (reason: DeadConsumerOfPrunedProducer(R))
           remove S from LiveWriters of all UAVs written by S
           changed = true
           break
   } while (changed)
   ```
4. **安全性保障**：
   - 仅当资源 `R` **原本确实由某个已被裁剪的节写入过**（`WasWrittenByPrunedSection(R) == true`）且如今 `LiveWriters[R].Count == 0` 时，才触发级联裁剪——避免误伤依赖上一帧自反馈缓冲（self-feedback UAV）或动态条件写入的合法 CS。
   - 每次迭代单调减少存活节数，最坏复杂度 $O(|V| \cdot |E|)$，必然有限步终止。
   - 裁剪完成后，统一清扫调用方 `CommandList` 中指向被裁剪节的 `run = ...` 以及仅服务于被裁剪节的孤立 `cs-t*` / `cs-u*` / `Dispatch` 语句，并在诊断日志中汇总一条结构化说明（例如：`Pruned N dead consumer compute shader(s) cascading from pruned GS/unsupported producer(s)`）。

---

### 模块三：多部位骨骼汇编图与拓扑提升

**目标文件**：
- `src/ProjectBunny.Core/Services/ConverterV4/Graph/ModExecutionGraph.cs`
- `src/ProjectBunny.Core/Services/ConverterV4/Graph/PreSkinChainBuilder.cs`

#### 3.1 新增通用 IR 数据结构（`ModExecutionGraph.cs`）
在 `ModExecutionGraph.cs` 中新增与现有 `V4BonePaletteRewriteChain` 并列的 `V4MultiPartSkeletonAssemblyChain`：

```csharp
public sealed class V4MultiPartSkeletonAssemblyChain
{
    public string ChainId { get; init; } = "";                      // 确定性哈希/序号，如 "sa0"
    public List<V4SkeletonCaptureSource> CaptureSources { get; } = [];
    public List<V4PreSkinMorphStep> PreMorphSteps { get; } = [];    // 拓扑排序后的 Shape / Resize 等
    public V4ComputeDispatchNode AssembleNode { get; init; } = null!;
    public string MergedBoneBufferResource { get; init; } = "";
    public List<V4MergedLbsTarget> LbsTargets { get; } = [];
    public int TotalMergedBoneCount => CaptureSources.Sum(s => s.LiveBoneCount);
}

public sealed class V4SkeletonCaptureSource
{
    public string PartKey { get; init; } = "";
    public string BlendHash { get; init; } = "";
    public string DrawVbHash { get; init; } = "";
    public int LiveBoneCount { get; init; }
    public string TargetBoneResource { get; init; } = "";
    public int AssembleInputSlot { get; init; }                     // e.g., t0, t1
}

public sealed class V4MergedLbsTarget
{
    public string PartKey { get; init; } = "";
    public string DrawVbHash { get; init; } = "";
    public V4ComputeDispatchNode LbsNode { get; init; } = null!;
    public string InputPosResource { get; init; } = "";
    public string InputBlendResource { get; init; } = "";
    public string OutputSkinnedVbResource { get; init; } = "";
    public string BoundVbSlot { get; init; } = "vb0";               // vb0 / vb3
}
```

#### 3.2 图构建与拓扑排序（`PreSkinChainBuilder.cs`）
1. **识别合骨核心节点**：遍历已分类为 `BonePaletteAssembleCompute` 的所有存活节，反查其调用链（`CommandList` → 绑定的 `cs-t*` 缓冲 → 各自 `copy vs-t0` 所在的 Blend `TextureOverride`），组装 `CaptureSources`。
2. **反查下游合并骨骼 LBS 目标**：查找所有 `CustomLbsSkinning` 且 `ConsumedBoneBufferResource == MergedBoneBufferResource` 的节点，提取其输入 Position/Blend 资源、输出 `OutputSkinnedVbResource` 以及在 3D Draw 中绑定该输出缓冲的 `vb*` 槽位与 `DrawVbHash`。
3. **提取前置静态/参数顶点变形子图（`PreMorphSteps`）**：
   - 从每个 `LbsTarget.InputPosResource` 反向追踪，若某中间 Position 缓冲由一个或多个 `VertexMorphCompute` 写入（例如 `Shape` 写入 `WorkingPos`，`Resize` 原位读写 `WorkingPos`），则将该子图纳入 `PreMorphSteps` 并按读写依赖做拓扑排序（保持原 INI 中同资源多次原位改写的先后顺序）。
   - 若某 `PreMorphStep` 原本在 `[Present]` 或 `Draw` 阶段按条件执行（例如通过脏标志 `$dirty` 控制仅在滑块/开关变化时重算），保留其外层条件 guard，仅将执行位置提升至屏障内（或保留在 `[Present]` 若其完全不依赖骨骼且不与 PreSkin 冲突；优先统一放进屏障前置段以保证同帧顺序确定性）。
4. **3D Draw 阶段剥离**：标记已被提升的 `AssembleCommandList`、`LbsCommandList`、`PreMorphCommandList` 为 `HoistedToPreSkinBarrier`，在 3D Draw 代码生成时自动剔除对它们的调用，仅保留 `vb0 = ref <OutputSkinnedVbResource>`。

---

### 模块四：合并骨骼上限联动校验（消除部位误杀）

**目标文件**：
- `src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs`（Lines 451–508）
- `src/ProjectBunny.Core/Services/ConverterV4/ConverterV4Pipeline.cs`（调用协调层）

#### 4.1 现状问题
在 `Dx11ProfileMatcher.cs` 中，每个部位匹配后会读取其 Blend 缓冲中的最大骨骼索引 `maxBoneIndex`，若 `maxBoneIndex >= part.LiveBoneCount`，则认为该 Mod 是“旧版本骨架不兼容”，直接发出越界告警并**跳过该部位**。  
对于多部位合骨 Mod，例如：
- `Part4` 原版仅 45 根骨骼，但 Mod 网格中大量顶点引用了拼接在后面的 `Body` 骨骼（索引最高达 257）；
- `Body` 原版 216 根骨骼，但在拼接后骨骼整体偏移 +45（索引最高达 260）。  
二者均严格合法（$257 < 261$ 且 $260 < 261$），却会被单部位校验全部误杀。

#### 4.2 改造方案
1. **轻量级预扫描 / 二次复核**：
   - 在进入 `Dx11ProfileMatcher` 骨骼越界剔除前（或由 `Dx11ProfileMatcher` 返回候选越界部位 + `MaxBoneIndex`，交由 V4 图构建后做最终裁决），查询该部位是否属于某个有效的 `V4MultiPartSkeletonAssemblyChain`。
   - **推荐采用「软标记 + 合骨上限复核」两阶段模式**（解耦 `Dx11ProfileMatcher` 与完整 V4 图）：
     - `Dx11ProfileMatcher` 接受可选参数 `IReadOnlyDictionary<string, int>? mergedBoneCeilingByBlendHash = null`（由轻量级 `SkeletonAssemblyPreScanner` 从 INI `copy vs-t0` + 合骨 CS 输入槽位预先计算出各合骨组，或由 `Dx11ProfileMatcher` 延迟剔除）。
     - 若某部位参与了合骨组 $G$，其有效骨骼上限为：
       $$\text{effectiveBoneLimit}(p) = \sum_{q \in G} \text{liveBoneCount}(q)$$
     - 仅当 `maxBoneIndex >= effectiveBoneLimit(p)` 时，才真正判定为骨骼越界并跳过；若 `part.LiveBoneCount <= maxBoneIndex < effectiveBoneLimit(p)`，记录一条 `Info` 级日志（`Bone index {max} valid under multi-part merged skeleton ceiling {ceiling}`）并正常放行。
2. **防误放行约束**：
   - 仅当合骨组内**所有**源部位均成功匹配到当前角色皮肤的合法 `LiveBoneCount` 且合骨 CS 已被分类为可移植 `BonePaletteAssembleCompute` 时，才启用合并上限；否则严格回退到单部位 `LiveBoneCount` 校验。

---

### 模块五：DX12 `port_v2.ini` 代码生成与静态校验

**目标文件**：
- `src/ProjectBunny.Core/Services/ConverterV4/Emit/V4IniCodeGenerator.cs`
- `src/ProjectBunny.Core/Services/ConverterV4/Emit/PortIniValidator.cs`（或对应校验器）

#### 5.1 生成结构规范
对每个 `V4MultiPartSkeletonAssemblyChain`（记 ID 为 `sa0`, `sa1`, ...）：

1. **`[Constants]` 节**：
   - 声明每源部位到达标志 `global $v4_sa0_cap_0 = 0`、`global $v4_sa0_cap_1 = 0`、...
   - 声明帧完成标志 `global $v4_sa0_done = 0`（及可选 `$v4_sa0_ever_ready = 0`）。
2. **各源部位 `[ShaderOverride_<Part_i>_PreSkin]` 节**：
   - 注入 `ResourceSkel_<i> = copy vs-t0`；
   - 置位 `$v4_sa0_cap_<i> = 1`；
   - 调用 `run = CommandList_V4_SkelBarrier_sa0`。
3. **共享屏障 `[CommandList_V4_SkelBarrier_sa0]` 节**：
   - 校验所有必需源部位已到齐且本帧未执行：
     `if $v4_sa0_done == 0 && $v4_sa0_cap_0 == 1 && $v4_sa0_cap_1 == 1`
   - 依次执行：
     1. `PreMorphSteps`（按拓扑序，完整保留各步的 `IniParams` / `x*` 参数赋值与 `store`/`post` 恢复）；
     2. `AssembleNode`（绑定 `cs-t0..cs-tN = ref ResourceSkel_*`、`cs-u0 = ref ResourceMergedSkel`，执行合骨 `CustomShader`）；
     3. 各 `LbsTargets`（绑定 `cs-t0 = ref ResourceMergedSkel`、`cs-t1 = ref Pos`、`cs-t2 = ref Blend`、`cs-u0 = ref ResourceSkinnedOut_k`，按原 `IniParams` 如顶点数 `x0` 执行 LBS `CustomShader`，并在末尾清理 `cs-u0 = null`、`cs-t0..t2 = null` 防止 UAV/SRV 视图冲突）。
   - 置 `$v4_sa0_done = 1`。
4. **3D Draw `[TextureOverride_<Part_k>_Draw]` 节**：
   - 移除所有已提升至 PreSkin 屏障的 `run = CommandList*Merge*` / `run = CommandList*Skin*`；
   - 仅保留 `vb0 = ref ResourceSkinnedOut_<k>`（或 `vb3`）+ 纹理/常量/绘制调用，确保 **3D Draw 阶段零 Compute Dispatch**。
5. **`[Present]` 节**：
   - 注入 `post $v4_sa0_cap_0 = 0`、`post $v4_sa0_cap_1 = 0`、`post $v4_sa0_done = 0`。

#### 5.2 资源声明与视图兼容性规则
- `ResourceSkel_*`（`copy vs-t0` 目标）：保持原缓冲格式，持久化不每帧销毁。
- `ResourceMergedSkel`（合骨输出 UAV）：保留 `type = Buffer`、`format = R32G32B32A32_FLOAT`（或源 INI 声明格式）及容量。
- `ResourceSkinnedOut_*`（LBS 输出 UAV，同时作为 `vb0` 绑定）：
  - 在 DX11 INI 中通常同时声明或隐含 `type = Buffer` + `format = R32_FLOAT` + `stride = 40`（或由 `array` / `data` 推导）。
  - 代码生成器需确保输出资源声明符合 DX12 `d3d12.dll` 的持久化 UAV + VB 双重绑定约定（详见第 6 节风险 #1，将在 Phase 4 真机实测确认最优声明形态）。

#### 5.3 静态校验器新增门禁
在 V4 导出前校验中新增 3 条通用断言：
1. **3D Draw 零 Compute 门禁**：任何 3D Draw 节及其可达 `CommandList` 中不得存在指向 `BonePaletteAssembleCompute` / `CustomLbsSkinning` / `VertexMorphCompute` 的 `run = CustomShader*`。
2. **屏障变量闭环门禁**：每个 `$v4_sa*_cap_*` 与 `$v4_sa*_done` 必须在 `[Constants]` 声明、在 PreSkin 置位、并在 `[Present]` 中通过 `post` 复位。
3. **无悬空死消费者门禁**：被 `UnsupportedEffectPruner` 裁剪的任何节不得在最终 `port_v2.ini` 中残留 `run =` 引用。

---

## 5. 分阶段实施路线图（Phase 1 – Phase 4）

采用“先分类裁剪、再建图校验、后发码实测”的四阶段渐进推进策略，每个 Phase 独立可测、可回滚：

| 阶段 | 核心内容 | 涉及文件 | 完成标准 |
| --- | --- | --- | --- |
| **Phase 1：分类扩展 + 固定点死消费者裁剪** | 1. 新增 `BonePaletteAssembleCompute` 分类与两趟流上下文收集<br>2. 扩展 `VertexMorphCompute`（支持 `RWBuffer<float>`）与 `CustomLbsSkinning`（支持合骨产物 UAV + 类型化缓冲）<br>3. 在 `UnsupportedEffectPruner` 实现固定点死消费者级联裁剪 | `HlslReflectionModel.cs`<br>`HlslSemanticClassifier.cs`<br>`UnsupportedEffectPruner.cs` | 新增分类与级联裁剪单测全绿；全量既有 323 个单测无回归；对真实样本执行 `pbmm convert check` 时所有合法 CS 分类准确、所有 GS 衍生死消费者被干净剥离 |
| **Phase 2：合骨图 IR + 合并骨骼上限校验** | 1. 新增 `V4MultiPartSkeletonAssemblyChain` IR<br>2. 在 `PreSkinChainBuilder` 实现多源捕获识别、前置 `PreMorphSteps` 拓扑排序与合骨 LBS 挂载<br>3. 在 `Dx11ProfileMatcher` 接入合骨上限联动校验（`sum(LiveBoneCount)`） | `ModExecutionGraph.cs`<br>`PreSkinChainBuilder.cs`<br>`Dx11ProfileMatcher.cs`<br>`ConverterV4Pipeline.cs` | 合骨组内跨部位高骨骼索引不再被误判越界跳过；缺失任一源部位时正确回退单部位校验并报错；新增图构建与上限联动单测全绿 |
| **Phase 3：DX12 代码生成 + 静态校验门禁** | 1. 在 `V4IniCodeGenerator` 实现各源部位 PreSkin 捕获 + 共享屏障 `CommandList_V4_SkelBarrier_*` + `[Present]` `post` 复位 + 3D Draw 零 Compute 剥离<br>2. 落地 3 条静态校验门禁<br>3. 视需求评估开启「首帧屏障 + 后续帧容错增量刷新」 | `V4IniCodeGenerator.cs`<br>`PortIniValidator.cs` | 端到端合成测试生成的 `port_v2.ini` 满足全部门禁；真实 Mod 样本 `pbmm convert` 零错误完成并产出完整 `port_v2.ini` |
| **Phase 4：真实 Mod 端到端与 DX12 真机验收** | 1. 使用真实多部位合骨样本转换并导入游戏（热重载或重启校验）<br>2. 核查 DX12 日志无资源状态报错、无炸模/穿模/缺部位、形状滑块/缩放功能正常、UI 菜单正常、视锥边缘局部裁切不卡死 | `ConverterV4GraphCompilerTests.cs`<br>（仅当实测发现 Runtime 视图限制时评估 `d3d12.dll`） | 真机渲染与动作完全正常；补充端到端回归测试并归档文档 |

---

## 6. 潜在风险与回退预案

| 风险项 | 触发场景与影响 | 缓解 / 回退预案 |
| --- | --- | --- |
| **R1：`RWBuffer<float>`（`R32_FLOAT`）直接绑定 `vb0` 的 DX12 兼容性** | DX12 `IASetVertexBuffers` 需要 `StrideInBytes = 40`，而 `RWBuffer<float>` 的 UAV 视图使用 `Format = R32_FLOAT`（4B 元素）。若 `d3d12.dll` 资源创建或状态转换对「Typed Buffer UAV → Vertex Buffer」存在 stride 覆盖或 `D3D12_RESOURCE_STATE_UNORDERED_ACCESS → VERTEX_AND_CONSTANT_BUFFER` 同步缺口，可能导致网格全零或闪烁 | **优先编译器侧验证**：在 Phase 4 真机实测 `format = R32_FLOAT` 与 `stride = 40` 的组合行为；若存在 stride 冲突，备选方案 A 是在编译器侧自动生成/改写轻量 `RWByteAddressBuffer` 桥接（纯编译器，零 Runtime 改动）；备选方案 B 是在 `d3d12.dll` 单点允许 Typed Buffer 绑定 IA 时保留自定义 `StrideInBytes` 并补齐状态屏障 |
| **R2：视锥剔除导致个别源部位某帧未触发 PreSkin** | 镜头拉近（如特写上半身）时下半身 `Part4` 可能被游戏引擎剔除，导致 `$v4_sa0_cap_0` 当帧未置 1，严格全员屏障会跳过合骨与 LBS，导致可见的 `Body` 动作定格 | Phase 3 实现可选的**首帧全员屏障 + 后续帧容错更新**（`$v4_sa0_ever_ready == 1` 后，任一源部位到达即可复用其余部位上一帧持久骨骼并触发增量合骨/蒙皮），并通过真机特写镜头重点验证 |
| **R3：`PreMorphSteps` 存在跨帧脏标志或状态初始化依赖** | 某些 Shape / Resize CS 在 DX11 下依赖“首次执行从磁盘初始缓冲拷贝到工作缓冲，之后仅在滑块变动时运行” | 保留原始 `PreMorph` 条件分支与初始资源拷贝逻辑，仅将其触发时机迁移到安全 Compute 阶段（PreSkin 屏障前置段或 `[Present]`），严禁丢弃原条件 guard 或覆盖用户滑块变量 |
| **R4：固定点死消费者裁剪误伤合法自反馈 CS** | 若某合法 CS 的输入 UAV 仅由自身在上一帧写入（无外部磁盘源），朴素“无其他写入者即裁剪”会误杀 | 算法严格限定：仅当缺失写入者的资源 **明确曾被某个已裁剪节（如 GS/Unsupported Probe）写入过** 时才触发级联裁剪，彻底杜绝误伤 |
| **R5：多部位同帧多次 PreSkin（如阴影/反射/多 Pass）** | 同一部位在一帧内多次触发 PreSkin，重复执行合骨与 LBS 造成 GPU 浪费 | 通过 `$v4_sa*_done == 0` 帧内一次性锁防重，并在 `[Present]` `post` 统一清零，确保每帧至多执行一次完整合骨与蒙皮 |

---

## 7. 测试与验收清单

### 7.1 自动化单元测试矩阵（`ConverterV4GraphCompilerTests.cs` 等）
1. **分类测试**：合成含 2 个 `copy vs-t0` 源的合骨 CS + `RWBuffer<float>` 变形 CS + 消费合骨 UAV 的类型化 LBS CS，验证反射分类严格命中 `BonePaletteAssembleCompute` / `VertexMorphCompute` / `CustomLbsSkinning`（且使用随机混淆节名/文件名验证零硬编码）。
2. **固定点级联裁剪测试**：构造 `GS → UAV_A → CS_1 → UAV_B → CS_2 → UAV_C → CS_3` 链条与并存的合法自反馈 CS，验证 GS 被裁后 `CS_1..CS_3` 全部级联裁剪且合法自反馈 CS 完好保留。
3. **合并骨骼上限联动测试**：构造 `PartA (45 bones)` + `PartB (216 bones)` 合骨组，令 `PartA` 网格含索引 `257`、`PartB` 网格含索引 `260`：
   - 合骨有效时：双部位均放行，无越界跳过；
   - 索引设为 `261` 时：正确触发越界阻断/跳过；
   - 破坏合骨链路时：回退单部位上限并正确拦截。
4. **代码生成与门禁测试**：验证生成的 `port_v2.ini` 包含完整 `[Constants]` 标志、各源部位 PreSkin 捕获、共享屏障 `CommandList_V4_SkelBarrier_*`、`[Present]` `post` 清零，且 3D Draw 阶段零 Compute Dispatch。
5. **全量回归测试**：`dotnet test` 全套既有 323+ 用例 100% 通过。

### 7.2 典型真实样本端到端验证向量
- **样本**：`[LL] Remielle Ultimate Alpha - LEWDHAND Ver.zip`（蕾米埃尔 / 月夜密语面纱，单角色多部位合骨样本：45 骨 `LegsnBack` + 216 骨 `Body` = 261 合并骨骼 + `RWBuffer<float>` Shape/Resize 变形 + 合并骨骼 LBS + GS 衍生交互物理子系统）。
- **离线验证**：`pbmm convert` 零错误完成；`LegsnBack` 与 `Body` 双部位均成功匹配输出（零误杀）；所有 GS 衍生死消费者 CS 干净剥离；生成的 `port_v2.ini` 通过全部静态门禁。
- **真机验证**：导入游戏加载无报错；角色全身网格、动作随动、面部/体型变形滑块与 UI 菜单均正常工作；近景特写（单部位视锥裁切）不炸模、不卡死。
