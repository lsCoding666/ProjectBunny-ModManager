# Converter V3 与 V4 技术路线对比及核心问题解析

> **适用版本**：Project Bunny DX12 Mod Manager（Converter V4 / DX12 原生 2.0）  
> **关联文档**：[使用说明文档](USER_GUIDE.md) · [V4 架构设计](CONVERTER_V4_ARCHITECTURE.md) · [V4 实机联调复盘](CONVERTER_V4_RETROSPECTIVE.md) · [剩余四大底层缺口深度分析](DX12_REMAINING_GAPS_AND_XXMI_FORK_ANALYSIS.md)

---

## 一、一句话看懂 V3 与 V4 的定位区别

- **V3 路线（经典正则翻译管线）**：面向标准 XXMI / ZZMI 静态网格与简单条件换装包，以「行级正则替换 + 文本模板发射」为核心。它对规范的常规 Mod 转换快、结构简单，但遇到**自定义 HLSL 着色器、代码混淆、`ShaderRegex` 注入、多文件共享命名空间或复杂间接 `CommandList`** 时只能阻断并回退人工/AI 移植。
- **V4 路线（执行图编译器 × DX12 原生 2.0 运行时协同）**：在不回退 `descriptor_native_palette_views = 1` 与单次 PreSkin 高帧率基线的前提下，将离线转换器升级为 **「强类型 AST → 字节码反射 → 统一执行图（MEG）优化 → 零售签名 SM6 预编译 → 严格离线门禁」** 的五阶段图编译器，并在 `d3d12.dll` 侧配套补齐 **5 项零热路径损耗原生原语（P1–P5）**，把绝大多数原本必须人工手改的重型 DX11 Mod 纳入一键免 AI 自动转换。

---

## 二、核心技术路线全景对比

| 技术维度 | V3 经典管线 | V4 图编译器 + DX12 原生 2.0 |
| :--- | :--- | :--- |
| **INI 解析与控制流** | 多遍行级正则替换；遇到孤立 `elif`、未闭合 `if`、注释节 `//[Section]` 易出错 | 手写递归下降 **强类型 INI AST**（`IniParser` / `IniExprParser`），原生容错恢复社区野生方言，`119/119` 真实 Mod 包 AST 往返同构 |
| **跨文件与命名空间消解** | 单文件局部正则加前缀，跨文件共享 `namespace` 或无命名空间多 INI 容易漏改或冲突 | 两遍符号表 `NamespaceResolver`：支持多文件共享同一 `namespace`（含 `include = DISABLED*.ini` 拆分包）、中文 Unicode 标识符、段内 `local $var` 局部遮罩与无命名空间重名自动隔离 |
| **HLSL 着色器识别** | 依赖文件名（`Shapes.hlsl` / `draw_2d.hlsl`）与源码关键词启发式猜测，**遇混淆即失明** | 内存调用 `d3dcompiler_47.dll` 提取精确字节码反射，按纯数据流拓扑划分 8 类语义，**100% 免疫 `s001..s019.hlsl` 混淆** |
| **HLSL 编译与部署** | 仅支持少量固定模板垫片，其余直接阻断报「含自定义 HLSL」 | 离线调用 `dxcompiler.dll` + `dxil.dll` 预编译为**零售签名 SM6 `.cso`**，打包即用，规避运行时编译失败与卡顿 |
| **形态键 / 顶点变形** | 依赖固定 `StructuredBuffer`（40B），无法直接消费 `RWBuffer<uint>` 输出 | 自动串联 `VertexMorphCompute` 与内置零拷贝 **`generic_*_skin_raw40_dx12.cso`**，注入 `cache_on_iniparams = auto` 脏缓存 |
| **离屏 MRT PBR 烘焙** | 3D Draw 内联多渲染目标烘焙无法转换，导致躯干全黑或阻断 | `OffscreenBakeBuilder` 自动提升至 `[Present]` 按需脏执行，并按跨别名消费者活性裁剪无用多级 Mip 死目标 |
| **`ShaderRegex` 注入** | 直接跳过或阻断，导致镂空、薄纱、丝袜阵列材质失效 | `ShaderRegexIntentMatcher` 五类意图降维：双通道硬镂空+薄纱转译至零 DLSS 残影延迟管线；高槽 `ps-t38` 丝袜阵列直降为原生 `ps-t7` `Texture2DArray` |
| **DX12 运行时协同** | 仅使用基础 v3 PreSkin 与 2D 纹理直驱路径 | 配套 `d3d12.dll` 原语 **P1–P5**（图形管线 `Buffer<T>` SRV、`[Present]` MRT、`ib = ref` 规范化、Compute 脏跳过、`Texture2DArray` 严维度直驱）+ Win11 SwapChain 生命周期保护 |
| **离线质量门禁** | 基础语法与文件存在性检查 | 输出 `.conversion-report.json` + 强制 `PortIniValidator(strictVariables: true)` + **`v3-missing-replacement-ib`** 缺失替换 IB 静态拦截 + `PreSkin`/`IB` 独立非空守卫 |
| **产物标识与升级** | 输出 `-v3` / `(DX12 v3)` | 输出 **`-v4` / `(DX12 v4)`**，覆盖安装时自动平滑替换同源旧 `-v3` 目录并保留 `.wardrobe.json` 预设与启用状态 |

