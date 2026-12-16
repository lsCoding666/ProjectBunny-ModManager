# Project Bunny DX12 借鉴 ZZMI 核心机制演进规划（ZZMI Parity Roadmap）

> 文档路径：`docs/ZZMI_PARITY_ROADMAP.md`  
> 当前版本：`ModManager` `v1.7.0` / 绝区零 DX12 v3.4.0 / 对照源：`ZZMI 1.5.3`（`Core/ZZMI`）

---

## 1. 背景与架构边界

本规划基于对 `ZZMI 1.5.3`（`main.ini`、`Libraries/SlotFix`、`Libraries/TTLib`、`Libraries/Shapekeys`、`Libraries/HP bar`、`TextPrinter`）源码的实测拆解，结合当前 `Project Bunny DX12` 转换器与运行时的真实架构差异制定。

核心原则：**不推倒现有 DX11→DX12 转换管线，而是“转换器专注跨代翻译，DX12 Core 层接管通用兜底与公共库”**。

### 1.1 必须保留的现有核心设计（DX12 管线刚需，ZZMI 无法替代）

| 模块 | 位置 | 必须保留的原因 |
| --- | --- | --- |
| 角色/皮肤指纹库与匹配器 | `profiles/*.json`、`Dx11ProfileMatcher.cs` | DX11 与 DX12 的 IB / VB / PreSkin 哈希完全不同，必须靠指纹库做跨代部位与 `ranges` 映射。 |
| Single-PreSkin 调度与跨部位重定向 | `V3ScheduleEmitter.cs`、`RelocateCrossPartVsCb1BorrowedDraws`、`RedirectPureSo0BorrowedDrawsToProducerPart` | DX12 蒙皮在 Compute Shader PreSkin 阶段提前完成，且 Draw 阶段不能中途无损换 `vs-cb1` 或 `copy so0`；艾莲光腿与星见雅 `copy so0` 只能靠编译期重排解决。 |
| 3DMigoto 方言归一化 | `FlattenModNamespaces`、`ExpandCompoundBooleanIfBlocks`、`EnforceCharacterActiveKeyGating` | 只要 DX12 运行时 INI 解释器未 100% 复刻 3DMigoto 命名空间、括号混合布尔求值与独立热键作用域，转换期归一化必须保留。 |
| DX11 → DX12 Shader 转译 | `HlslDx12Shim.cs` | SM5.0 DX11 HLSL（2D 菜单、特效）必须转译才能在 DX12 根签名与 SM6.0 下运行。 |

### 1.2 学完 ZZMI 后可逐步抛弃或瘦身的部分

1. **硬编码 `ps-t3/t4/t5/t6` 槽位映射与逐包打包兜底贴图**：下沉到 DX12 Core / 运行时按纹理格式动态识别槽位 + 全局共享内置兜底资源后，转换器不再需要猜测槽位号，也不再往每个转换包重复写入 `FlatNormalMap.dds`。
2. **转换器对公共库调用的手工内联展开/剥离**：当 DX12 侧补齐统一 `Core` 公共库（如 `SlotFix`、`TTL`、`Shapekeys`、`OSD`）后，转换器直接映射标准接口即可，减少几百行重复展开代码。
3. **仅用于区分贴图槽位的 `knownDx11TextureHashes` 维护成本**：指纹库只需保留定位“部位”用的哈希，贴图槽位交由纹理格式特征识别。

---

## 2. ZZMI 核心机制与 Project Bunny 现状差距对照

