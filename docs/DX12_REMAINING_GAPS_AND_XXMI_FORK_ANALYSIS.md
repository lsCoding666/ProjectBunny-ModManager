# Project Bunny DX12 / V4 剩余四大底层能力缺口与 `myparsleycat/XXMI-Libs-Package-Forked` 对照分析

> 文档路径：`docs/DX12_REMAINING_GAPS_AND_XXMI_FORK_ANALYSIS.md`  
> 生成日期：2026-12-20  
> 适用基线：`d3d12.dll` Native 2.0（P1–P5 已闭环，`v1.3.46+native2.0-p1p5`） / `ModManager` `v4` 分支（Converter V4 图编译器）  
> 核心标尺案例：`Eldreda Sunbringer Night Vine full ver 4.2`

---

## 1. 背景与现状锚点

Converter V4 与 `d3d12.dll` Native 2.0（原语 P1–P5）已完成以下核心能力的自动编译与原生运行：

- **单次 PreSkin 与形态键 CS 串联**：保留静态/动态形态键变形链，编译为零售签名 SM6 `.cso` 并注入 `cache_on_iniparams = auto`。
- **离屏 MRT 实时贴图烘焙**：支持 `[Present]` 按需脏触发 4096×4096 5-MRT PBR 烘焙与 `Buffer<T>` / `StructuredBuffer` SRV 读取。
- **已知语义 `ShaderRegex` 降维转译**：`AlphaCutoutDiscard`（蕾丝镂空）自动转译为 `CommandList\PB\TTLDraw`；`MatCapArrayOverride`（高槽 `Texture2DArray` 丝袜材质）自动降维为原生 `ps-t7` Direct-Draw SRV；`BakedMrtSurfaceOverlay` 主通道自动路由至 `ps-t3..6`。

在此基础上，若要对 `Night Vine v4.2` 等极端复杂 DX11 Mod 做到 **100% 特效级复刻**，当前仍由 `UnsupportedEffectPruner.cs` 安全剪裁或降级的 **4 类 DX11 专属管线** 即为现阶段剩余的底层能力缺口。

---

## 2. 剩余四大底层能力缺口拆解

| 编号 | 缺口名称 | V4 分类器判定（`UnsupportedEffectPruner.cs`） | 技术本质与 DX12 阻塞点 | 当前 V4 处置策略 |
| :--- | :--- | :--- | :--- | :--- |
| **Gap 1** | **引擎常量缓冲耦合特效** | `HlslSemanticCategory.GameCbCoupledEffect` | 自定义 Shader 直接读取游戏原生 `vs-cb0..4` / `ps-cb0..4`（相机矩阵、视野距离、时间、光照/阴影参数）。DX12 下 Unity 的常量缓冲布局与 Root Signature 槽位与 DX11 不等价，离线侧无法静态映射。 | 安全剥离特效段，保留主模型、静态材质与交互菜单。 |
| **Gap 2** | **几何着色器阶段特效** | `HlslSemanticCategory.GeometryStageEffect` | 依赖 DX11 Geometry Shader（`gs-t*` / `gs-cb*` / `gs-u*`）驱动的几何扩增、体素或粒子描边。DX12 下 GS 必须绑定完整 Graphics PSO、输入布局、RT 格式与 Root Signature，无法脱离主管线独立拼接。 | 安全跳过 GS 特效段，保留主网格与交互菜单。 |
| **Gap 3** | **后置蒙皮物理 & 动态拓扑/溶解 IB** | `VertexMorphCompute`（耦合 `copy vb0` / `GameCb`）+ `DynamicIbOrTopologyCompute` | ① 先截获游戏蒙皮后的 `vb0` 再跑二次顶点物理变形；② 在 3D Draw 阶段用 Compute Shader 实时生成 `RWBuffer` 索引缓冲（`ib = ResourceDynIb` 驱动过渡溶解动画）。DX12 需在 3D RenderPass 外严格调度 `UAV ↔ VERTEX_BUFFER / INDEX_BUFFER` Resource Barrier 与帧间同步。 | 后置物理跳过以保原生 PreSkin 稳定；动态溶解 IB 折叠为无闪烁静态网格切换。 |
| **Gap 4** | **通用 DXBC 汇编 `ShaderRegex` 注入** | 非已知 Intent 的 `[ShaderRegex*]` 补丁 | 针对 DX11 SM5.0 DXBC 反汇编文本做指令级正则替换（例如改写原生光影计算、多级 Mip 注入、RabbitFX 特殊着色器钩子、隐藏 UID 等）。DX12 零售着色器为签名 DXIL（SM6），无法直接套用 DXBC 正则文本补丁。 | 已知 Intent（TTL 镂空、MatCap、主 MRT 路由）自动降维；其余 DXBC 补丁安全剥离。 |

---

## 3. `myparsleycat/XXMI-Libs-Package-Forked` 能否解决上述 4 个问题？

### 3.1 项目定位与 ZZMI DX12 接入特征