---

## 三、V4 主要解决了哪些实际痛点？

### 1. 混淆多着色器“重型 Mod”一键自动转换（如 *Night Vine v4.2*）
- **痛点**：大量精品重型 Mod 使用混淆脚本将 INI、着色器、缓冲全部重命名为无意义编号（`CustomShader001..034`、`s001..s019.hlsl`、`b001..b035`），并同时包含形态键变形、4K 离屏 PBR 贴图烘焙、2D 交互菜单与十几组 `ShaderRegex`。V3 在预检阶段就会直接阻断。
- **V4 解法**：字节码反射完全不看文件名，而是从寄存器绑定（SRV/UAV/CB/`t120`）与读写边还原整个执行图（MEG）：自闭环形态键 CS 自动接入 PreSkin，4K 5-MRT 烘焙提升到 `[Present]` 脏缓存执行，不兼容的 DX11 几何着色器（GS）与引擎 `cb0/cb1` 耦合特效被外科剪裁并折叠过渡计时器，实现零手改一键通过。

### 2. 双通道硬镂空 + 半透明薄纱在 DLSS/TAA 下的残影与黑布问题
- **痛点**：许多服装（如蕾丝胸带、薄纱裙摆）同时包含“不透明实心边缘”与“半透明纱面”。若粗暴改成普通 `SRC_ALPHA` 混合，游戏在大世界开启 DLSS/TAA 时会因缺少深度/运动矢量写入而拖出严重残影；若全部按硬镂空处理，则会丢失薄纱质感变成死黑布片。
- **V4 解法**：意图匹配器自动识别双 `CustomShader` 常量参数缓冲模式，拆分出 `TTLCutoutTex`（主 Pass 硬镂空并完整写入深度与运动矢量）与 `TTLMaskTex`（通过 `defer = end_render_pass` + 模板标记 `stencil_ref = 64` 在当前 Pass 末尾按真实透明度混合薄纱），兼顾通透质感与零 DLSS 拖影。

### 3. ZZZ 3.4+ `ps-t7` 14 层丝袜 `Texture2DArray` 与旧 Mod 2D `EmptyGlowMap` 冲突
- **痛点**：《绝区零》3.4+ 角色主色着色器将 `ps-t7` 改为 `Texture2DArray` 丝袜/MatCap 光照 LUT（2 层或 14 层）。
  - 一方面，旧运行时无法在 `NativePaletteViews = 1` 下直驱替换 `Texture2DArray`；
  - 另一方面，老 Mod 的 `Resource\ZZMI\GlowMap = ref EmptyGlowMap` 会把 2D 全黑贴图强绑到 `ps-t7`，直接覆盖丝袜透肉 LUT 导致黑丝全黑（如艾莲歌手服黑丝状态）。
- **V4 解法**：运行时原语 **P5** 放开 `TEXTURE2DARRAY` 严格维度直驱；同时 `pb_core.ini` 在绑定 2D `GlowMap` 前增加 `ps-t7->width > 0` 探测（`Texture2DArray` 在轻量跟踪下返回 `-2`），自动跳过阵列槽位并顺延至 `ps-t8`，同时支持 14 层丝袜自定义替换与旧 Mod 黑丝正常高光。

### 4. 多文件共享命名空间（`include = DISABLED*.ini`）与早期 `merged.ini` 多变体爆面
- **痛点**：
  - 拆分包（如 `艾莲-嗨丝JK.7z`）在主 INI 与 `DISABLED*.ini` 中共享同一 `namespace`，子文件以无限定名引用主文件的 `IB` 资源；若按单文件作用域改名，会导致 `IB` 丢失、实机用原版 `IB` 索引 Mod 顶点从而全身爆面；
  - 早期合集包（如 `朱鸳-清凉尻-Hazeker.7z`）通过间接 `CommandList` 按 `$swapvar` 切换 11 套顶点数完全不同的 `Position/Blend`，若误把第 1 套提权到顶层会导致其余 10 套变体全炸。
