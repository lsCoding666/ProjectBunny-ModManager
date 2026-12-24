# Converter V4 纯 IR 重构与百套 Mod 实机验证——最终交付结果说明（v2.4.0 → v2.5.0）

> **迭代跨度**：`e9b93cf`（`v2.4.0`）→ `v2.5.0`（33 次提交，仅改 Converter V4 编译器、测试与角色指纹）  
> **一句话结论**：Converter V4 已**彻底脱离 V3 字符串后端**，完成纯 AST / IR 6 阶段图编译器落地；在**零修改 `d3d12.dll` 运行时**的前提下，通过 **100 套真实社区 DX11 Mod 逐一实机验证（97/100 一键转换并实机全功能通过，3 套为源包/指纹边界）** 与 **402 / 402 全量 Release 单元测试**，历史上大多数「贴图错乱、黑脸、透纱变黑、滑块黑人、跨部件爆模、热键失灵、发光丢失」类社区 DX11 Mod 现已达到**一键转换即用**状态。

---

## 一、最终实际效果：现在 Converter V4 到底能做到什么？

### 1. 100 套真实社区 DX11 Mod 实机验收结果（含历史难题包）

本轮将 `待测试mod/` 全量 **99 套** 社区 DX11 皮肤（涵盖此前标注为「转不了」「能转但贴图错误」「角色切换残影」「顶点错误」「只有脸妆生效」的疑难包）加上新增的 `星见雅-虚狩套[增加切换]v1.zip`，共 **100 套** 全部清空重转并分批进游戏实机验收：

| 验收分类 | 数量 | 具体情况说明 |
| :--- | :---: | :--- |
| **一键 V4 转换 + 实机全功能通过** | **97 套** | 模型、贴图、面妆、透纱黑丝、2D 调色/换装面板、多形态变体、热键切换、RabbitFX 发光在大世界 / 角色界面 / 战斗均正常；期间共定位并通用修复 **31 类编译器缺陷**（[`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md) `KB-001` ~ `KB-031`） |
| **源包结构/资产问题（非转换器缺陷）** | **2 套** | ① `挽昼时装 3合一`：单压缩包内混装 3 位不同角色的独立 Mod 目录，需按角色拆包导入；② `yuzuha_634eb.rar`：原作者压缩包本身漏打 `TattooTex2` 贴图文件 |
| **缺少角色指纹贴图哈希（非转换器缺陷）** | **1 套** | `velinagloweyes_d4134.rar`：纯贴图哈希驱动的 RabbitFX 发光眼补丁，对应贴图哈希尚未录入角色指纹库，补录后即可生效 |

---

### 2. 功能支持矩阵（已稳定 / 安全降级 / 明确边界）

#### ✅ 已稳定支持（一键转换即用）
- **贴图与材质正确性**：
  - 旧版 XXMI 写反的 `LightMap` / `MaterialMap` **基于 DDS 像素通道自动检测纠偏**（支持 BC7 含 Mode 5 旋转位，物理像素优先于可能被污染的历史 `learned-dx11.json`）；
  - 不同子目录同名且同字节长度贴图按 **SHA-256 内容哈希自动消歧**（不再互相覆盖）；
  - DBMT 导出的 `; <ibHash>-<count>-<first>-<Slot>.dds` 多子部件贴图自动关联；
  - 跨部件 `so0` 合并绘制自动继承生产者缺失贴图槽位；
  - 阻断冲刺/特效 `this = null` 与跨部位 `BodyGlow` 污染面部导致黑脸，支持 PureTex / 3D-only 辅助 `CommandList` 贴图切换。
- **透纱黑丝与多场景材质统一**：
  - 角色界面、大世界、战斗三场景下透纱黑丝与鞋色一致（支持 MatCap `Texture2DArray` 大世界切片注入与 `CbvPatchCompute` 保存/恢复）；
  - `ps == 2` 角色描边通道补齐 `Diffuse` / `LightMap` 绑定，消除角色界面斗篷背面发灰错色。
- **2D 交互菜单与离屏计算烘焙**：
  - Modding Studio 等自带独立 VS/PS 2D 调色/换装菜单完整可用，离屏烘焙 UAV 自动提升为持久 `RWTexture2D`（解决拉动滑块整人变黑与坐标偏移）；
  - 缺失的可选 UI 贴图文件自动安全降级为 `null` 不报错，修复 DXC 并发编译竞态。
- **跨部件借用、多变体、动态变形与骨骼重写**：
  - 跨部件 `copy so0` 借用网格（一等 `BorrowedSo0ScopeOp`，自动绑定生产者 `vb0..vb3` 及独立 IB/Draw 映射），消除歌手服等跨部件撕裂；
  - 多变体（含复合 `DRAW_TYPE == 1 && $var`、`if/elif/else` 嵌套、外层 `drawindexed = auto` 缺省分支单次补绘）与 JASM / AGL / NRMM 槽位包装自动剥离；
  - PreSkin 形态键/变形链：支持 stride-4 位置缓冲、48B 骨骼重写、`VbStream` Compute 拷贝、两阶段 `copy-vb0` `LiveMorphRetarget` 隔离（修复动态裙摆乱飞）。
- **控制流、热键与独立子 INI 特效**：
  - 精准 `$active` 提升：支持 `elif DRAW_TYPE == 1` 内的 `$active = N`、支持 `[Present]` 自身倒计时自减防抖（`post $active = $active - 1`）、过滤瞬态变身标志防卡死、正确改写死 `$active == 0` 条件；
  - RabbitFX FXMap 镂空 + GlowMap 发光：包括挂在独立子 INI（如 `MiyabiFX\MiyabiFX.ini`）上的附加型发光层，按精确贴图哈希或 VB 哈希自动内联到 3D 绘制并去重。

#### ⚠️ 已知预期安全降级（不崩溃、不影响主体模型与换装）
- **DX11 `ShaderFixes\help.ini` 文本按键浮窗**（如 `Ctrl+Alt` 帮助图）：依赖 DX11 专属 Geometry-Shader 文本渲染器，DX12 自动剥离，实际换装热键全部正常。
- **Modding Studio `Skin Gloss` 油光滑块**：依赖游戏 DX11 3D 管线常量缓冲布局的附加 PixelShader，自动按 `PrunedGameCbCoupled` 安全裁剪（同页 Skin Tone 肤色/饱和/暖度/亮度走 Compute 烘焙，完全正常）。
- **源 Mod 自身笔误 / 帮助图偏差**：如原作者写反快捷键条件（`MiyabiFX.ini` 的 `]` 键条件误写为 `$maxBrightness < 0.0`）、精简版复用完整版帮助图导致按键说明与实际 INI 不符。

#### 📌 当前仍需满足的前提与边界
- **仍依赖角色指纹库**：转换依赖角色各部位 DX11↔DX12 哈希映射；内置已同步 **68 角色 / 101 套皮肤 / 771 部位**，未收录的新角色/新皮肤或纯贴图哈希补丁仍需通过抓帧 / `skin-probe` 补齐指纹。
- **单压缩包单角色**：一个压缩包混装多位不同角色（如 3 合 1 合集）需先解压拆分后分别转换。
- **本轮未改动范围**：`d3d12.dll` C++ 运行时与 2D UI 贴图包转换器沿用 `v2.4.0` 基线（未纳入本轮大改）。

---

## 二、架构大改落地结果：从「V4 壳 + V3 字符串后端」到「纯 IR 编译器」

### 1. 编译管线全貌（36 个文件，33,021 行）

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
    J --> K["薄发射层 (V4IniCodeGenerator 247行)<br/>V4AssetPackager / V4PreSkinEmitter / V4DrawEmitter"]
```

