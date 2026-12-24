# Converter V4 纯 IR 编译器解耦与薄后端改造计划（v2 修订版）

> **状态**: 已全部落地（Phase 0–5 全量实施完毕，378/378 单元测试全绿 + 全解决方案 0 警告构建 + 20-Mod 有序黄金门禁零回归）  
> **目标仓库**: `ProjectBunny.Core`（纯编译器侧改造，**零 `d3d12.dll` 运行时改动**）  
> **前置基线**: 327/327 单元测试基线 + 多部件骨架拼装 + 跨部件 `vs-cb1` 借用贴图回填 + `$pb_censor` 精确判定  
> **核心原则**: 不推倒重写、不停摆回归；先建单一真值 IR 契约（`V4CompiledPlan`），再渐进迁出语义 Pass，最终同时消除 **`V3ScheduleEmitter`（6,245 行）的正则发码** 与 **`V4IniCodeGenerator`（2,316 行）的发码后正则补丁**，将后端收敛为模块化、纯确定性的薄发射与打包层。

---

## 1. 现状诊断：为什么当前“V4 前端 + V3 后端 + V4 后补丁”频繁踩坑

### 1.1 代码体量与职责分布（2026-12-24 实测）

| 模块 | 文件 | 行数 | 当前实际职责 |
| :--- | :--- | ---: | :--- |
| V3 后端 | `Converter/V3ScheduleEmitter.cs` | **6,245** | 单体巨型类：`EmitPackage` 主函数本身达 **2,958 行**（L58–L3016），外加 ~3,228 行正则翻译/控制流重写/贴图/TTL/RabbitFX helper |
| V3 前端 | `Converter/Dx11ModFrontend.cs` | 1,889 | 纯正则 INI 解析 + ShapeKey / LiveMorph / TextureCompute / 经典 XXMI 同级贴图与同范围 IB 合并分析 |
| 匹配器 | `Converter/Dx11ProfileMatcher.cs` | 1,470 | 指纹匹配、多角色/多皮肤路由、跨部件 `so0` 识别（当前只消费 `Dx11FrontendIr`） |
| 资产升级 | `Converter/Dx11AssetUpgrader.cs` | 812 | IB R32→R16 压缩、Blend 步长升级、Face 36B→48B、`so0` 合并 CS |
| V4 发射与后补丁 | `ConverterV4/Emit/V4IniCodeGenerator.cs` | **2,316** | Overlay VFS 序列化 + 调 `V3ScheduleEmitter.EmitPackage` + **发码后 10+ 轮整文件正则文本手术**（PreSkin/PostSkin/BonePalette/MultiPart/VbStream 链注入、烘焙注入、缺失段补发、SkinActive 守卫、Globals 补齐） |
| V4 图 Pass | `ConverterV4/Graph/PreSkinChainBuilder.cs` | 3,239 | 形变/物理/多部件骨架拼装 PreSkin 改写 |
| V4 图 Pass | `ConverterV4/Graph/UnsupportedEffectPruner.cs` | 2,178 | 不支持 Shader 剪枝与死分支剥离 |
| V4 图 Pass | `ConverterV4/Graph/OffscreenBakeBuilder.cs` | 1,306 | 离屏烘焙链重建 |
| V4 图基础 | `ConverterV4/Graph/ModExecutionGraph.cs` | 478 | AST 节点图、资源流上下文、按引用替换段语句 |
| V4 其他 Pass | `SaveRestoreEliminationPass` / `TemporalLatchPass` | 442 | Save/Restore 消除、帧锁存防抖 |

### 1.2 四大结构性痛点

1. **“四次解析 / 拼接”信息断层**：
   ```
   源 VFS ─(1. AST 解析)→ ModExecutionGraph ─(V4 前置 Passes)→ BuildNormalizedOverlayVfs(打平回纯文本)
          ─(2. 正则再解析)→ Dx11ModFrontend / Dx11ProfileMatcher
          ─(3. 行级正则翻译)→ V3ScheduleEmitter.EmitPackage / TranslateDrawBody ─→ 初版 port_v2.ini
          ─(4. 整文件正则手术)→ V4IniCodeGenerator.Apply*Chains / Ensure* ─→ 终版 port_v2.ini
   ```
   V4 前端在 AST 与字节码反射阶段已经拿到了完整的资源生产-消费关系、贴图作用域与跨段引用，却在序列化回纯文本 Overlay VFS 后全部丢失；更糟的是，`V3ScheduleEmitter` 落盘后再由 `V4IniCodeGenerator` 把 `port_v2.ini` 读成字符串，用正则反解析 `[CustomShader_*_Skin]` / `[CommandList_PreSkin_*]` 并反复文本插桩，导致任何上游格式微调都可能击穿下游正则。