- **V4 解法**：`NamespaceResolver` 聚合共享命名空间符号表 `symbolsByNamespace` 完整消解跨文件引用，并新增 `PortIniValidator` `v3-missing-replacement-ib` 强门禁杜绝缺 IB 产物；`PreSkinChainBuilder` 逐分支保留全部异构顶点数变体的 `PreSkin` 调度。

### 5. 跨部位借用 `vs-cb1` 导致光腿上移穿模 & 局部替换导致原版刘海消失
- **痛点**：
  - 艾莲等角色的 `Hair` 与 `Body` 属于不同 `SkinnedMeshRenderer`（根节点世界矩阵存在约 14 cm 高度差），原 Mod 在 `BodyA` 中借用 `Hair` 的 `vs-cb1` 绘制光腿；若丢失 `vs-cb1` 信号而直接合并顶点，光腿会整体上移刺穿腰封（如 `艾莲-歌手服`）；
  - 当同一 `IB` 含多个子区间而 Mod 仅改了其中一段（如只改长发没改前额刘海）时，未覆盖区间容易因顶点流失配直接消失。
- **V4 解法**：`UnsupportedEffectPruner` 精准保留跨部位 `vs-cb1` 交换对，交由下游将借用光腿迁回生产者部件（`HairA`）原生根节点矩阵绘制；`V3ScheduleEmitter` 为未覆盖的兄弟子区间自动生成 `_VanillaSubpart` 保护节，确保原版刘海与配饰完整保留。

### 6. 面部眼妆失效与单骨刚体越界塌缩
- **痛点**：
  - 绝区零面部主色 Pass 在 `ps-t5` 绑定刘海投射阴影深度图（`format == 53`），旧路由误将其判为描边 Pass 导致眼妆换贴图不生效；
  - 抓帧未采集 `cs-t2` 骨骼数时，单骨刚体（如恶魔角）旧格式 `bone = 1` 越界读取零矩阵，导致模型塌缩至原点消失。
- **V4 解法**：`pb_core.ini` 对齐 `SlotFix` 将面部主色路由提至深度描边判定之前；抓帧器自动提取 `cs-t2` 骨骼数，资产升级器统一执行越界钳制与权重归一化。

---

## 四、当前局限性：V4 尚未解决的 4 类底层能力缺口

虽然 V4 已经打通了绝大多数 DX11 角色 Mod（含形态键 CS、4K 离屏 MRT PBR 烘焙、双通道镂空+薄纱、14 层丝袜阵列与 2D 交互菜单）的一键免 AI 自动转换，但在面对极端复杂 DX11 特效包时，仍有 **4 类 DX11 专属管线** 受限于 DX12 底层架构差异，目前由 `UnsupportedEffectPruner` 执行**安全剪裁或降级**（保留主模型、静态材质与交互菜单，避免黑屏/炸模/崩溃；完整底层分析与演进路线见 [剩余四大底层缺口深度分析](DX12_REMAINING_GAPS_AND_XXMI_FORK_ANALYSIS.md)）：

