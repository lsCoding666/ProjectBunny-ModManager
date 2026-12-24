# Converter V4 纯 IR 架构重构与实机修复复盘（中期快照）

> [!NOTE]
> 本文档记录 Phase 0–5 刚落地时的中期快照（`94ae793`，380 项单测、首批 5 套 Mod）；涵盖全部 100 套真实 DX11 Mod 实机验证与 `KB-001` ~ `KB-031` 最终交付结果的完整总结请见：[`CONVERTER_V4_2_5_OVERHAUL_SUMMARY.md`](./CONVERTER_V4_2_5_OVERHAUL_SUMMARY.md)。

> **复盘周期**：2026-12-24（基线 `178215a` → `94ae793`，共 8 个核心提交）  
> **对应蓝图**：[`CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md`](./CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md)  
> **核心结果**：在**零修改 `d3d12.dll` C++ 运行时**、**保留 `V3ScheduleEmitter.cs` 兼容入口零回归**的前提下，完成 V4 从「V4 壳 + V3 字符串后端混合体」到「纯 AST / IR 多 Pass 编译器 + 模块化薄发射器」的全栈重构，并在首批实机验证中用纯通用算法闭环解决了两类深层历史缺陷（380/380 Release 单测全绿，20-Mod Golden Gate 零误报）。

---

## 一、背景与重构动机

在本次重构之前，Converter V4 虽然已经具备 `IniParser`（AST）、`ModExecutionGraph`（MEG）、`PreSkinChainBuilder`、`OffscreenBakeBuilder` 和 HLSL 反射前端，但中后端仍深度耦合于 V3 的字符串级遗产：

1. **双轨解析与字符串拼接脆弱**：前端已建出 AST / MEG，但匹配与代码生成仍退回正则扫描与 `V3ScheduleEmitter` 文本拼接，`V4IniCodeGenerator.cs` 膨胀至 **2,270 行**，兼任规划、重写、拷贝与文本发射多重职责。
2. **跨部件借用与同级贴图易互相覆盖**：当宿主网格与借用部件共享 `ib` 或 `vs-cb1` 通道时，字符串级的「是否已绑定 `ps-t*`」检查无法区分「首绘前」与「首绘后」状态，极易导致贴图漏绑或串槽。
3. **缺少端到端语义回归护栏**：此前仅依赖局部单测，大改中后端时难以量化对真实社区复杂 Mod（多 INI、TTL、RabbitFX、离屏烘焙、2D UI、形态键、多部件 261 骨拼装）是否产生行为漂移。
4. **反虚化偏移与贴图槽位缺少静态真值**：`$pb_censor` 依赖运行时启发式猜测，遇到跨部件/特定槽位布局时缺乏抓帧级别的静态确定性。

---

## 二、分阶段交付总览（Commit 时间线）

| 阶段 | Commit | 核心产出 | 代码规模 |
| :--- | :---: | :--- | :--- |
| **Phase 0** | `613d852` | 基线冻结；薇薇安 / `$pb_censor` 回归测试；20-Mod 语料清单 [`v4-corpus-manifest.json`](../tests/golden/v4-corpus-manifest.json) 与语义级 Golden Gate（`V4GoldenGateService` + `pbmm v4-golden-gate`） | 20 文件, +4942 / -71 |
| **Phase 1** | `bc6bf51` | `IniExprPrinter`、`V4CompiledPlan`（统一编译期 IR）、`V4SemanticAnalyzer`（AST 语义分析）、`Dx11ProfileMatcher.MatchFromGraph` | 9 文件, +2012 / -169 |
| **Phase 2** | `843b38d` | AST 级 `CrossPartBorrowPass`（1,045 行）与纯 IR `GeometryMergePass`（999 行） | 7 文件, +2738 / -17 |
| **Phase 3** | `4c506bb` | 结构化绘制指令 IR（`LoweredDrawOp` + `LoweredDrawOpPrinter`）、`DrawLoweringPass`（2,524→2,830 行）与 `PresentAndControlFlowPass`（1,344 行） | 6 文件, +4748 / -2 |
| **Phase 4** | `ff6de67` | `PreSkinPlanAssemblyPass`（1,809 行）、`IrVerificationPass`（726 行）、拆分薄发射层 `V4AssetPackager` / `V4PreSkinEmitter` / `V4DrawEmitter`；`V4IniCodeGenerator.cs` 瘦身 **2,270 → 247 行（-89%）** | 12 文件, +6516 / -2013 |
| **Phase 5** | `a00dac2` | `CharacterPartProfile.HasCensorSlotOffset` / `Dx12SlotLayouts`、抓帧器 `ps_srvs` 槽位提取、`pb_core.ini` `$\PB\censor_hint` 路由与 `SetTexturesFlushOp.CensorHint` | 11 文件, +554 / -24 |
| **实机修复 #1** | `3c6007b` | `DrawLoweringPass.CollectPreFirstDrawBoundPsSlots` 修复跨部件后置重定位贴图误屏蔽宿主 `SiblingTextures`；锁定语料清单至 `待测试mod/` | 3 文件, +315 / -17 |
| **实机修复 #2** | `94ae793` | 新增纯 C# `DdsChannelSampler`（373 行）自动检测并纠偏旧版 XXMI 互反 `LightMap`/`MaterialMap`；物理通道证据优先于可能被污染的本地 `learned-dx11.json`，并回写 IR 修正自动学习 | 3 文件, +730 / -2 |