2. **语义变换与文本发射强耦合**：
   `V3ScheduleEmitter.cs` 内部有 6 类本应属于编译中端（IR Pass）的复杂语义逻辑被写死在字符串拼接过程中：
   - `RelocateCrossPartVsCb1BorrowedDraws`（L5170–L5425）：用行数组与 `depthAt[]` 括号深度计数做跨部件借用搬运；此前因拿不到结构化贴图作用域，导致 Vivian 下半身搬运到 `HeadA` 后丢失 `BodyA` 肤色贴图。
   - `TranslateDrawBody`（L3017–L4013，996 行）：同时混杂贴图翻译、**TTL 透明状态机（`ttlFlowStack`、mask/channel/invert 跨分支追踪）**、**RabbitFX 包装路由**、`ib/vb*` 重命名与 `drawindexed` 重映射。
   - `OptimizeTranslatedDrawBody` + `ExpandCompoundBooleanIfBlocks`（L4014–L4545，532 行）：文本级布尔 DNF 展开与死分支优化。
   - `TranslateSiblingTextureBody` + `TranslatePureTextureBody`（L4546–L4750）：三套并行的贴图翻译路径，容易出现某条路径漏同步。
   - `PartitionPresentBodies` + `DebouncePresentFrameLatches` + `EnforceCharacterActiveKeyGating`（L4751–L5689）：基于字符串切片的 `[Present]` 拆包与按键守卫重写，曾与 V4 的 `TemporalLatchPass` 职责重叠。
   - `StripUnmergedSo0BorrowBlocks` + `UnwrapMirroredSo0SkipGuards` + `RewriteDx11DrawConditionPredicates`（L5826–L6033）：文本级条件剥离与重写。

3. **V3 / Auto 双引擎路径并存的风险**：
   尽管 `AppSettings.DefaultConverterEngineMode` 已默认切至 `V4`，但 `Dx11AutoConverterService.AnalyzePreflightWithMode` 的 `Auto` 模式与 `V3` 模式（以及大量既有单元测试）仍绕过 V4 Passes 直接调用 `Dx11ModFrontend -> Dx11ProfileMatcher -> V3ScheduleEmitter.EmitPackage`。若直接从 `V3ScheduleEmitter` 删改方法，会在过渡期静默破坏 `Auto`/`V3` 模式。

4. **运行时启发式缺少静态真值兜底**：
   `pb_core.ini` 中的 `CommandList\PB\SetTextures` 同时承担 **Color / Outline / Shadow 多 Pass 路由**、`FlatNormalMap` 兜底、`GlowMap` 槽位探测与 `$pb_censor` 偏移判定；其中 `$pb_censor` 仅靠观察 `ps-t5->format` / `ps-t7` 尺寸猜测，缺乏 Profile 侧静态真值提示位（例如曾将 Vivian 头发 `ps-t5->format == 99` 的 `LightMap` 误判为和谐层）。

---

## 2. 目标架构：单一真值 IR + 模块化薄后端

### 2.1 目标数据流（一次解析，全程结构化，零发码后正则手术）