- **项目性质**：基于 `SpectrumQT/XXMI-Libs-Package` 的非官方自定义 `d3d11.dll` 分支（亦为 `nahida-desktop` 默认内置的 XXMI 库提供方），面向 GIMI / WWMI / ZZMI / EFMI，主打 DX11 性能优化、NVIDIA Smooth Motion 兼容以及**实验性 DX12 / Vulkan 兼容层**。
- **ZZMI DX12 运行方式**：将发版中的 `dxcompiler.dll` 与 `dxil.dll` 放入 `d3d11.dll` 同级的 `ZZMI` 目录，在 XXMI Launcher 中开启 **Unsafe Mode** 并添加 `-use-d3d12` 启动参数直接加载旧版 ZZMI Mod。
- **作者官方定调**：发布页明确声明 DX12/Vulkan 支持处于 **Experimental** 状态，**不保证功能正常或性能优于 DX11**。

### 3.2 针对四大缺口的逐项评估

| 对应缺口 | `myparsleycat` 能否解决 | 依据与实测局限 |
| :--- | :--- | :--- |
| **Gap 1：引擎常量缓冲耦合** | **基本不能** | ZZZ 在 DX12 下的着色器与常量缓冲布局不同于 DX11。社区实测在 ZZMI DX12 下，连依赖原生着色器/寄存器识别的 `hide uid` 等 Mod 也全部失效；深度耦合 DX11 引擎寄存器的混淆特效同样无法保证生效。 |
| **Gap 2：几何着色器特效** | **不能** | DX12 下 GS 受限于完整 Graphics PSO 匹配，项目未声明通用支持 ZZMI DX12 几何着色器特效透传，且无法将能力迁移到 Project Bunny 的原生 `d3d12.dll` 架构。 |
| **Gap 3：后置蒙皮物理 & 动态 IB** | **不能且易触发性能瓶颈** | 该兼容层在 DX12 下自身就面临显存生命周期与性能开销问题（曾修复因纹理不释放导致的 DX12 VRAM 暴涨崩溃；ZZZ 用户仍反馈存在吃系统内存不走显存、帧率明显低于 DX11 与卡顿现象），难以稳定承载高频动态 UAV↔VB/IB 同步。 |
| **Gap 4：通用 `ShaderRegex` 注入** | **思路可参考，但 ZZMI 现状未打通** | 它确实引入了 `dxcompiler.dll` + `dxil.dll` 参与运行时着色器处理（开启诊断日志时存在严重卡顿反馈），但依赖 `ShaderRegex` 的代表性组件在 DX12 下依然受阻：WWMI DX12 / EFMI Vulkan 必须使用作者专用魔改 RabbitFX 包，而 **ZZMI DX12 下最新版 RabbitFX 直接不生效**。 |

### 3.3 两条技术路线对比与建议

- **`myparsleycat` 路线（XXMI 运行时兼容层）**：免转换直接硬跑 DX11 Mod，但强绑定 XXMI Launcher 与 Unsafe Mode，分发文档缺失，且把 DX11→DX12 的结构性差异转移到了运行时黑盒中，导致 ZZMI DX12 下存在 RabbitFX 失效、隐藏 UID 失效、内存/显存异常与帧率倒挂。
- **Project Bunny 路线（`d3d12.dll` Native 2.0 + Converter V4）**：离线通过图编译与字节码反射将可移植管线编译为签名 SM6 `.cso`，运行时保持零热路径膨胀与确定性可验证输出。
- **实操建议**：不要以该分支替代 Project Bunny；如需评估原版 `Night Vine v4.2` 在兼容层下的实际表现，可将其作为**一次性黑盒对照组**在 XXMI（Unsafe Mode）下实测观察，但真正补齐这 4 项能力仍需在 `d3d12.dll` 内按需建设原生原语。

---

## 4. `d3d12.dll` 原生补齐优先级路线建议

若后续计划向 **100% 复刻复杂特效 Mod** 演进，建议按“视觉收益 / 实现复杂度 / 热路径风险”分四级推进：

1. **P1（最高性价比）：动态拓扑/溶解 IB 与后置 Compute Barrier 原语（Gap 3）**
   - 在 `d3d12.dll` PreSkin / RenderPass 边界增加受控 `UAV → INDEX_BUFFER / VERTEX_BUFFER` 屏障与只读后置蒙皮快照，可解锁过渡溶解动画与部分二次布料/物理变形，且无需触碰游戏原生 PSO。
2. **P2（中高收益）：受限引擎常量缓冲只读镜像桥接（Gap 1）**
   - 在主角色 Draw 命中时捕获固定语义的相机/时间常量（如 ViewProj 矩阵、相机世界坐标、帧时间）并注入约定槽位（如 `b13`），供 V4 编译的自定义 Shader 读取，避免直接硬耦合游戏不稳定的 `cb0..cb4` 偏移。
3. **P3（按需语义化，不走通用文本正则）：扩展 `ShaderRegexIntentMatcher` + `pb_core.ini` 公共管线（Gap 4）**
   - 延续 V4 的“意图降维”策略：针对高频刚需特效（如常用 RabbitFX 发光/Rim/溶解模式、自定义隐藏 UID 通道）沉淀为标准语义原语，而不是在运行时硬做 DXIL 汇编文本正则修补。
4. **P4（最低优先级）：Geometry Shader 特效（Gap 2）**
   - 现代 DX12 管线中 GS 兼容性差、PSO 组合爆炸风险高且在全库 119 包中占比极低；优先考虑对少量代表性特效用 Compute Shader 扩增顶点缓冲替代，而非在 `d3d12.dll` 中构建通用 DX11 GS 代理层。