---

## 三、架构前后对比与模块分布

### 重构后纯 IR 编译管线

```mermaid
flowchart LR
    A["ModSourceVfs / IniParser<br/>(AST + NamespaceResolver)"] --> B["ModExecutionGraph<br/>(MEG + HLSL 反射)"]
    B --> C["V4SemanticAnalyzer<br/>(静态语义分析)"]
    C --> D["Dx11ProfileMatcher.MatchFromGraph<br/>(V4CompiledPlan)"]
    D --> E["CrossPartBorrowPass<br/>(AST 跨部件借用)"]
    E --> F["GeometryMergePass<br/>(纯 IR 几何合并)"]
    F --> G["DrawLoweringPass<br/>(LoweredDrawOp IR + DDS 纠偏)"]
    G --> H["PresentAndControlFlowPass<br/>(Present/UI/变量控制流)"]
    H --> I["PreSkinPlanAssemblyPass<br/>(PreSkin 计划与活资源裁剪)"]
    I --> J["IrVerificationPass<br/>(发射前硬阻断校验)"]
    J --> K["薄发射层 (V4IniCodeGenerator 247行)<br/>V4AssetPackager / V4PreSkinEmitter / V4DrawEmitter"]
```

### 核心职责解耦成效
- **前端与图**：`Ast/*` + `ModExecutionGraph.cs`（478 行）+ `V4SemanticAnalyzer.cs`（1,307 行）只负责语法解析、命名空间消解与静态依赖提取，不再渗入 DX12 发射细节。
- **中端 Pass 链**：`CrossPartBorrowPass`、`GeometryMergePass`、`DrawLoweringPass`、`PresentAndControlFlowPass`、`PreSkinPlanAssemblyPass`、`IrVerificationPass` 全部围绕 `V4CompiledPlan` 与 `LoweredDrawOp` 工作，每个 Pass 可独立单测。
- **薄后端发射**：原 2,270 行的单体 `V4IniCodeGenerator.cs` 缩减为 **247 行**协调入口，实际发射拆分为：
  - `V4AssetPackager.cs`（1,068 行）：资产复制、VB/IB/贴图打包与着色器收集
  - `V4PreSkinEmitter.cs`（858 行）：PreSkin CS 链与离屏烘焙段输出
  - `V4DrawEmitter.cs`（1,194 行）+ `LoweredDrawOpPrinter.cs`（303 行）：纯机械打印 `LoweredDrawOp` IR，零启发式决策
- **旧版兼容隔离**：`V3ScheduleEmitter.cs` 及其供历史安装修复调用的兼容入口（`UpgradeInstalledIniWithSkinActiveGuard`、`ApplySkinActiveGuardToPureTex`、`BuildNormalizedOverlayVfs`）保持完好，未引入外部破坏性变更。

---

## 四、关键工程踩坑与解法复盘

### 1. Golden Gate 的价值：在 Phase 4 瞬间暴露 4 类隐蔽退化
引入 `V4GoldenGateService`（结构化比较 20 套真实复杂 Mod 的 PreSkin 签名、Draw 事件流、资源绑定与活资源集合，而非脆弱的逐行文本 diff）后，Phase 4 首次接入薄发射器即精准揪出 4 个肉眼极难发现的退化：
1. **死资源残留膨胀（18 → 2）**：`PreSkinPlanAssemblyPass` 需在裁剪后重建 `LiveResourceNames`，否则未引用的中间源资源会被打包输出。
2. **条件分支内 `SetTextures` 丢失**：`DrawLoweringPass.LowerIfChain` 恢复分支快照时未向上汇聚 `anyBranchStagedPbSlots`，导致分支内暂存的 PB 槽位未触发刷新。
3. **PureTex 条件守卫误发 `SetTextures`**：`V4DrawEmitter` 在 `roxy` 等 PureTex 分支（`ps == 3` / `ps != 2`）下需严格校验 `hasPbSlot` 再补发刷槽。
4. **RabbitFX 误判触发多余 `RfxDraw`**：`BodyUsesRabbitFxTransitively` 必须严格限定 `CommandList\RabbitFX\Run`，避免把普通外部辅助段误判为 RabbitFX 绘制（修复 `dracaene` 回归）。