```
源 Mod (ZIP / 文件夹)
  │
  ▼ [Stage 1: Frontend — 唯一解析入口]
ModSourceVfs + IniParser + NamespaceResolver + HlslSemanticClassifier + V4SemanticAnalyzer
  │  产出: ModExecutionGraph (全量 AST + HLSL 字节码反射 + ResourceFlowContext
  │         + ShapeKey / LiveMorph / TextureCompute / ClassicXXMI 语义索引)
  ▼ [Stage 2: Pre-Match Graph Passes — 与角色 Profile 无关的纯结构规范化]
  │  Pass 0a: SaveRestoreEliminationPass    (Save/Restore 消除)
  │  Pass 0b: UnsupportedEffectPruner       (不支持 Shader / 非 IB UAV / 死分支剪枝)
  │  Pass 0c: PreSkinChainBuilder           (形变 / 物理 / 骨骼重排 / 多部件骨架拼装分析)
  │  Pass 0d: OffscreenBakeBuilder          (离屏烘焙链分析)
  ▼ [Stage 3: Matching — 直接消费 AST，彻底淘汰 BuildNormalizedOverlayVfs]
Dx11ProfileMatcher.Match(ModExecutionGraph, profiles)
  │  产出: V4CompiledPlan 骨架 (MatchedPartGraph：部位归属、DX12 哈希映射、Subpart 范围、
  │         按 IniSectionNode 实例持有的 Draw / PureTex / PreSkin 映射)
  ▼ [Stage 4: Post-Match V4 IR Passes — 确定性顺序，全部操作结构化 IR / AST]
  │  Pass 1: CrossPartBorrowPass            (vs-cb1 借用搬运 + 显式源贴图作用域随行 + so0 借用规划)
  │  Pass 2: GeometryMergePass              (条件几何 / 多 IB / 跨部件 so0 合并 + 辅助 UV + UncoveredSkip 规划)
  │  Pass 3: DrawLoweringPass               (贴图归一化 + TTL 透明状态机降级 + RabbitFX 路由 → LoweredDrawIr)
  │  Pass 4: PresentAndControlFlowPass      (Present 拆分、帧锁存防抖、Active 按键守卫、AST 表达式 DNF 化简、SkinActive 守卫)
  │  Pass 5: PreSkinPlanAssemblyPass        (统一组装基础 PreSkin + Morph/PostSkin/BoneRewrite/MultiPart/VbStream/Bake 计划)
  │  Pass 6: IrVerificationPass             (发射前不变量门禁，拦截悬空资源/未配对控制流/缺贴图作用域/重复段覆盖/索引越界)
  ▼ [Stage 5: Modular Thin Emitter & Packager — 纯确定性打印与资产落盘，零正则回扫]
ConverterV4/Emit/ (替代 V3ScheduleEmitter + V4IniCodeGenerator 后补丁):
  │  - V4PreSkinEmitter.cs                  (统一打印 PreSkin CS / 骨架拼装 / 形变链 / 烘焙链，零事后正则插桩)
  │  - V4DrawEmitter.cs                     (纯机械打印 LoweredDrawIr / PureTex / Present / Key / Constants / CommandList)
  │  - V4AssetPackager.cs                   (调 Dx11AssetUpgrader 转换 .ib/.buf/.dds/.cso，去重拷贝并打包 ZIP)
  ▼
PortIniValidator (黑盒静态零错误自检) → DX12 安装包
```

### 2.2 V3 / Auto 过渡策略（绞杀者模式 / Strangler Fig）

为避免重构期间出现“两套后端互相踩踏”或静默破坏 `Auto`/`V3` 模式，采用 **并行薄后端渐进切流** 策略：
- **Phase 0 拍板并冻结**：`Auto` 模式在 V4 覆盖全部场景后统一收口到 V4（或将 `Legacy V3` 显式标记为只读兜底并冻结 `V3ScheduleEmitter` / `Dx11ModFrontend`，不再往里面做破坏性删改）；
- **Phase 1–4 在 `ConverterV4/Emit/` 下新建模块化薄后端**，按 Phase 逐步把 V4 转换链路从“委派给 `V3ScheduleEmitter` + `V4IniCodeGenerator` 补丁”切到新 `V4CompiledPlan` 管线；
- **Phase 4 验收通过后**，统一清理已被替代的 `V4IniCodeGenerator` 后补丁与 `V3ScheduleEmitter` / `Dx11ModFrontend` 冗余逻辑（或仅保留最小只读兼容壳）。

### 2.3 模块边界红线（架构宪法）

