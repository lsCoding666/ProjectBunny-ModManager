# Project Bunny DX12 Mod 实机排障与修复知识库

> **定位**：长期维护的工程排障知识库，沉淀《绝区零》DX11 Mod 转换到 DX12（Converter V4）过程中的真实实机缺陷、取证手段、根因规律与**通用无硬编码修复方案**。  
> **原则**：拒绝按角色/作者名打特判补丁；每个案例都必须抽象出底层渲染/INI/资产不变量，沉淀为 V4 编译器通用 Pass 与合成回归单测。

---

## 快速症状索引

| 编号 | 典型实机症状 | 根因分类 | 解决状态 | 代表样本 |
| :---: | :--- | :--- | :---: | :--- |
| **KB-001** | 跨部件角色下半身肤色、黑丝、鞋子或背发贴图错乱/缺失，但前半身正常 | 跨部件重定位贴图误屏蔽宿主 `SiblingTextures` | 已根治 (`3c6007b`) | `[LL] Vivian` |
| **KB-002** | 头发/身体出现异常亮白线条或灰白条纹、高光/AO 发反，换色与漫反射正常 | 旧版 XXMI 作者写反 `LightMap` / `MaterialMap` + `learned-dx11.json` 误学锁死 | 已根治 (`94ae793`) | `[LL] Vivian`、`yzmodori.zip` |
| **KB-003** | 特定皮肤反虚化透明/贴图槽位错位（如 `ps-t3..t6` 偏移到 `ps-t4..t7`） | 运行时 `$pb_censor` 启发式猜测不稳，缺少抓帧静态槽位真值 | 已根治 (`a00dac2`) | 含反虚化偏移的皮肤部件 |
| **KB-004** | 3D 角色转换后黑屏/报错或 2D 切换菜单图标/滑块被误裁剪消失 | 3D 绘制残留 DX11 `ps-u*` UAV 绑定；非 `t100` 的 `Draw_2D.hlsl` 被误判剪枝 | 已根治 (`178215a`) | 带 2D 交互菜单的多套皮肤 |
| **KB-005** | 大世界实机黑丝/薄纱发黑、失去透肉层次或 CBV 材质参数失效 | 角色界面与大世界 shader 槽位差异、CBV Patch 管线与 `u32 -> blend32` 格式兼容 | 已根治 (`e9b93cf`) | 丝袜 / TTL 薄纱 Mod（详见专项复盘） |
| **KB-006** | 条件分支内贴图漏刷、PureTex 守卫误刷、或非 RabbitFX Mod 多发 `RfxDraw` | IR 降低/发射阶段的状态汇聚与依赖判定过宽或漏合并 | 已根治 (`ff6de67`) | `roxy`、`dracaene`、多分支皮肤 |

---

## 案例详情

### KB-001：跨部件借用后置贴图误屏蔽宿主 `SiblingTextures`

- **实机症状**：
  - 薇薇安 `[LL] Vivian` 下半身（腿部/丝袜/鞋子）肤色错误、后发发色异常；上半身衣服与主体几何正常。
- **取证与排查过程**：
  1. 检查转换后的 `port_v2.ini`，发现宿主 `[TextureOverride_Body_BodyA_2Draw]` 与 `BodyB` 仅发射了重定位后 `VivianBodyA` 的贴图，完全丢失了宿主 `VivianHeadA` 的 `SiblingTextures`（`ResourceVivianHeadADiffuse` / `NormalMap` / `LightMap` / `MaterialMap`）。
  2. 追踪 `DrawLoweringPass.cs`，定位到 `CollectBoundPsSlots(effStmts, ...)` 遍历了整个合并后语句块。
- **根本原因**：
  - 在 `CrossPartBorrowPass` 合并跨部件绘制后，语句顺序为：`宿主 drawindexed` → `重定位消费者绑定 ps-t3..t6` → `消费者 drawindexed`。
  - `CollectBoundPsSlots` 没有在**首次绘制（`drawindexed` / `draw` / `drawauto`）处截断**，导致位于首次绘制**之后**的消费者 `ps-t3..t6` 绑定被误计入「宿主已自绑槽位」，进而把宿主原本应在首绘前注入的 `SiblingTextures` 全部抑制。