### 2. 实机闭环证明：「全段扫描」在跨部件借用场景下天然有漏洞
- 薇薇安 `[LL] Vivian` 实机出现下半身肤色与背发错误，根因是 `DrawLoweringPass.CollectBoundPsSlots` 扫描了整个 section 语句（包含**首次 `drawindexed` 之后**重定位过来的 `VivianBodyA` 的 `ps-t3..t6`），误以为宿主 `VivianHeadA` 已自绑贴图，从而直接跳过了 `VivianHeadA` 自己的 `SiblingTextures`。
- **教训**：任何「判断宿主在首绘前是否已绑定槽位」的静态分析，都必须按控制流在**首个 draw 语句处截断**（`CollectPreFirstDrawBoundPsSlots`），绝不能跨过 draw 边界做全段聚合。

### 3. 「自动学习指纹」本身可能被有缺陷的社区 Mod 反向投毒
- 修复薇薇安下半身贴图后，头顶仍出现白色条纹，实机抓图与 DDS 像素采样证实作者将 `VivianHeadALightMap.dds`（实际 `R≈255, G=93` 的 `MaterialMap`）与 `VivianHeadAMaterialMap.dds`（实际 `R≈225, stdR=43, G=14` 的 `LightMap`）命名互反。
- 首次接入 `DdsChannelSampler` 后测试仍未触发纠偏——排查发现本机 `learned-dx11.json` 早已把薇薇安写反的哈希学成了 `"ps-t6": ["8e3a20ea"]` / `"ps-t5": ["2af66072"]`，而旧实现把 `KnownDx11TextureHashes` 放到了优先级 1，导致「历史误学」反过来锁死了物理通道纠偏！
- 调整为 **DDS 物理像素证据优先级 1 > `KnownDx11TextureHashes` 优先级 2** 并同步回写 `draw.SiblingTextures` 后，20-Mod Golden Gate 不仅 **0 误报**，还顺带发现了另一个从未注意到的同源缺陷包——柚叶 `yzmodori.zip`（其 8192×8192 `YZbodyALightMap.dds` 与 `YZbodyAMaterialMap.dds` 同样被作者写反，影响 Body/Hair/Weapon 三个部位）。

### 4. 测试与构建工程纪律
- **永远使用 `-c Release` 跑核心单测**：Debug 输出目录不含 `dxcompiler.dll`，会触发假性失败。
- **单测绝不依赖本机绝对路径文件**：所有回归测试（含 BC7 Mode 5 旋转位与污染 `KnownDx11TextureHashes` 覆写验证）均构造内存合成字节流，确保在任意 CI / 新机器上 100% 可复现。
- **避免并行 `dotnet build` + `dotnet test` 争抢同一个 `obj/` 产物**：顺序链式执行或在独立输出路径运行。

---

## 五、质量与验收数据快照

| 指标 | 重构前（Phase 0 基线） | 重构后（`94ae793`） |
| :--- | :---: | :---: |
| `V4IniCodeGenerator.cs` 行数 | 2,270 行 | **247 行（-89.1%）** |
| Release 核心单元测试 | 327 通过 | **380 / 380 通过（+53 专项测试）** |
| 编译警告 / 错误 | 0 / 0 | **0 / 0** |
| 20-Mod Golden Gate | 基线建立 | **18/20 完全一致 + 2/20 精准自动纠偏（0 误报）** |
| C++ `d3d12.dll` 运行时改动 | 0 行 | **0 行** |
| 已验证实机批次 | — | 首批 5 套（艾莲/薇薇安/蕾米埃尔/菲欧妮/叶瞬光）全通过；第二批 5 套已导入待检 |

---

## 六、后续演进建议

1. **大批量实机验证驱动长尾收敛**：继续按 [`mod_test_order.md`](file:///C:/Users/lhwyw/.gemini/antigravity/brain/19fbb626-fd61-4944-aa51-c59da97f3947/mod_test_order.md) 推进第 2–5 梯队（尤其是历史「能转但贴图错 / 角色切换残影 / 不能转」的第 5 梯队），每闭环一类通用问题即沉淀进 [`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md) 并补一条合成单测。
2. **指纹库污染清查**：对 `profiles/*.json` 中已入库的 `knownDx11TextureHashes` 尤其是早年由自动学习写入的 `ps-t5`/`ps-t6` 做一次批量一致性巡检（例如 `profiles/yuzuha-ukinami.json` 中 `ef192425`/`76e5c6b7` 已被 `yzmodori.zip` 实证互反，待下次发版门禁前统一校对）。
3. **继续消解剩余大型单文件**：后续可视需要把 `DrawLoweringPass.cs`（2,830 行）与 `PreSkinChainBuilder.cs`（3,239 行）按子域拆分为更小的 partial / helper 模块，进一步降低单文件认知负担。