| 改动类型 | 唯一合法落点 | 严禁落点 |
| :--- | :--- | :--- |
| 控制流改写、DNF 化简、多段 `[Present]`、`if/endif` 裁剪、SkinActive 守卫 | `ConverterV4/Graph/PresentAndControlFlowPass.cs` | 任何 Emitter / `V4IniCodeGenerator` 字符串补丁 |
| 跨部件借用（`vs-cb1` / `so0` / `vb0`）、多角色骨架拼装 | `CrossPartBorrowPass` / `PreSkinChainBuilder` | `V3ScheduleEmitter` / `V4DrawEmitter` |
| 贴图归一化、`TTL` 透明状态机、`RabbitFX` 路由 | `DrawLoweringPass` | 文本正则替换 |
| PreSkin 链（基础 / Morph / PostSkin / BoneRewrite / MultiPart / VbStream / Bake）调度组装 | `PreSkinPlanAssemblyPass` + `V4PreSkinEmitter` | 事后正则修改已生成的 `port_v2.ini` |
| 原版角色/皮肤槽位真值与哈希映射 | `profiles/*.json` + `skin-probe` | 编译器硬编码 |
| 运行时 Pass 区分（描边/阴影/着色/和谐槽位） | `Dx12ModService.cs` (`pb_core.ini`) | 绕过 `SetTextures` 硬写 `ps-t*` 或单个 Mod 补丁 |
| 二进制 `.ib`/`.buf`/`.dds` 转换与 ZIP 打包 | `Dx11AssetUpgrader` + `V4AssetPackager` | Graph Pass |

---

## 3. 核心中间表示（`V4CompiledPlan`）与 AST 基础设施设计

### 3.1 `V4CompiledPlan` 契约

在 `ConverterV4/Graph/` 中引入显式契约 `V4CompiledPlan`，作为 Matching + V4 IR Passes 与薄发射器之间的唯一接口：

```csharp
internal sealed class V4CompiledPlan
{
    public required ModExecutionGraph Graph { get; init; }
    public required CharacterProfile SelectedProfile { get; init; }
    public required CharacterSkinProfile SelectedSkin { get; init; }
    public required AutoConvertPreflightReport Report { get; init; }

    // 1. 每个部位的统一 PreSkin 计划（合并原 V3 基础 PreSkin + V4 5类链 + 烘焙注入，杜绝发码后正则修补）
    public List<CompiledPreSkinPlan> PreSkinPlans { get; } = [];

    // 2. 每个已匹配 Draw 段的降级后执行计划（已包含跨部件借用、贴图作用域、TTL/RabbitFX、多 IB 计划）
    public List<CompiledDrawPlan> DrawPlans { get; } = [];

    // 3. 匹配到的 PureTex / Skip / FlagOnly / UncoveredSkip 计划
    public List<CompiledPureTexPlan> PureTexPlans { get; } = [];

    // 4. 规范化后的 Present / 延迟 PreSkin / Key / Constants / 可达 CommandList & CustomShader
    //    全部按对象实例保序持有，禁止按段名 Dictionary 覆写
    public List<IniSectionNode> PresentSections { get; } = [];
    public List<IniStmtNode> DeferredPreSkinComputeStmts { get; } = [];
    public List<IniSectionNode> KeySections { get; } = [];
    public List<IniStmtNode> MergedConstantsStmts { get; } = [];
    public List<IniSectionNode> ReachableHelperSections { get; } = [];

    // 5. 显式资源依赖清单（经所有 Pass 剪枝与重写后仍存活的 Buffer / Texture / Shader）
    public HashSet<string> LiveResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 6. 发射前不变量检查报告
    public List<V4DiagnosticEntry> VerificationDiagnostics { get; } = [];
}

internal sealed class CompiledDrawPlan
{
    public required IniSectionNode SourceSection { get; init; }
    public required CharacterPartProfile TargetPart { get; init; }
    public required PartDrawRange TargetRange { get; init; }
    public VbGroupInfo? VbGroup { get; init; }

    // 专用 Lowered Draw IR 节点树（不污染通用 IniStmtNode，由 V4DrawEmitter 纯机械打印）
    public required IReadOnlyList<LoweredDrawOp> Operations { get; init; }

    // 显式记录每个绘制段内的贴图作用域切换元数据（供 IrVerificationPass 校验）
    public required IReadOnlyList<TextureScopeBinding> TextureScopes { get; init; }

    // 可选：多 IB 合并或跨部件 so0 合并的静态二进制计划
    public GeometryMergePlan? GeometryMerge { get; init; }
}
```

### 3.2 AST 基础设施补齐要求