| ZZMI 机制 | ZZMI 源码位置 | 解决的问题 | Project Bunny 现状 | 演进目标 |
| --- | --- | --- | --- | --- |
| `FlatNormalMap` 全局兜底 | `SlotFix/Matches.ini` + `Resources/FlatNormalMap.dds` | Mod 换 Diffuse 却缺 NormalMap 时防止原版凹凸/打底裤痕迹透出 | **Phase 2.1 已完成**（`DX12ModManager/core/pb_core.ini` 共享资源，转换器默认启用 `UseSharedCoreFallbackResources = true`） | 保持维护，支持旧版 DLL 自动回退 |
| `EmptyGlowMap` 全局兜底 | `SlotFix/Resources/EmptyGlowMap.dds` | Mod 换外观却缺自发光贴图时防止原版发光纹路透出 | **Phase 2.1 已完成**（游戏内 `Resource\PB\EmptyGlowMap` 共享绑定生效） | 保持维护 |
| 纹理格式特征动态判槽位 | `SlotFix/Matches.ini` (`CommandList.Run`) | 游戏更新换槽位时自动识别 Diffuse(`BC7_SRGB`) / NM(`R8G8B8A8`) / LM(`BC6H`) / MM(`BC7`) | **Phase 2.2 已完成并部署**（`d3d12.dll` `ps-tN->format/width/height/mips` + `MipLevels==0` 修复 `2489ab7`） | 后续可按需接入转换器动态属性守卫 |
| 全局一键开关 (`F6`) + 绘制后清理 | `main.ini` (`KeyToggleMods` `$costume_mods`) + `post SlotFix\CleanUp` | 一键切换原版对比排错；防止贴图跨部位残留 | **Phase 2.3 已实测通过**（`d3d12.dll` 原生 `F6` 总开关 + OSD 提示 `8933a9e`） | 保持维护，按需扩展自定义快捷键 |
| 多材质子部位材质归属 | `main.ini` (`checktextureoverride` 按原版贴图哈希命中) | 同 IB 多材质子部位（如仪玄 `BodyA` 衣服 / `BodyB` 皮肤 / `BodyC` 胸口）自动命中对应材质，避免串台 | **Phase 2.4 已完成并回归验证**（`PartDrawRange.MaterialGroup` + 抓帧自动推导 + 前端/匹配器双层唯一性安全网 + 仪玄档案同步） | 其余高概率多材质老皮肤按需重抓补齐 |
| 统一屏幕文字提示（OSD） | `main.ini` (`CommandListPrintText` + `TextPrinter`) | 皮肤不匹配、热键指南、版本告警直接在画面角落提示 | **Phase 2.3 已落地基础 Toast**（`d3d12.dll` 原生 `F6` 总开关 OSD 浮层 `8933a9e`） | 按需扩展角色变体热键切换提示 |
| `TTLib` 透明材质管线 | `Libraries/TTLib/TTLib.ini` | 半透明丝袜、薄纱裙的 Alpha 混合与深度剥离合成 | **Phase 3B 已完成并实机验证**（`d3d12.dll` `defer = end_render_pass` + `pb_core.ini` 逐像素遮罩延迟捕获/Porter-Duff 合成 + 转换器原生转译 `9cb866d` / `da2f28d`） | 保持维护，按需扩展更多多层排序场景 |
| `Shapekeys` / `HP bar` 公共库 | `Libraries/Shapekeys`、`Libraries/HP bar` | 体型滑块 CS 与血条/战斗状态联动切换形态 | 独立 `ShapeKey.hlsl` / `LiveMorph` 已支持；`ExternalLibraryAdapter` 对老库残留统一分级告警；`HP bar` 暂缓 | P3 按需推进 |

---

## 3. 分阶段实施路线图（Phase 1 → Phase 4）

### Phase 1：零运行时改动，转换器与总入口立即可落地（预计 1–2 天，高 ROI）

**目标**：在不修改 `d3d12.dll` 的前提下，先在 `ModManager`（转换器 + `d3dx.ini` 生成器）把最立竿见影的 3 项体验短板补齐。

1. **补齐 `EmptyGlowMap` 自动兜底（与 `FlatNormalMap` 同构）**
   - **改动文件**：`src/ProjectBunny.Core/Services/Converter/V3ScheduleEmitter.cs`、`tests/ProjectBunny.Core.Tests/Dx11ConverterPipelineStageTests.cs`
   - **方案**：参照 `BuildFlatNormalMapDdsBytes()`，新增 `BuildEmptyGlowMapDdsBytes()`（4×4 全黑零值 DDS，136B）。当 Mod 替换了角色主体或武器外观、且原 INI 存在自发光/RabbitFX 剥离或显式禁用发光标记时，自动绑定全黑兜底贴图，消除原版残留自发光。