### 2. 重构前后核心指标对比

| 指标 | `v2.4.0`（大改前） | `v2.5.0`（最终状态） | 说明 |
| :--- | :---: | :---: | :--- |
| `V4IniCodeGenerator.cs` 体量 | 2,270 行单体 | **247 行协调入口（-89.1%）** | 实际发射拆分到 `V4AssetPackager`（1,140 行）、`V4PreSkinEmitter`（889 行）、`V4DrawEmitter`（1,355 行）、`LoweredDrawOpPrinter`（310 行） |
| 与 `V3ScheduleEmitter.EmitPackage` 耦合 | 深度耦合 | **0 调用（彻底解耦）** | V4 仅复用 4 个纯静态工具方法（空 DDS 字节、大小写规范化、CallerBlend 清洗）；`V3ScheduleEmitter.cs` 仅保留历史兼容 |
| Release 核心单元测试 | 322 通过 | **402 / 402 通过（+80 项）** | 全部为纯内存合成回归单测，不依赖本机绝对路径 |
| 语义回归护栏 | 无 | **20-Mod Golden Gate（0 误报）** | `V4GoldenGateService` + `pbmm v4-golden-gate` 校验 PreSkin/Draw/活资源语义 |
| 实机验收与知识沉淀 | 零散抽测 | **97/100 实机全过 + 31 篇 KB** | [`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md) `KB-001` ~ `KB-031`，零硬编码特判 |
| 反虚化槽位真值 | 运行时猜测 | **指纹静态真值 `$\PB\censor_hint`** | Phase 5 抓帧直接记录 `HasCensorSlotOffset` |
| C++ `d3d12.dll` 改动 | 基线 `d04f98f` | **0 行改动** | 纯编译器收敛，运行时零回归风险 |

### 3. 已知待后续继续瘦身的模块
- 中端目前仍有两份大型 Pass 文件（`PreSkinChainBuilder.cs` 3,383 行、`DrawLoweringPass.cs` 3,269 行）及 `UnsupportedEffectPruner.cs`（2,258 行），功能已全部纳入纯 IR 管线并有单测覆盖，后续可按子域做无行为变更的 partial 拆分以进一步降低维护成本。

---

## 三、文档索引

- **架构设计蓝图**：[`CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md`](./CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md)
- **Phase 0–5 中期复盘**：[`CONVERTER_V4_PURE_IR_RETROSPECTIVE.md`](./CONVERTER_V4_PURE_IR_RETROSPECTIVE.md)
- **31 类实机缺陷与通用修复知识库（`KB-001` ~ `KB-031`）**：[`MOD_FIX_KNOWLEDGE_BASE.md`](./MOD_FIX_KNOWLEDGE_BASE.md)