核查现有 `ConverterV4/Ast/IniParser.cs`（L240–L300）可知，`IniParser.FormatStmt` 目前打印 `IniIfChainStmt` 时只输出 `br.ConditionRaw`（不读取 `ConditionAst`），打印 `IniAssignmentStmt` 时只输出 `RightRawValue`。因此在进入 IR 变换前需补齐两项基础能力：
1. **新增 `IniExprPrinter`**：支持从 `IniExprNode` 确定性打印回规范 3DMigoto 表达式，让 `FormatStmt` 在 `ConditionAst != null` 时优先按 AST 打印（或统一由表达式重写器生成规范文本），防止 AST 变换与输出文本脱节；
2. **高阶降级节点与原始 AST 分层**：像 `TextureScopeBinding`、`SetTexturesFlushOp`、`TtlDrawOp`、`RfxDrawOp` 等降级语义建模为 `LoweredDrawOp`，不硬塞进原始 `IniStmtNode`，避免污染现有 `PreSkinChainBuilder` / `ModExecutionGraph.CollectRunTargets` 等既有 AST 遍历器。

---

## 4. 五阶段渐进式实施路线（理顺依赖，每阶段独立可测、可回滚）

### Phase 0：基线冻结、有序 Golden Corpus 门禁与 V3 退场拍板（预计 0.5–1 天）

在动任何架构代码前，先锁死回归门禁并划清边界：

1. **提交当前已验证修复**（多部件骨架拼装 + Remielle 头发/多 `[Present]` + Vivian 跨部件贴图/`$pb_censor`），补充 2 项 Vivian 回归单测（跨部件 `vs-cb1` 借用带源贴图、`ps-t5->format == 99` 非和谐槽位不误偏移），确保全量单元测试全绿。
2. **建立有序语义指纹快照（Golden Corpus Gate）**：
   - 基于现有 `V4CorpusAuditService`，选定 15–20 个覆盖全特性矩阵的代表性 Mod（基础单部件、多角色合体 Remielle、跨部件 `vs-cb1` 借用 Vivian、2D 菜单叶瞬光、TTL 纱质、RabbitFX、多 IB 条件几何、ShapeKey/LiveMorph、旧版 `this =` 贴图、离屏烘焙、纯 UI 包）；
   - **关键要求**：快照不仅记录 `success` / `errorCount` / `matchedMeshCount` / 存活资源数，还必须按每个 Draw 段提取**有序语义事件流指纹**：
     - `(条件分支路径, SetTextures 冲刷时的有效 Resource\PB\* 绑定快照, 绑定 ib, drawindexed 参数序列)`；
     - 这样才能自动捕捉“贴图在 `drawindexed` 之后才冲刷”“跨部件借用贴图污染宿主后续绘制”等顺序类回归（无序 `HashSet` 抓不到）。
3. **拍板 V3 / Auto 边界**：
   - 冻结 `V3ScheduleEmitter` / `Dx11ModFrontend` 原路径（供现有 Legacy 单测与紧急回退使用），新重构全部落在 `ConverterV4` 的 `V4CompiledPlan` + `ConverterV4/Emit/` 渐进切流；同时明确后续 `Auto` 模式向 V4 收口的时间点。

---

### Phase 1：先建 IR 契约——AST 语义抽取 + `Dx11ProfileMatcher` 直吃 AST + `V4CompiledPlan` 骨架（预计 2 天）

**目标**：**先消除“Overlay VFS 打平 + `Dx11ModFrontend` 二次正则解析”**，打通 `ModExecutionGraph -> Dx11ProfileMatcher -> V4CompiledPlan` 结构化数据流，为后续所有 Post-Match Pass 提供合法的 AST 与 Profile 上下文。

- **新增落点**：
  - `ConverterV4/Graph/V4SemanticAnalyzer.cs`（在 AST 上替代 `Dx11ModFrontend` 的非文本分析：`VbGroup`、变体提取、`ShapeKeyPipelines`、`LiveMorphPipelines`、`TextureComputeShaders`、`AttachClassicXxmiSiblingTextures`、`CoalesceSplitSameRangeIbDraws`、`IbWrapperHasDrawAuto/Skip`）
  - `ConverterV4/Graph/V4CompiledPlan.cs`（`V4CompiledPlan` / `CompiledDrawPlan` / `CompiledPreSkinPlan` / `LoweredDrawOp` 基础类型）
  - `ConverterV4/Ast/IniExprPrinter.cs`（`IniExprNode` 确定性打印器）