| 编号 | 局限类别 | V4 分类器标识 | 技术本质与 DX12 阻塞点 | 当前 V4 处置策略与实际影响 |
| :---: | :--- | :--- | :--- | :--- |
| **1** | **引擎常量缓冲耦合特效** | `GameCbCoupledEffect` | 自定义 Shader 直接读取游戏原生 `vs-cb0..4` / `ps-cb0..4`（相机矩阵、视野距离、帧时间、光照/阴影或骨骼弹簧参数）。DX12 下 Unity 的常量缓冲布局与 Root Signature 槽位与 DX11 不等价，离线侧无法静态映射。 | 安全剥离耦合特效段，保留主体模型、材质与交互菜单（例如弹簧物理/自定义视角特效会被降级移除）。 |
| **2** | **几何着色器（GS）阶段特效** | `GeometryStageEffect` | 依赖 DX11 Geometry Shader（`gs-t*` / `gs-cb*` / `gs-u*`）驱动的几何扩增、体素、动态文本或粒子火焰描边。DX12 下 GS 必须绑定完整 Graphics PSO、输入布局、RT 格式与 Root Signature，无法脱离主管线独立拼接。 | 安全跳过 GS 特效段，保留静态网格与 2D 图标/滑块交互面板（仅缺失 GS 粒子或动态文本叠加）。 |
| **3** | **后置蒙皮物理 & 动态拓扑/溶解 IB** | `VertexMorphCompute`（耦合 `copy vb0`）+ `DynamicIbOrTopologyCompute` | ① 截获游戏蒙皮后的 `vb0` 再跑二次顶点物理变形；② 在 3D Draw 期间用 Compute Shader 实时生成 `RWBuffer` 索引缓冲（`ib = ResourceDynIb` 驱动换装溶解/扫光动画）。DX12 需在 3D RenderPass 外严格调度 `UAV ↔ VERTEX_BUFFER / INDEX_BUFFER` 屏障与帧间同步。 | 后置物理跳过以保证原生 PreSkin 稳定；动态溶解 IB 自动折叠为无闪烁静态瞬时切换（保留换装结果，省略溶解过渡动画）。 |
| **4** | **通用 DXBC 汇编 `ShaderRegex` 注入** | 非已知 Intent 的 `[ShaderRegex*]` | 针对 DX11 SM5.0 DXBC 反汇编文本做指令级正则替换（如改写原生光影计算、多级 Mip 注入、纯 `RabbitFX` / `KatMatcapFX` 外部发光钩子、隐藏 UID 等）。DX12 零售着色器为签名 SM6 DXIL，无法直接套用 DXBC 正则文本补丁。 | 已知高频意图（TTL 镂空/薄纱、MatCap 阵列、主 MRT 路由）自动降维；其余 DXBC 补丁安全剥离（纯特效无 3D 网格包在队列中明确标为「暂不支持」）。 |

> **后续演进优先级**：上述 4 项缺口将按收益与热路径风险分阶段在 `d3d12.dll` 原生原语层补齐，推荐顺序为：**① 动态 IB / 后置 Compute 屏障（缺口 3）→ ② 受限只读相机/时间常量桥接槽位（缺口 1）→ ③ 高频 `ShaderRegex` 意图持续语义化沉淀（缺口 4）→ ④ 极低频 GS 特效以 CS 顶点扩增替代（缺口 2）**。

---

## 五、为什么坚持「V4 离线图编译 + 原生原语」而非「运行时全量 DX11 垫片」？

社区中存在另一条思路：在运行时伪装 `d3d11.dll`，通过全局 `DescriptorShadow` + `ShimContext` + GPU 上传哈希实时模拟完整 DX11 状态机。我们明确选择 **V4 离线图编译 + 轻量原生原语** 路线，核心权衡如下：

1. **守住大世界与光追性能天花板**：不在运行时维护全量逻辑描述符镜像，也不对每帧上传资源做 GPU 哈希扫描，始终运行在 `descriptor_native_palette_views = 1` + Single-PreSkin 极简热路径上，保证多 Mod 同屏 4K 光追高帧率与低显存占用。
2. **问题暴露在编译期，而非进游戏后黑屏/崩溃**：离线编译期就能完成 AST 校验、SM6 DXIL 零售签名验证、变量与替换 IB 完整性检查并生成 `.conversion-report.json`，确定性远高于运行时盲猜。
3. **补齐关键原语而非背负历史包袱**：只在 `d3d12.dll` 精准补齐 P1–P5 五项不污染常规热路径的原生能力，既释放了复杂 Mod 的自动移植上限，又不破坏原生渲染管线洁净度。

---

## 六、日常如何选择引擎模式？

管理器在 **「下载与转换库」** 顶部工具栏与 **「设置与诊断」** 提供三档模式：

| 模式 | 推荐场景 | 行为说明 |
| :--- | :--- | :--- |
| **`V4 图编译`（默认推荐）** | **绝大多数玩家与日常使用** | 统一走 V4 执行图编译器，覆盖常规包、多文件拆分包、多变体合集包与复杂自定义着色器包，输出 `(DX12 v4)` 产物与 `.conversion-report.json` |
| **`Auto 智能升级`** | 希望保守优先走 V3、仅遇复杂包升级 | 常规包走 V3，若预检发现自定义 HLSL、阻断项或未命中网格则自动切换 V4 |
| **`V3 经典`** | 开发者回归测试或对比排障 | 强制使用传统 V3 四阶段管线，输出 `(DX12 v3)` |

开发者或进阶用户也可通过 `pbmm.exe` 批量对比 V3 与 V4 转换效果：

```powershell
# 单包 V4 预检与转换安装
pbmm convert check <dx11-mod.7z> --converter v4 --json
pbmm convert run <dx11-mod.7z> --converter v4 --install --enable --json

# 批量语料库 V3 <-> V4 回归对账
pbmm corpus-audit <modsDir> --compare-v3-v4 --json
```