2. **全局一键开关 `F6`（经实测验证：移至 Phase 2 `d3d12.dll` 原生实现）**
   - **实测边界**：在 Project Bunny v3 中，`[TextureOverride_PreSkin_*]` 会由 `d3d12.dll` 跨 CommandList 自动将 `vb0` 重定向到 `cs_preskin_output_resource`；若仅在 INI 侧用 `$pb_mods_enabled` 跳过 Draw 而不由运行时同步关闭 PreSkin 的 `vb0` 重定向，会导致原版 IB 与 Mod `vb0` 错配炸模。因此 `F6` 总开关统一由 Phase 2.3 在 `d3d12.dll` 原生实现，确保零炸模风险。
3. **非默认皮肤强提示（管理器 UI + CLI 预检）**
   - **改动文件**：`src/ProjectBunny.Core/Services/Converter/Dx11ProfileMatcher.cs`、`src/ProjectBunny.App` 安装/详情页、`profiles/luciana-de-montefio.json`
   - **方案**：
     - 给 `luciana-de-montefio.json` 的泳装皮肤 `铁腕淑女` 补充 `aliases: ["铁腕淑女", "公主假日", "Swimsuit", "Summer"]`，并在 UI 卡片醒目标注「仅对皮肤【xxx】生效」，避免像 `691493`（极星澄明）和 `724707`（露西泳装）那样因穿默认皮肤而误判“不生效”。
     - 同步检查 `belle.json`、`hoshimi-miyabi.json` 等高频角色的所有官方皮肤别名。
4. **验收标准**：
   - `dotnet test -c Release` 全绿（新增 `EmptyGlowMap` 与别名匹配测试）。
   - 重转 `astra-yao-877d90-v3`、`691493`、`724707`、`748899` 全部零错误自检，UI 明确显示适用皮肤标签。

### Phase 2：DX12 Core 公共库与动态槽位识别（中投入、高收益，需 `d3d12.dll` 轻量配合）

**目标**：把当前分散在每个转换后 Mod 里的兜底贴图、槽位写死映射和开关状态，收敛到统一的 `DX12ModManager/core/` 公共层，消除单 Mod 冗余并从根本上降低 ZZZ 版本更新导致的贴图槽位漂移风险。