- **改造点**：
  - 为 `Dx11ProfileMatcher` 新增直接消费 `ModExecutionGraph` + `V4SemanticAnalyzer` 产物的入口，输出持有 `IniSectionNode` 实例引用的匹配结果；
  - `V4ConverterService.BuildGraphAndMatch` 在此阶段不再调用 `V4IniCodeGenerator.BuildNormalizedOverlayVfs` 和 `Dx11ModFrontend.Parse`；
  - 过渡期兼容层：允许 `V4CompiledPlan` 先桥接调用旧发射逻辑，确保此阶段只换前端匹配通道、输出与 Golden Corpus 100% 一致。
- **验收标准**：
  - V4 链路彻底消除 `BuildNormalizedOverlayVfs → Dx11ModFrontend.Parse` 二次解析；
  - 全量单测 + Golden Corpus 有序指纹 100% 零退化。

---

### Phase 2：跨部件借用与几何合并 Pass 上移（`CrossPartBorrowPass` + `GeometryMergePass`）（预计 1.5–2 天）

**目标**：在 Phase 1 已打通的 `V4CompiledPlan`（已有 AST + Profile 匹配结果）之上，迁入最易丢上下文的跨部件借用与几何/多 IB 规划逻辑。

- **迁出逻辑来源**：
  - `V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws`（L5170–L5425）
  - `V3ScheduleEmitter.StripUnmergedSo0BorrowBlocks`（L5826–L5893）
  - `V3ScheduleEmitter.UnwrapMirroredSo0SkipGuards`（L5908–L5992）
  - `V3ScheduleEmitter.EmitPackage` 内的多 IB 检测、跨部件 `so0` 合并规划、辅助 UV (`vb1`) 物化规划、Uncovered Subpart Auto-Skip 规划
- **新增落点**：
  - `ConverterV4/Graph/CrossPartBorrowPass.cs`
  - `ConverterV4/Graph/GeometryMergePass.cs`
- **实现要点**：
  1. 直接遍历 `IniSectionNode` 与 `IniIfChainStmt` 树，定位 `ResourceX = copy vs-cb1` 生产者与 `vs-cb1 = ResourceX` 消费者，按 AST 节点切分被借用子块（彻底告别 `depthAt[]` 手工括号计数）；
  2. **显式贴图作用域随行**：直接读取消费者段已结构化的 `SiblingTextures` 与前置贴图绑定，生成 `TextureScopeBinding` 随迁入块一起进入目标段；若宿主段在迁入块之后仍有自身绘制，自动插入宿主贴图恢复指令；
  3. 产出结构化 `GeometryMergePlan`（多 IB / `so0` 合并及 `drawindexed` 重映射表），交由 `Dx11AssetUpgrader` 纯字节执行。
- **验收标准**：
  - Vivian 下半身肤色、Ellen 跨部件借用、Rina `so0` 借用、多角色合体 Remielle、Belle 多变体 UV 全部通过单测与 Golden Corpus。

---

### Phase 3：绘制降级与控制流 Pass 上移（`DrawLoweringPass` + `PresentAndControlFlowPass`）（预计 2–2.5 天）

**目标**：终结 `TranslateDrawBody`（996 行）、三套并行贴图翻译以及所有文本级控制流/Present/按键守卫重写。

- **迁出逻辑来源**：
  - 贴图翻译：`TranslateSiblingTextureBody` + `TranslatePureTextureBody` + `TranslateDrawBody` 中的 `this =` / `ps-t*` / `ZZMI` / `SlotFix` / `FlatNormalMap` / `EmptyGlowMap` / `SetTextures` 延迟冲刷；
  - **TTL 与 RabbitFX 降级**：`TranslateDrawBody` 中的 `ttlFlowStack` 透明遮罩状态机、跨 CommandList TTL 参数传播、RabbitFX 绘图包装与重置；
  - 控制流与 Present：`OptimizeTranslatedDrawBody`、`ExpandCompoundBooleanIfBlocks` / DNF、`PartitionPresentBodies`、`DebouncePresentFrameLatches`、`EnforceCharacterActiveKeyGating`、`RewriteDx11DrawConditionPredicates`，以及 `V4IniCodeGenerator.ApplySkinActiveGuardToPureTex` / `EnsurePbActiveAndDeclaredGlobals`。
