# Converter V4 纯 IR 重构与百套 Mod 实机验证大改说明（v2.4.0 → v2.5.0）

> **迭代跨度**：`e9b93cf`（`v2.4.0`）→ `v2.5.0`（共 30+ 次架构与专项修复提交）  
> **测试规模**：单元测试 **322 → 402（+80 项合成回归单测，全部 Release 100% 通过）**；**100 套真实社区 DX11 Mod**（99 套全量测试库 + 星见雅虚狩套 v1）逐批实机验证收官；沉淀 **31 篇通用排障知识条目**（[`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md) `KB-001` ~ `KB-031`）。  
> **运行时约束**：全程 **零修改 `d3d12.dll` C++ 运行时**（沿用 `v2.4.0` 黄金基线 `d04f98f`），**零破坏 `V3ScheduleEmitter.cs` 历史兼容入口**。

---

## 一、这次大改解决了什么核心问题？

在 `v2.4.0` 之前，Converter V4 虽然有 AST 解析器和执行图前端，但中后端仍然深度耦合在 V3 的字符串正则重写与 2,270 行的巨型单体 `V4IniCodeGenerator.cs` 上，面对真实社区高复杂度 DX11 Mod 时存在四类系统性瓶颈：

1. **字符串级重写脆弱、牵一发而动全身**：多 INI 命名空间、`if/elif/else` 嵌套、跨部件借用 `so0`/`vb0`、离屏烘焙与 2D UI 菜单交织在一起，改一处正则经常破坏另一批 Mod。
2. **缺少端到端语义回归护栏**：重构中后端时只能靠零散单测，无法量化对真实高难 Mod 群是否发生行为漂移。
3. **社区旧版/复杂 Mod 的长尾痛点集中爆发**：
   - 贴图类：旧版 XXMI `LightMap`/`MaterialMap` 互反、跨部件借用贴图漏绑/串槽、同长度同名多目录贴图覆盖、DBMT 注释多子部件贴图丢失、`this = null` / `BodyGlow` 污染面部导致黑脸；
   - 渲染/材质类：大世界透纱丝袜变厚黑、鞋色与角色界面/战斗不一致、斗篷背面描边/色差、Modding Studio 2D 调色面板黑屏或滑块失灵；
   - 变形/蒙皮类：跨部件 `copy so0` 借用网格爆面、2-stage 形态键/裙摆乱飞、48B 骨骼重写与 stride-4 变形流异常、无定义 IB 悬空绑定；
   - 控制流/热键类：命名空间 `$active` 倒计时防抖被误过滤、瞬态 `$active` 变身标志失控、复合 `DRAW_TYPE == 1 && $var` 多变体死码、独立子 INI 的 RabbitFX 发光丢失。
4. **反虚化槽位偏移缺少静态真值**：`$pb_censor` 依赖运行时启发式探测，缺乏来自角色指纹的确定性静态提示。

---

## 二、架构大改：6 阶段纯 IR 图编译器落地（Phase 0 ~ Phase 5）

```mermaid
flowchart LR
    A["ModSourceVfs / IniParser<br/>(AST + 注释保留 + NamespaceResolver)"] --> B["ModExecutionGraph<br/>(MEG + HLSL 反射)"]
    B --> C["V4SemanticAnalyzer<br/>(AST 语义分析)"]
    C --> D["Dx11ProfileMatcher.MatchFromGraph<br/>(V4CompiledPlan IR)"]
    D --> E["CrossPartBorrowPass<br/>(AST 跨部件借用与 BorrowedSo0)"]
    E --> F["GeometryMergePass<br/>(纯 IR 几何合并)"]
    F --> G["DrawLoweringPass<br/>(LoweredDrawOp IR + DDS 纠偏 + RabbitFX/TTL)"]
    G --> H["PresentAndControlFlowPass<br/>(Present / UI / Active 控制流)"]
    H --> I["PreSkinPlanAssemblyPass<br/>(PreSkin 计划与活资源裁剪)"]
    I --> J["IrVerificationPass<br/>(发射前零误差硬阻断校验)"]
    J --> K["模块化薄发射层 (V4IniCodeGenerator 247行)<br/>V4AssetPackager / V4PreSkinEmitter / V4DrawEmitter"]
```

| 阶段 | 核心能力与文件 | 架构收益 |
| :--- | :--- | :--- |
| **Phase 0（回归基线）** | `V4GoldenGateService` + `pbmm v4-golden-gate` + 20-Mod 语料清单 [`v4-corpus-manifest.json`](../tests/golden/v4-corpus-manifest.json) | 建立结构化语义 Golden Gate（比对 PreSkin 签名、Draw 事件流、活资源集合），取代脆弱文本 diff |
| **Phase 1（AST 语义与统一 IR）** | `V4CompiledPlan.cs`、`V4SemanticAnalyzer.cs`、`IniExprPrinter.cs`、`Dx11ProfileMatcher.MatchFromGraph` | 全量消除前端双轨正则解析，保留 `TextureOverride` DBMT 注释与精确表达式 AST |
| **Phase 2（跨部件借用与几何合并）** | `CrossPartBorrowPass.cs`、`GeometryMergePass.cs` | 跨部件 `copy so0` 借用、多部件合并、IB 格式归一化全部在纯 IR 层完成 |
| **Phase 3（结构化绘制与控制流）** | `LoweredDrawOp` + `LoweredDrawOpPrinter.cs`、`DrawLoweringPass.cs`、`PresentAndControlFlowPass.cs` | 所有 3D/PureTex/Helper3D/HelperUi 绘制、TTL、RabbitFX、保存/恢复栈统一降级为强类型 IR 指令 |
| **Phase 4（薄发射层与校验器）** | `PreSkinPlanAssemblyPass.cs`、`IrVerificationPass.cs`、`V4AssetPackager.cs`、`V4PreSkinEmitter.cs`、`V4DrawEmitter.cs` | **`V4IniCodeGenerator.cs` 从 2,270 行瘦身至 247 行（-89%）**；发射前经 `IrVerificationPass` 零误差硬校验 |
| **Phase 5（静态槽位真值）** | `CharacterPartProfile.HasCensorSlotOffset`、`Dx12SlotLayouts`、`pb_core.ini` `$\PB\censor_hint` | 抓帧阶段静态记录反虚化槽位偏移，绘制刷槽直接注入 `$\PB\censor_hint` |

---

## 三、100 套真实 Mod 实机攻坚：五大通用能力升级（KB-001 ~ KB-031）

所有修复严格遵守**零硬编码原则**（不针对单个 Mod/角色写特判），均沉淀为通用编译器 Pass + 内存合成 xUnit 回归测试：

### 1. 贴图正确性与物理通道自动纠偏
- **DDS 物理像素自动纠偏**（`DdsChannelSampler.cs`，`KB-002` / `KB-015`）：支持 BC7（含 Mode 5 旋转位）与常见 DXGI 格式像素通道统计，自动检测并修复旧版 XXMI Mod 写反的 `LightMap`/`MaterialMap`；物理像素证据优先于可能被历史污染的 `learned-dx11.json` 并同步回写修正。
- **数据流级首绘前槽位分析**（`CollectPreFirstDrawBoundPsSlots`，`KB-001` / `KB-031`）：按控制流在首个 draw 处截断、非穷举 `if` 不污染外层槽位，彻底解决跨部件借用或条件分支贴图误屏蔽宿主同级默认贴图的问题。
- **SHA-256 内容哈希资产去重**（`V4AssetPackager.cs`，`KB-026`）：取代旧的按文件字节长度去重，彻底消除不同子目录下同名且同字节长度 DDS（如 8,388,756B）互相静默覆盖。
- **跨部件 `so0` 贴图继承 + DBMT 注释关联 + 面部隔离护栏**（`KB-015` / `KB-027` / `KB-028` / `KB-029`）：
  - `so0` 合并绘制自动继承生产者缺失槽位；
  - 保留 `; <ibHash>-<indexCount>-<firstIndex>-<Slot>.dds` 注释以支持 DBMT 多子部件贴图；
  - 拦截 `this = null` 冲刺/特效隐藏段与跨部位 `BodyGlow` 污染 `Face` 导致黑脸，并将 PureTex-only / Draw3D-only 辅助 `CommandList` 正确降级为 `Resource\PB\*` + `SetTextures`。

### 2. 透纱黑丝、MatCap、大世界/战斗材质一致性与描边修复
- **大世界 MatCap `Texture2DArray` 切片注入与 Save/Restore 保护**（`KB-009` / `KB-010`）：支持 `CbvPatchCompute` 注入 `ShaderRegex` 捕获的大世界材质球切片，修复透纱丝袜在大世界变厚黑、鞋色在不同场景漂移的问题。
- **角色描边通道（`ps == 2`）贴图对齐**（`pb_core.ini`，`KB-011`）：在 `ps == 2` 描边通道正确绑定 `Diffuse` 与 `LightMap`，消除角色界面斗篷背面发灰/错色。
- **2D 交互菜单与离屏计算烘焙完整贯通**（`KB-004` ~ `KB-008` / `KB-014`）：
  - 修复独立 VS/PS 2D UI 着色器保留、滑块坐标偏移、离屏烘焙 UAV 提升为持久 `RWTexture2D`（直接 `cs-u`/`cs-t` 绑定 + 宿主 PB 槽位影子别名），解决调色面板拉动滑块整人变黑；
  - 缺失文件 UI 资源安全降级为 `null`，并修复 DXC 并发加载竞态。

### 3. 跨部件借用、动态变形与蒙皮管线增强
- **一等 IR 节点 `BorrowedSo0ScopeOp`**（`KB-024`）：跨部件 `copy so0` 借用绘制完整绑定生产者 `vb0`/`vb1`/`vb2`/`vb3` 并应用各自 `IbRenameMap` 与 `DrawRemap`，根治歌手服等跨部件网格严重撕裂。
- **PreSkin 变形链与动态裙摆修复**（`KB-016` ~ `KB-023`）：
  - `VbStream` `RWBuffer` 拷贝自动降级为 Compute，完整追踪 IA `ib`/`vb1` 保存与恢复栈；
  - 规范化 stride-4 `PreSkinMorph` 位置缓冲并支持 48B `StructuredBuffer` 骨骼重写；
  - 两阶段 `copy-vb0` `LiveMorphRetarget` 管线自动与单阶段 `PreSkinMorphChain` 隔离（修复裙摆乱飞）；
  - 忽略指向未定义资源的悬空 `ib` 绑定；保留条件 `SkipOnly` 覆写上的 `if` 守卫。

### 4. 控制流、热键、多变体与独立子 INI RabbitFX 完备化
- **精细化 `$active` 标志提升与死条件改写**（`KB-012` / `KB-025` / `KB-030`）：
  - 精准过滤瞬态边沿状态标志，避免多形态角色变身/切状态后贴图锁死；
  - 正确从 `elif / else if DRAW_TYPE == 1` 提取 `$active = N`，且不再误把 `[Present]` 自身倒计时自减（`post $active = $active - 1`）当成瞬态标志过滤；
  - 修复死 `$active == 0` 改写产生 `$pb_active > 0 == 0` 语法损坏。
- **复合 `DRAW_TYPE == 1 && <cond>` 变体 + 外层 `drawindexed = auto` 补绘 + 独立子 INI RabbitFX 发光**（`KB-031`）：
  - 仅剥离 `DRAW_TYPE == 1` 合取项保留业务变体条件；
  - 对外层包装 `drawindexed = auto` 下缺显式 draw 的分支在末尾单次补绘且不双重绘制；
  - 支持独立子 INI（如 `MiyabiFX.ini`）的附加型 RabbitFX 发光通过同级贴图哈希 / 已知贴图哈希 / VB 哈希精确内联到 3D 绘制并去重。

### 5. 角色指纹库同步与清洗
- 清洗 `profiles/yuzuha-ukinami.json` 历史互反的 `ps-t5`/`ps-t6` 哈希，补齐 `profiles/astra-yao.json` 默认皮肤 `Hair`（与 `Legs` 共用图集及 1024 LOD 哈希），并按发版门禁回流本轮测试学到的 DX11 增量哈希。

---

## 四、量化对比与验收汇总

| 维度 | `v2.4.0`（大改前） | `v2.5.0`（大改后） | 变化 |
| :--- | :---: | :---: | :---: |
| `V4IniCodeGenerator.cs` 代码行数 | 2,270 行 | **247 行** | **-89.1%**（彻底薄化为协调入口） |
| Release 单元测试 | 322 通过 | **402 / 402 通过** | **+80 项合成回归测试** |
| Golden Gate 20-Mod 语料门禁 | 无 | **已建立，0 误报** | 新增端到端语义回归护栏 |
| 实机验证覆盖 | 零散抽测 | **100 套真实 DX11 Mod 全量验收** | 99 套全量测试库 + 星见雅虚狩套 v1 |
| 通用知识库条目 | 0 篇 | **31 篇（`KB-001` ~ `KB-031`）** | 覆盖贴图/材质/蒙皮/UI/RabbitFX/控制流全链路 |
| C++ `d3d12.dll` 改动 | 基线 `d04f98f` | **0 行改动** | 纯编译器侧收敛，运行零回归风险 |

---

## 五、相关文档索引

- 架构蓝图：[`CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md`](./CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md)
- 重构中期复盘：[`CONVERTER_V4_PURE_IR_RETROSPECTIVE.md`](./CONVERTER_V4_PURE_IR_RETROSPECTIVE.md)
- 实机缺陷与通用修复知识库（`KB-001` ~ `KB-031`）：[`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md)