- **通用修复方案**（Commit `3c6007b`）：
  - 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs) 中以 `CollectPreFirstDrawBoundPsSlots` 替代全段扫描：仅统计首次绘制指令之前（含被调用的辅助 `CommandList` 内部首个绘制之前）真实绑定的 `ps-t*` 槽位。
  - 在 [`V4Phase3DrawLoweringAndControlFlowTests.cs`](file:///d:/ProjectBunny-Test/ModManager/tests/ProjectBunny.Core.Tests/V4Phase3DrawLoweringAndControlFlowTests.cs) 补充跨部件借用合成回归单测。
- **适用边界**：所有同时存在「宿主经典 `this =` `SiblingTextures`」与「跨部件重定位消费者 `ps-t*` 绑定」的 DX11 Mod。

---

### KB-002：旧版 XXMI `LightMap` 与 `MaterialMap` 命名互反（及本地自动学习投毒）

- **实机症状**：
  - 薇薇安修好腿部贴图后，刘海与头顶仍存在明显白灰线条（见实机反馈图），且 `Diffuse` / `NormalMap` 均正常。
  - 在 20-Mod 语料库回归中同时发现柚叶 `yzmodori.zip` 的 Body / Hair / Weapon 三个部位存在完全相同的缺陷。
- **取证与排查过程**：
  1. 导出薇薇安 `VivianHeadALightMap.dds` 与 `VivianHeadAMaterialMap.dds` 做像素与通道统计：
     - `VivianHeadALightMap.dds`：`MeanR = 255.0`, `StdR = 0.09`, `R>=245 占比 = 100%`, `MeanG = 93.1` → **物理上是 `MaterialMap`**（高平直 R + G 通道材质 ID 分段）。
     - `VivianHeadAMaterialMap.dds`：`MeanR = 225.2`, `StdR = 43.0`, `R>=245 占比 = 65.4%`, `MeanG = 14.2` → **物理上是 `LightMap`**（R 通道含 AO 明暗变化 + 低 G）。
  2. 实机手动互换两个贴图绑定后，头顶白线完全消失，光影恢复原生水准。
  3. 同步验证 `yzmodori.zip` 的 8192×8192 BC7 贴图：
     - `YZbodyALightMap.dds`：`R = 255.0 (std = 0.3, >=245: 100%)`, `G = 101.9`（实为 `MaterialMap`）
     - `YZbodyAMaterialMap.dds`：`R = 134.1 (std = 109.2, >=245: 29.2%)`, `G = 4.6`（实为 `LightMap`）
  4. **二次踩坑**：初版纠偏将 `part.KnownDx11TextureHashes` 设为优先级 1，结果被本机 `%LocalAppData%\DX12ModManager\profiles-local\learned-dx11.json` 之前从同一错误 Mod 自动学到的反向哈希（`"ps-t6": ["8e3a20ea"]`、`"ps-t5": ["2af66072"]`）锁死，导致纠偏未生效。
- **根本原因**：
  1. 早期 ZZZ 1.x / 1.7 XXMI 导出脚本或作者手工命名时，将 `LightMap`（`ps-t5`）与 `MaterialMap`（`ps-t6`）的段名及文件名整体互换；在 DX11 下由于旧版 XXMI 按**贴图哈希**替换（`hash = ...` + `this = ...`）而非按槽位名路由，只要哈希与实际贴图对应就能蒙混过关；但在 DX12 必须映射到明确的 `Resource\PB\LightMap` / `Resource\PB\MaterialMap` 语义槽位时，互反命名立刻暴露。
  2. 转换器的自动学习机制在未纠偏前读取了错误命名，反过来污染了本地 `learned-dx11.json` 乃至历史指纹库。
- **通用修复方案**（Commit `94ae793`）：
  1. 新增纯 C# [`DdsChannelSampler.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DdsChannelSampler.cs)：零外部依赖采样 BC7（Modes 0–7 含 Mode 4/5 通道旋转位）、BC1/DXT1、BC3/DXT5、RGBA8 粗块均值 RGB 分布。
  2. 判定不变量 `LooksSwappedLightMapAndMaterialMap(claimedLM, claimedMM)`：
     - `claimedLM.R245Fraction >= 0.90` 且 `claimedLM.MeanR >= 245.0`
     - `claimedLM.R245Fraction >= claimedMM.R245Fraction + 0.15`
     - `claimedLM.MeanG >= claimedMM.MeanG + 20.0`
     - `claimedMM.StdR > claimedLM.StdR`
  3. 在 [`DrawLoweringPass.cs`](file:///d:/ProjectBunny-Test/ModManager/src/ProjectBunny.Core/Services/ConverterV4/Graph/DrawLoweringPass.cs#L2220-L2310) 的 `ResolveAndNormalizeSiblingTextures` 中确立**严格优先级**：
     - **Priority 1**：DDS 物理像素特征检测（互反则自动互换并产出 `V4_SWAPPED_LIGHTMAP_MATERIALMAP_AUTOFIXED` 诊断；若正向物理特征成立则锁定，防止被污染哈希反翻）。
     - **Priority 2**：仅当无法采样双图或特征不显著时，回退至 `KnownDx11TextureHashes`。
     - **回写 IR**：纠偏后同步更新 `draw.SiblingTextures`，确保后续 `Dx11ProfileMatcher.CollectLearnedMappings` 记录的是**正确槽位**，彻底阻断自动学习投毒循环。
- **验证数据**：20-Mod Golden Gate **0 误报**，精准命中薇薇安与柚叶 `yzmodori.zip` 全部互反部位；合成单测覆盖 RGBA8、BC7 Mode 5（含 `rotation = 1`）、污染 `KnownDx11TextureHashes` 覆写与 `CollectLearnedMappings` 正确回写。

---

### KB-003：反虚化贴图槽位偏移静态真值（`$\PB\censor_hint`）

- **实机症状**：
  - 部分带反虚化槽位偏移的部件在 DX12 下贴图槽位整体错位 1 格（`ps-t3..t6` ↔ `ps-t4..t7`），运行时单纯靠启发式判断 `$pb_censor` 偶发误判。
- **根本原因**：
  - 抓帧分析产物中本来就包含每个 Draw 的精确 `ps_srvs` 槽位布局，但此前未持久化到角色指纹 `CharacterPartProfile`，导致编译器只能把判断推迟到运行时。
- **通用修复方案**（Commit `a00dac2`）：
  - 在 `CharacterPartProfile` 增加 `HasCensorSlotOffset` 与 `Dx12SlotLayouts`，`FrameProfileExtractorService` 从抓帧 `ps_srvs` 自动提取槽位真值。
  - 在 `pb_core.ini` 引入 `$\PB\censor_hint` 提示变量，由 `SetTexturesFlushOp.CensorHint` 在发射阶段显式驱动槽位映射，兼顾已知真值与未录入皮肤的平滑降级。

---

### KB-004：3D 绘制残留 `ps-u*` UAV 绑定与非 `t100` 2D 菜单着色器误剪枝

- **实机症状**：
  - 部分带自定义特效/交互 UI 的 DX11 Mod 转换后，3D 角色渲染异常或 2D 切换菜单面板直接消失。
- **根本原因**：
  1. DX11 3D 绘制段中残留的 `ps-u*` UAV 绑定在 DX12 目标管线中不兼容，需在 3D 绘制中剥离。
  2. `UnsupportedEffectPruner` 此前仅放行绑定 `t100` 的 `Draw_2D.hlsl`，导致使用其他贴图槽位（如 `t0`/`t1`）的合法 2D 交互菜单着色器被误判为不支持特效而整段剪除。
- **通用修复方案**（Commit `178215a`）：
  - 3D 绘制统一剥离不兼容的 DX11 `ps-u*` UAV 绑定；放宽 `UnsupportedEffectPruner` 对合法 2D UI `Draw_2D.hlsl` 着色器的槽位白名单，同时保留对真正不兼容自定义 3D PixelShader 的安全剪枝。

---

### KB-005：大世界薄纱黑丝与 CBV-Patch 管线兼容

- **实机症状**：
  - 角色预览界面丝袜透明质感正常，切入大世界后黑丝发黑、失去透肉渐变或参数错乱。
- **根本原因与修复摘要**（Commit `e9b93cf`）：
  - 角色界面与大世界着色器签名与 CBV 参数布局存在差异，叠加部分 Mod 的 `u32 -> blend32` 格式转换与 MatCap 动态路由需求。
  - 详见专项复盘文档：[`DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md`](./DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md)。

---

### KB-006：IR 降低与发射阶段的状态汇聚缺陷集合

- **典型表现**：
  1. `if / else if` 分支内绑定了 PB 贴图槽位但出分支后未触发 `SetTextures` 刷新。
  2. PureTex 仅做条件守卫（如 `ps == 3` / `ps != 2`）时误发多余 `SetTextures`。
  3. 仅调用辅助函数而未调用 `CommandList\RabbitFX\Run` 的 Mod 被误判为 RabbitFX 管线并注入多余 `RfxDraw`。
  4. 裁剪掉未使用资源后未同步更新 `LiveResourceNames`，导致 `port_v2.ini` 残留死 `[Resource...]` 段。
- **通用修复方案**（Commit `ff6de67`）：
  - `DrawLoweringPass.LowerIfChain` 显式汇聚 `anyBranchStagedPbSlots`；
  - `V4DrawEmitter` 严格校验 `hasPbSlot` 决定是否刷槽；
  - `BodyUsesRabbitFxTransitively` 仅认 `CommandList\RabbitFX\Run`；
  - `PreSkinPlanAssemblyPass` 在计划收尾阶段重建 `LiveResourceNames` 并由 `IrVerificationPass` 守门。

---

## 实机排障标准 SOP（速查清单）

遇到新的实机异常时，按以下 4 步快速定界（通常 3–5 分钟内定位根因）：

1. **先分大类**：
   - **爆面 / 飞点 / 骨架撕裂**：优先查 `PreSkin` VB/Stride/格式、多部件拼装骨骼映射、IB 索引偏移或 `VertexLimitRaise` 匹配。
   - **整体贴图错位 / 腿部肤色错**：查 `port_v2.ini` 中该部位 `Draw` 段的 `Resource\PB\*` 绑定与 `SetTextures` 调用位置（参考 **KB-001** / **KB-003**）。
   - **局部白线 / 光影高光发反 / 金属度塑料感**：优先怀疑 `LightMap` / `MaterialMap` / `NormalMap` 通道互反或 DXGI 格式异常（参考 **KB-002**），直接对原始 `.dds` 采样 R/G/B 分布验证。
   - **2D 菜单/滑块缺失或按键无响应**：查 `[Present]`、`[Key*]`、`Draw_2D.hlsl` 是否被 `UnsupportedEffectPruner` 剪枝或 SM6 预编译失败（参考 **KB-004**）。
   - **角色切换串模 / 残影**：查 `$pb_skin_active` 守卫与跨帧状态重置。
2. **先看诊断，再看产物**：
   - 运行 `pbmm convert run "<zip>" --converter v4 --json` 检查 `diagnostics` / `warnings`；
   - 直接阅读生成包内 `port_v2.ini` 对应部位的 `PreSkin` 与 `Draw` 段，核对与源 DX11 INI 的指令语义差异。
3. **验证前不动运行时**：
   - 优先确认是否为转换器/源 Mod 问题（90% 以上属此类），确认属于 `d3d12.dll` 渲染层问题再启用命名管道实机取证。
4. **沉淀闭环**：
   - 任何新修缺陷必须补齐：① 通用 Pass 修复（零硬编码）→ ② 内存合成单测 → ③ 20-Mod Golden Gate 零退化验证 → ④ 在本文档新增 `KB-00N` 条目。

---

## 新增条目模板（后续批次测试直接复用）

```markdown
### KB-00X：<一句话概括缺陷模式>

- **实机症状**：
  - <角色/Mod 名称 + 截图可见现象>
- **取证与排查过程**：
  1. <查看 port_v2.ini / 源 INI / DDS / 抓帧的具体证据>
- **根本原因**：
  - <抽象到渲染管线 / INI 语义 / 资产格式的本质原因>
- **通用修复方案**（Commit `<hash>`）：
  - <涉及文件、核心算法与回归单测>
- **适用边界**：<覆盖哪类 DX11 Mod，已知不适用场景>
```