- **新增落点**：
  - `ConverterV4/Graph/DrawLoweringPass.cs`（输出 `LoweredDrawOp` 列表：贴图绑定、作用域切换、`SetTextures` 冲刷点、TTL/RabbitFX/DrawIndexed 调用）
  - `ConverterV4/Graph/PresentAndControlFlowPass.cs`（整合 `TemporalLatchPass`，基于 `IniExprNode` + `IniExprPrinter` 做 DNF 展开、死分支消除、多 `[Present]` 分区与防抖、`$active` 按键门控、`$pb_skin_active` 守卫）
- **验收标准**：
  - 所有贴图/TTL/RabbitFX/复杂复合布尔条件/多 `[Present]` 单测全绿；
  - Golden Corpus 中全部代表性 Mod 的有序 Draw 事件流指纹 100% 等价或更优。

---

### Phase 4：统一 PreSkin IR 发射 + `IrVerificationPass` + 模块化薄后端定型（预计 2 天）

**目标**：**消灭“第四次解析”（`V4IniCodeGenerator` 的 10+ 轮发码后正则文本手术）**，在落盘前建立不变量门禁，并正式定型模块化薄后端。

- **新增落点**：
  - `ConverterV4/Graph/PreSkinPlanAssemblyPass.cs`：把原 V3 基础 PreSkin（VB 变体、ShapeKey/Anim/LiveMorph、Blend 升格、SkinnedOut 池化策略）与 V4 五类高级链（`PreSkinMorph` / `PostSkinMorph` / `BonePaletteRewrite` / `MultiPartSkeletonAssembly` / `VbStreamPreSkin`）及离屏/计算烘焙计划统一汇编为 `List<CompiledPreSkinPlan>`；
  - `ConverterV4/Graph/IrVerificationPass.cs`：发射前强制不变量门禁；
  - 模块化薄后端（`ConverterV4/Emit/`）：
    - `V4PreSkinEmitter.cs`：按 `CompiledPreSkinPlan` 一次性生成标准 PreSkin CS / 骨架拼装 / 烘焙段，**零事后正则修补**；
    - `V4DrawEmitter.cs`：按 `CompiledDrawPlan` / `LoweredDrawOp` / `PresentSections` 纯机械打印 `port_v2.ini`；
    - `V4AssetPackager.cs`：按 `LiveResourceNames` 调用 `Dx11AssetUpgrader` 做 `.ib` R32→R16、Blend 8B/16B→32B、Face Texcoord 36B→48B、`.dds`/`.cso` 去重拷贝与 ZIP 打包。
- **`IrVerificationPass` 强制不变量检查清单**（聚焦编译器内部语义，与黑盒语法检查 `PortIniValidator` 互补不重复）：
  1. **零悬空资源/段引用**：所有引用的 `Resource*` / `CommandList*` / `CustomShader*` 必须在 `LiveResourceNames` 或 `ReachableHelperSections` 中存在，或为合法内置 `Resource\PB\*`；
  2. **零丢失贴图作用域**：任何经 `CrossPartBorrowPass` 迁入的绘制块，若源段与宿主段贴图集合不同，其前必须存在显式贴图重绑与 `SetTextures` 冲刷，且不得污染宿主段后续绘制；
  3. **零同名段静默覆写**：校验 `[Present]` / `[Constants]` / `[Key*]` 段实例数量与有效语句完整性；
  4. **零残余 DX11 专有语义**：校验 Lowered IR 中不存在裸 `this =`、`vs-cb1 = copy`、已被剪枝的 `vb*`/`ps-u*` 引用；
  5. **顶点/索引边界自检**：所有 `drawindexed = count, start, base` 与 `.ib` 字节长度、`.buf` 顶点数及 `R16/R32` 格式严格一致。
- **验收标准**：
  - V4 全链路彻底脱离 `V3ScheduleEmitter.EmitPackage` 与 `V4IniCodeGenerator` 的事后字符串正则替换；
  - 新薄后端三文件职责清晰、零正则语义猜测，全量单测 + Golden Corpus + 实机测试全绿；
  - 评估将 `Auto` 模式完全收敛至 V4，随后择机退役旧 `V3ScheduleEmitter` 与 `Dx11ModFrontend`。

---

### Phase 5（独立可并行）：Profile 静态贴图槽位真值提示位（预计 1 天）

**目标**：消除 `pb_core.ini` 运行时启发式（如 `$pb_censor`）的格式误判风险，**同时完整保留 `CommandList\PB\SetTextures` 的多 Pass 路由能力**。