1. **建立 `DX12ModManager/core/` 共享资源库（对标 ZZMI `Core/ZZMI/Libraries/SlotFix/Resources`）**
   - **改动范围**：管理器初始化逻辑（`ModInstallService.cs` / `GameLauncherService.cs`）、`V3ScheduleEmitter.cs`
   - **方案**：
     - 管理器启动/更新时在 `DX12ModManager/core/` 下自动释放并维护只读公共资源：`FlatNormalMap.dds`、`EmptyGlowMap.dds` 及 `pb_core.ini`（声明 `Resource\PB\FlatNormalMap`、`Resource\PB\EmptyGlowMap`）。
     - `V3ScheduleEmitter.cs` 改为直接引用全局共享资源名（如 `ps-t4 = Resource\PB\FlatNormalMap`），不再向每个 Mod 的 `PortTextures\` 目录重复生成 136B DDS 文件。
     - 保留兼容开关：若检测到旧版 `d3d12.dll` 不支持跨文件 `Resource\` 引用，自动回退到当前单 Mod 内嵌模式。
2. **运行时按纹理格式/尺寸/Mip 动态判槽位（对标 ZZMI `SlotFix\Matches.ini`）**
   - **改动范围**：`d3d12.dll` 纹理拦截/绑定管线 + `V3ScheduleEmitter.cs` 语义槽位输出
   - **方案**：
     - 在 DX12 运行时读取绑定到 `ps-t*` 的原版贴图 `D3D12_RESOURCE_DESC`（Format、Width、Height、MipLevels），按 ZZMI 已验证的 ZZZ 3.x 纹理指纹表自动识别语义槽位：
       - **Diffuse**：`BC7_UNORM_SRGB`
       - **NormalMap**：`R8G8B8A8_UNORM`（正方形、尺寸 `>= 128`、Mips `>= 8`）
       - **Face NormalMap**：`R16G16B16A16_FLOAT`
       - **LightMap**：`BC6H_UF16`
       - **MaterialMap**：`BC7_UNORM`
     - 运行时对任意命中角色 `Draw` 且替换了 Diffuse、但未显式绑定 NormalMap 的绘制，自动在 NormalMap 语义槽位补绑 `Resource\PB\FlatNormalMap`；转换器只需声明语义绑定（或仅保留静态槽位作兼容回退）。
3. **运行时原生 `F6` 总开关 + 轻量 OSD 提示（对标 ZZMI `main.ini` + `TextPrinter.hlsl`）**
   - **改动范围**：`d3d12.dll` 输入钩子与 HUD 渲染层
   - **方案**：
     - 在 `d3d12.dll` 内置全局开关状态（默认 `F6` 切换，允许 `d3dx.ini` 自定义键位），一键禁用/恢复所有服装与外观 Mod，便于玩家与开发者秒级对比原版与 Mod 差异（复现排错效率极高）。
     - 增加极简右上角/左下角 OSD 浮层（显示 2–3 秒自动淡出），用于提示：`Mods: ON / OFF`、配置重载成功/失败、以及当前激活角色的快捷键变体切换状态（替代玩家盲按不知是否生效的体验）。
4. **多材质子部位精确材质归属（Phase 2.4：`materialGroup` 治本 + 零盲猜安全网，对标 ZZMI 原版贴图哈希命中）**
   - **问题根源**：在 DX11 ZZMI 下，像仪玄（墨形影踪）这类多材质 IB（`BodyA` 衣服、`BodyB` 皮肤、`BodyC` 胸口正中 140 顶点）不需要在 `BodyC` 显式写贴图覆盖，`BodyC` 绘制时通过 `checktextureoverride` 按原版贴图哈希自动命中 `BodyB` 材质。当前 DX12 转换器在 `Dx11ModFrontend.cs` 盲目用 `FirstOrDefault` 把同 IB 首个子部位（`BodyA`）的兄弟贴图传播给无贴图段的 `BodyC`，导致衣服贴图串台到胸口。
   - **改动范围**：`CharacterProfileModels.cs`、`FrameProfileExtractorService.cs`、`Dx11ModFrontend.cs`、`Dx11ProfileMatcher.cs` / `V3ScheduleEmitter.cs`、`profiles/yixuan.json`
   - **三层协同方案（零运行时开销）**：
     1. **Profile 模型扩展**：在 `PartDrawRange` 增加可选字段 `string? MaterialGroup = null`（旧 profile 缺省为 `null` 向后兼容）；如 `profiles/yixuan.json`（墨形影踪 `Body`）中 `BodyB` 与 `BodyC` 共用 `materialGroup: "BodyB"`。
     2. **抓帧建档自动提取**：`FrameProfileExtractorService` 在采集每个 `(firstIndex, indexCount)` 绘制段的原版 `ps-t3`（Diffuse）纹理哈希时，自动将共享同一原版 `ps-t3` 哈希的子部位归入同一 `MaterialGroup`（以组内首个子部位名命名），并在 profile 合并刷新时保留已有标注。
     3. **转换器安全网 + 按组精确继承**：
        - **安全网（`Dx11ModFrontend.cs`）**：同 IB 兄弟贴图传播改为**按 `slotKind` 唯一性判断**——仅当某槽位（如 `Hair` 的 `Diffuse`、全局共用 `NormalMap`）在同 IB 组内仅有 1 个来源时才直接传播；若存在 2 个及以上不同来源（多材质槽位），严禁盲选 `FirstOrDefault`。
        - **精确继承（Profile 匹配阶段）**：若 `PartDrawRange.MaterialGroup` 标明某无贴图子部位（如 `BodyC`）与另一子部位（如 `BodyB`）同属一个材质组，则将其同组来源（`BodyB`）的贴图精确继承给它，在零运行时开销下达到与 ZZMI 运行时哈希命中 100% 等效的准确度。
5. **验收标准**：
   - 新转换的 Mod 目录中不再生成重复的 `PortTextures\FlatNormalMap.dds`，但 `astra-yao-877d90-v3` 大腿无痕效果保持 100% 一致。
   - 游戏内按 `F6` 可无闪烁秒切原版/Mod，OSD 正常弹出并在 3 秒内淡出；贴图槽位在模拟槽位号偏移测试下仍能正确识别 NormalMap。
   - 重转 `599161`（仪玄 / 墨形影踪）时 `BodyC` 自动精确继承 `BodyB` 贴图，胸口零异常贴图；无 `MaterialGroup` 的多材质 IB 也不再将 `BodyA` 贴图盲目串台给 `BodyC`。

---

### Phase 3：`TTLib` 透明材质兼容层（分阶段落地）

**目标**：解决大量高质量丝袜、薄纱、水滴、玻璃材质 Mod 依赖 ZZMI `Libraries\TTLib\TTLib.ini`（`TTL 2.3.0`）导致在 DX12 下丢材质、黑片或直接跳过绘制的问题。

1. **Stage A（转换器层：识别、安全降级与告警，低成本先行）**
   - **改动文件**：`src/ProjectBunny.Core/Services/Converter/Dx11IniParser.cs`、`V3ScheduleEmitter.cs`、`ConversionReport` 模型
   - **方案**：
     - 解析器显式识别 `namespace = TTL`、`$\TTL\alpha`、`Resource\TTL\TransparencyTex`、`run = CommandList\TTL\Draw`。
     - 将 `CommandList\TTL\Draw` 安全映射为标准主网格 `drawindexed`（保留原有变体条件与贴图绑定，不因未知外部 CommandList 报错或吞掉绘制）。
     - 在转换报告与管理器 UI 写入明确标签：`[TTLib 降级] 检测到透明材质库调用，当前已按不透明材质渲染`。
2. **Stage B（DX12 运行时层：原生半透明混合管线，高投入）**
   - **改动范围**：`d3d12.dll` PSO 缓存与渲染 Pass 注入
   - **方案**：
     - 参考 ZZMI `TTLib` 的事件锁存（event-latched）与深度剥离思路（`PeelNearMask` / `PeelFarMask` / `LateWorldComposite`），在 DX12 侧提供两档能力：
       - **Lite 模式**：按 `$\TTL\alpha` 动态克隆对应 PSO 并开启标准 Alpha Blend（`SRC_ALPHA / INV_SRC_ALPHA`），覆盖 80% 丝袜/薄纱场景且性能开销极低。
       - **Full 模式（可选）**：实现双层深度剥离 + 后合成，解决复杂多层半透明穿插排序问题。
3. **验收标准**：
   - Stage A：挑选 3 个 GameBanana 高赞 `TTLib` 丝袜/薄纱 Mod，转换零崩溃、模型完整显示、UI 准确标注降级提示。
   - Stage B：同一批 3 个 Mod 在 DX12 下呈现正确半透明衰减且帧率下降 `< 3%`。

---

### Phase 4：`Shapekeys` 与 `HP bar` 公共库标准化映射（按需扩展）

**目标**：为依赖 ZZMI 进阶 Compute Shader 公共库（形态键动态形变、血条/编队状态联动）的少数高阶 Mod 提供清晰兼容边界。

1. **`Shapekeys`（对标 ZZMI `Libraries\Shapekeys\`）**
   - **现状识别**：检测 `ShapeKeyApply`、`ShapeKeyDataGather`、`ShapeKeySetValue` 调用。
   - **策略**：
     - 短期（转换器层）：安全剥离并记录告警，保留基础静态网格不崩溃。
     - 长期（DX12 运行时）：利用 Project Bunny 已有的 `PreSkin` Compute 注入能力，在蒙皮前阶段追加一组可选的 BlendShape 顶点偏移 Dispatch（DX12 Compute 实现难度低于 DX11 兼容层）。
2. **`HP bar`（对标 ZZMI `Libraries\HP bar\hp.ini`，`namespace = zHealthbar`）**
   - **现状识别**：检测 `OrderIds.CS` / `SummHp.CS` 或 `$\zHealthbar\*` 变量（常见于战损爆衣/血量联动 Mod）。
   - **策略**：
     - 短期（转换器层）：将 `$\zHealthbar\*` 常量折叠为满血默认值（或提供快捷键手动切换战损档位），避免条件恒为假导致模型完全不显示。
     - 长期：若社区战损 Mod 占比上升，再在 `d3d12.dll` 侧开放 UI 血条 Buffer 读取钩子。

---

## 4. 可抛弃/瘦身的旧逻辑清单与清理里程碑

结合第 1 节的架构边界分析，**绝大部分核心转换逻辑（Profile 匹配、PreSkin VB 拆装、跨部件 `vs-cb1`/`so0` 迁移、多 INI 命名空间隔离、DNF 布尔展开、`$active` 快捷键门控）必须永久保留**；仅以下与“贴图槽位猜解、单 Mod 重复兜底”相关的脆弱逻辑可随 Phase 2 落地而逐步瘦身或退役：

| 旧逻辑/代码位置 | 当前职责 | 清理时机 | 替代方案与前置条件 |
| :--- | :--- | :--- | :--- |
| `V3ScheduleEmitter.cs` 单 Mod 生成 `PortTextures\FlatNormalMap.dds` | 每个缺法线的 Mod 都复制一份 136B DDS | **Phase 2.1 完成后** | 改为引用 `DX12ModManager/core/pb_core.ini` 中的全局共享 `Resource\PB\FlatNormalMap` |
| `V3ScheduleEmitter.cs` `HasTransitivePsSlotBinding` 静态槽位补绑启发式 | 编译期递归扫描 `ps-t*` 是否绑定了 NormalMap | **Phase 2.2 完成后可降级为可选回退** | 由 `d3d12.dll` 按 `D3D12_RESOURCE_DESC` 纹理格式实时判定并自动补绑，消除硬编码槽位号漂移风险 |
| `V3ScheduleEmitter.cs` 静态贴图槽位硬编码映射表（Diffuse/Normal/Light/Material） | 按写死的 `ps-t3..t6` 槽位号转换贴图 | **Phase 2.2 完成后逐步瘦身** | 改为语义槽位输出 + 运行时按 Format/Mip 自动对位（仅保留旧版 DLL 兼容兜底） |
| 转换器内针对未知 `ZZMI` 外部库调用的零散黑名单忽略规则 | 防止 `SlotFix` / `TTLib` / `Shapekeys` 报错 | **Phase 3A + Phase 4 完成后合并** | 统一收敛为标准 `ExternalLibraryAdapter` 注册表，按库分级（支持 / 安全降级 / 显式告警） |

---

## 5. 优先级与 ROI 排期矩阵

| 阶段 | 核心事项 | 改动层 | 预估工作量 | 收益（ROI） | 建议优先级 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Phase 1.1** | `EmptyGlowMap` 自动兜底 | 仅 C# 转换器 | 0.5 天 | 高（消除残留自发光） | **已完成（`8ebd6b5`）** |
| **Phase 1.2** | 非默认皮肤强提示 + 皮肤别名补全 | 仅 C# + Profile | 0.5 天 | 极高（大幅降低“不生效”误报） | **已完成（`8ebd6b5`）** |
| **Phase 1.3** | 全局 `F6` 开关（移至 Phase 2.3 原生实现） | 管理器 + 转换器 | 0.5–1 天 | 高（秒切对比排错） | **已并入 Phase 2.3** |
| **Phase 2.1** | `core/pb_core.ini` 共享兜底资源库 | 管理器 + 转换器 + DLL | 1–2 天 | 中高（消除单 Mod 冗余） | **已完成（`2b267f7`）** |
| **Phase 2.2** | 按纹理 Format/Mip 动态判槽位 | `d3d12.dll` + 转换器 | 2–3 天 | 极高（抗 ZZZ 版本更新） | **已完成并部署（`94134b4`、`2489ab7`）** |
| **Phase 2.3** | 运行时原生 `F6` + 轻量 OSD 浮层 | `d3d12.dll` | 2–3 天 | 高（显著提升玩家体验） | **已完成（`8933a9e`）** |
| **Phase 2.4** | 多材质子部位 `materialGroup` 精确归属 + 零盲猜安全网 | Profile + 抓帧建档 + 转换器 | 0.5–1 天 | 极高（根治多材质 IB 贴图串台，零运行时开销） | **已完成（`9bf381d`）** |
| **Phase 3A** | `TTLib` 转换器安全降级与 UI 告警 | 仅 C# 转换器 + UI | 1 天 | 高（避免丝袜 Mod 直接消失） | **已完成（`6c2945b`）** |
| **Phase 3B** | `TTLib` DX12 逐像素透明延迟捕获与合成管线（`defer = end_render_pass` + `TTLMap`） | `d3d12.dll` + `pb_core.ini` + 转换器 | 5–7 天 | 高（1:1 还原高赞透明薄纱/蕾丝 Mod） | **已完成并实机验证** |
| **Phase 4** | `Shapekeys` / `HP bar` 降级与按需桥接 | 转换器 → `d3d12.dll` | 1 天（降级）/ 5+ 天（完整） | 中低（覆盖少数进阶 Mod） | **P3（按需推进）** |

---

## 6. 风险控制与回归验收基线

1. **核心回归 Mod 样本集（每次改动必跑）**
   - **`691493`（铃 / 极星澄明 · 兔女郎）**：验证非默认皮肤匹配、`Part7` 主发与切换菜单快捷键门控。
   - **`724707`（露西 / 铁腕淑女 · 泳装）**：验证超大顶点数（`2,109,374 verts` / `84MB PreSkin`）与非默认皮肤别名识别。
   - **`748899`（星见雅 / 默认皮肤 · 女神使徒）**：验证 `copy so0` 跨部件借道绘制（`d3d12.dll` 按 draw 拆分 IA + 持久 `Resource_Hair_SkinnedOut` UAV 在不透明 `73147da4` pass 内渲染，同时 `41ce04eb` 保留 PreSkin 与 `handling = skip`）。
   - **`astra-yao-877d90-v3`（耀佳音 · 女学生）**：验证 `Body` 保留原法线、`Legs` 缺法线自动补绑 `FlatNormalMap` 后大腿无蕾丝压痕。
   - **`599161`（仪玄 / 墨形影踪 · DECENSORED + Bottom Heavy）**：验证多材质 `Body` IB 下 `BodyC` 精确继承 `BodyB` 贴图（胸口零异常贴图）且 `BodyA / BodyB / BodyC` 共用 `YixuanBodyNormalMap`。
2. **自动化构建与测试门禁**
   - 每次提交前必须通过 `dotnet test -c Release` 全量单测（当前基线 **197+ 通过**，每个新特性至少补 2 条正反单测）与 `dotnet build -c Release` 零警告/零错误。
3. **版本兼容性兜底**
   - Phase 2 涉及 `d3d12.dll` 新能力（跨文件共享资源、动态槽位识别、原生 `F6`/OSD）时，管理器需校验运行时版本号，遇到旧版 `d3d12.dll` 自动回退到 Phase 1 的单 Mod 自包含输出，确保用户升级管理器不炸旧存档。