- **关键约束**：`Dx12ModService.cs` 中的 `CommandList\PB\SetTextures` 不仅判定 `$pb_censor`，还承担 **主着色 Pass / 描边 Pass（`ps == 2/4` 或 `ps-t4->format == 53/54/56`，Diffuse 在 `ps-t2`、LightMap 在 `ps-t3`）/ 阴影 Pass 区分**、`FlatNormalMap` 兜底与 `GlowMap` 槽位探测。因此**严禁绕过 `SetTextures` 直接在 Draw 段硬编码 `ps-t3..t7`**。
- **方案**：
  1. 扩展 `profiles/*.json` 的 `CharacterPartProfile.TextureSlotMap`（及可选 `CensorSlotLayout` 元数据），在 `skin-probe` 采集角色皮肤指纹时顺手记录每个部位着色 Pass 各 `ps-t*` 槽位的原生 DXGI 格式、分辨率与语义角色（Diffuse / Normal / LightMap / MaterialMap / Censor / Glow）；
  2. 在 `pb_core.ini` 的 `CommandList\PB\SetTextures` 中增加显式静态提示变量（如 `$pb_censor_hint`：`0` = 静态确认为无和谐偏移，`1` = 静态确认为有和谐偏移，`-1` = 未知，回退到现有格式/尺寸启发式，调用后自动重置为 `-1`）；
  3. `DrawLoweringPass` 在为已知角色部位生成 `run = CommandList\PB\SetTextures` 前写入对应静态提示位；未知角色保持 `-1` 走启发式兜底。
- **收益**：对已知角色做到 **100% 确定性槽位判定且不破坏描边/阴影多 Pass 路由**，新角色继续由 `pb_core.ini` 自动兜底。

---

## 5. 阶段总览与预期收益

| 阶段 | 核心产出 | 消除的架构债 | 风险等级 | 依赖关系 |
| :--- | :--- | :--- | :---: | :--- |
| **Phase 0** | 提交基线修复 + 有序指纹 Golden Corpus + V3/Auto 边界拍板 | 锁定回归基线，避免双引擎踩踏 | 极低 | 无 |
| **Phase 1** | `V4SemanticAnalyzer` + `Dx11ProfileMatcher(AST)` + `V4CompiledPlan` + `IniExprPrinter` | **彻底消除 Overlay VFS 二次正则解析** | 中 | Phase 0 |
| **Phase 2** | `CrossPartBorrowPass` + `GeometryMergePass` | 消除 `depthAt[]` 文本搬运与 `so0`/多 IB 文本修补 | 低 | Phase 1 |
| **Phase 3** | `DrawLoweringPass`（贴图 + TTL + RabbitFX）+ `PresentAndControlFlowPass` | 消除三套贴图翻译、TTL 文本状态机、正则 DNF 与 Present 切片 | 中 | Phase 2 |
| **Phase 4** | `PreSkinPlanAssemblyPass` + `IrVerificationPass` + 模块化薄后端（`V4PreSkinEmitter` / `V4DrawEmitter` / `V4AssetPackager`） | **彻底消除 `V4IniCodeGenerator` 发码后正则手术**，脱离 `V3ScheduleEmitter` | 中 | Phase 3 |
| **Phase 5** | `skin-probe` + `TextureSlotMap` + `$pb_censor_hint` 提示位 | 消除已知角色 `$pb_censor` 启发式误判，保留多 Pass 路由 | 低 | 独立可并行 |

---

## 6. 纪律与回滚策略

1. **一阶段一提交（One Phase = One Clean Commit）**：每个 Phase 结束必须跑通 `dotnet test` 全绿 + Golden Corpus 有序指纹零退化 + 至少 2 个代表性 Mod 实机验证（如 Remielle 多角色合体 + Vivian 跨部件借用）后立即提交，保证随时可安全回滚到上一阶段。
2. **禁止顺手混改无关模块**：每个 Phase 只迁出清单中列明的具体职责，不顺手修改 `d3d12.dll` 或无关 UI 代码；Phase 1–4 期间保持 `V3ScheduleEmitter` 稳定可回退，直到 Phase 4 全量切流验证通过后再清理旧路径。
3. **新增能力零特例硬编码**：所有 Pass 严格基于 AST 结构、HLSL 字节码反射与 Profile 通用指纹，严禁出现任何 Mod 名、作者名、角色名或特定 Shader 文件名硬编码。
