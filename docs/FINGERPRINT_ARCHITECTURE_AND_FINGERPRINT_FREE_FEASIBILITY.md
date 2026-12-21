# Project Bunny V4 角色指纹库现状、快速抓帧能力边界与“脱离指纹库”可行性分析

> 文档路径：`docs/FINGERPRINT_ARCHITECTURE_AND_FINGERPRINT_FREE_FEASIBILITY.md`  
> 生成日期：2026-12-20  
> 代码核验基线：`V4ConverterService.cs`、`FrameProfileExtractorService.cs`、`profiles/eldreda.json`、`docs/ZZMI_PARITY_ROADMAP.md`

---

## 1. 核心结论

1. **当前 V4 离线转换器仍然强依赖角色指纹库**（`CharacterProfileService` + `Dx11ProfileMatcher`），纯离线状态下**不可能**脱离指纹库。
2. **快速抓帧（`Ctrl+Alt+F9` 极速探针 `ExtractFromSkinProbeFile`）并非抓不到核心字段**：除了 `threadsX` 固定填 `64` 之外，`csHash`、`paletteSrvSlot`、`blendStride`、`materialGroup` 全部均可直接捕获或自动推导，且探针内部**已经在现场计算 DX11 兼容几何哈希**。
3. **“脱离指纹库”在技术上可行，但必须把资产身份匹配从离线转换器下沉到 `d3d12.dll` 运行时**；落地前可通过 10 分钟实证对照实验量化判定走“彻底零指纹（方案 A）”还是“半脱离极简指纹（方案 B）”。

---

## 2. 为什么当前 V4 仍必须依赖角色指纹库？

V4 解决的是**“管线与逻辑编译”**（混淆多 INI 扁平化、形态键 CS 串联、离屏 5-MRT 烘焙、`ShaderRegex` 意图降维、零售签名 SM6 编译），而角色指纹库解决的是**“跨代资产身份映射”**。

以 `profiles/eldreda.json`（挽昼 `Body` 部位）为例，两者存在天然断层：

| 侧别 | 实际拥有的关键标识 | 典型真值（`eldreda.json` / `Body`） |
| :--- | :--- | :--- |
| **原版 DX11 Mod 包** | `knownDx11Hashes` (IB)、`knownDx11VbHashes` (VB)、`match_first_index` | IB: `31c1e79c`；VB: `2cab3bb8` / `03f36789` / `72328ad0` / `84ee898b` |
| **DX12 `d3d12.dll` 目标** | `dx12IbHash`、`preSkin.{csHash, t0PositionHash, t1BlendHash, paletteSrvSlot, blendStride, threadsX}`、`ranges[].materialGroup` | IB: `484dc6ff`；`csHash`: `0e413398e86f7c2d`；`t0`: `1bb3d4c0`；`t1`: `5e4112fd`；`paletteSrvSlot`: `2`；`blendStride`: `32` |

在 `V4ConverterService.cs` 的执行主干中，指纹库承担三项不可替代的职责：

1. **跨代哈希对齐**：离线跑 `pbmm convert` 时游戏未运行，转换器无法从 DX11 哈希通过解析公式推算出 DX12 下的 `dx12IbHash`、`t0PositionHash` 与 `t1BlendHash`。
2. **部位 `PreSkin` 绑定与严格门控**：`BuildGraphAndMatch` 在完成四段 MEG 图优化后，仍调用 `Dx11ProfileMatcher.Match(...)` 对齐每个 3D 网格的 `Part.PreSkin` 与 `ranges`；若 `UnmatchedMeshCount > 0`，严格模式会直接中止转换。
3. **增量自动学习**：转换并通过零错误自检后，若启用 `EnableProfileAutoLearn`，会调用 `Dx11ProfileMatcher.CollectLearnedMappings` 与 `_profileService.LearnDx11Mappings(...)` 将新发现的 DX11→DX12 映射自动回写至本地指纹库。

---

## 3. 快速抓帧（`Ctrl+Alt+F9`）字段采集能力核查

对照 `src/ProjectBunny.Core/Services/FrameProfileExtractorService.cs` 中的 `ExtractFromSkinProbeFile` 实现，逐项核查 5 个关键字段的真实采集情况：

| 字段 | 快速抓帧能否获取 | 代码依据与采集逻辑（`FrameProfileExtractorService.cs`） | 备注 / 边界条件 |
| :--- | :--- | :--- | :--- |
| **`csHash`** | **可直接抓到** | 直接读取探针 JSON 的 `preskins[].cs`（第 497、634 行）。 | 与全量抓帧一致，精确到当前蒙皮 CS。 |
| **`paletteSrvSlot`** | **可直接抓到** | 读取探针 `inferred.palette_slot`（第 434、453、637 行），仅字段缺失时回退 `2`。 | **比传统全量目录抓帧（第 310 行写死 `2`）更准确**。 |
| **`blendStride`** | **可直接抓到** | 优先读取 `inferred.blend_stride`，缺失时回退 `blend` SRV 的 `stride` 或 1-bone CS 特判 `4` / 默认 `32`（第 435、458–463、638 行）。 | 自动区分常规 4-bone (`32`) 与 1-bone (`4`) 蒙皮。 |
| **`materialGroup`** | **可自动推导** | 从 `draws[].dx11_textures` 提取 `slot == 3`（原版 `ps-t3` Diffuse）哈希记入 `RangeDiffuseHashes`（第 654–670 行），再在多段子部位中将共享同一原版 `ps-t3` 哈希的段归为同一 `MaterialGroup`（第 792–827 行）。 | **唯一边界**：若按 `Ctrl+Alt+F9` 当帧有子部位被视锥剔除未渲染，或该条 Draw 未采到 `slot == 3`（导致 `RangeDiffuseHashes.Count < 2`），则安全留空 `null`，不会误猜串台。 |
| **`threadsX`** | **固定写 `64`** | 快速抓帧（第 639 行）与全量抓帧（第 312 行）均硬编码 `ThreadsX: 64`。 | 它对应的是我们替代蒙皮着色器（`generic_*_skin_raw40_dx12.cso`）自身的 `[numthreads(64, 1, 1)]`，无需从游戏原生 CS 反推。 |

### 关键发现：探针已具备现场计算 DX11 兼容哈希的能力

在 `FrameProfileExtractorService.cs` 第 475–493 行与第 649–655 行可以看到，`Ctrl+Alt+F9` 探针输出的 JSON **已经包含 `d3d12.dll` 现场算出的以下 DX11 兼容哈希**：

- `preskins[].dx11_hashes.{blend, vlr, position}`
- `draws[].dx11_ib_hashes`
- `draws[].dx11_vb1_hashes`
- `draws[].dx11_textures`（`slot = 2..7`）

这意味着：**“在 DX12 下按 DX11 口径识别原版几何资源”的核心算法在 `d3d12.dll` 中其实已经走通了一大半**，目前只是仅在手动触发 `Ctrl+Alt+F9` 时执行用于离线建档，尚未下沉到常规渲染热路径。

---

## 4. “脱离指纹库”的两条演进路线

### 方案 A：彻底脱离角色指纹库（运行时 DX11 兼容哈希 + 动态 PreSkin 接管）

- **架构思路**：
  1. 将 `Ctrl+Alt+F9` 探针里已验证的 `dx11_compat_hash` 计算逻辑提炼为 `d3d12.dll` 的轻量按需缓存（仅在新的几何 Buffer / PreSkin Dispatch 首次出现时算一次并缓存，避免每帧重复开销）。
  2. V4 离线转换器不再强制查 `profiles/*.json`，直接将 Mod 原版 DX11 哈希（`ib` / `vb0` / `vb1`）写入 `port_v2.ini`（声明 `hash_mode = dx11_compat`）。
  3. 运行时在 `PreSkin Dispatch` 命中 `t0`/`t1` 的 `dx11_compat_hash` 时，直接从当前 Dispatch 上下文动态获取 `paletteSrvSlot`、`blendStride`、`csHash` 与输出缓冲并接管蒙皮；多材质子部位隐式贴图继承则由运行时基于原版 `ps-t3` 哈希的 `checktextureoverride` 补齐。
- **收益**：游戏上线新角色、新皮肤当天即可直接一键转换并游玩 Mod，彻底告别抓帧建档与指纹库维护。
- **核心工程挑战**：
  1. **合批缓冲切片精度**：Unity DX12 常将多个子网格合批进大 Buffer（带 `StartVertex` / `StartIndex` 偏移），必须保证按需哈希的字节切片口径在各种角色/武器/配饰上与 DX11 100% 稳定对齐。
  2. **首帧 Readback 开销控制**：需将首次出现网格的哈希计算做成异步/分帧或 Upload Heap 拷贝拦截，防止切换角色或进图瞬间掉帧卡顿。
  3. **跨部位借用与多材质继承**：需在运行时补齐 `checktextureoverride` 及跨部位 `vs-cb1`/`so0` 重定向所需的部位关联信息。

### 方案 B：低风险“半脱离”（运行时自推导易变参数 + 极简指纹缓存）

- **架构思路**：
  1. 将容易随游戏版本漂移的 `csHash`、`paletteSrvSlot`、`blendStride`、`threadsX` 与 `materialGroup` 全部下沉到 `d3d12.dll` 运行时动态识别，离线配置文件不再写死这些字段。
  2. 离线端仅保留最轻量的 `DX11 IB/VB ↔ DX12 IB/T0` 映射表，并把现有 `Ctrl+Alt+F9` 极速探测升级为本地静默自动缓存（新角色首次亮相时自动补齐）。
- **收益**：大幅降低 80% 以上的指纹维护与版本失效风险，实现复杂度与卡顿风险极低，适合作为方案 A 落地前的平滑过渡，或在方案 A 遇到个别合批字节重排时的兜底方案。

---

## 5. 下一步最低成本实证验证（决定走方案 A 还是方案 B）

在修改 `d3d12.dll` 热路径之前，建议执行一次 **10 分钟量化验证**：

1. **抽样覆盖**：选取 5–10 个高频代表角色（如 `eldreda`、`hoshimi-miyabi`、`yixuan`、`astra-yao`、`belle`），提取 `Ctrl+Alt+F9` 探针现场算出的 `dx11_ib_hashes`、`dx11_hashes.{position, blend, vlr}` 与 `dx11_textures`。
2. **盲测命中率**：将这批现场算出的哈希与 `PendingMods` 中对应角色的 30+ 款真实 DX11 Mod 的 `[TextureOverride*]` 哈希做离线自动对账，统计 **IB 命中率** 与 **VB/PreSkin 命中率**。
3. **开销测量**：在 `d3d12.dll` 中单独统计单次角色切换时计算这批 `dx11_compat_hash` 的累计 CPU/GPU 耗时（ms）。
4. **决策门槛**：
   - 若 **IB + PreSkin 命中率 ≥ 95%** 且 **单角色首帧计算耗时 < 5 ms**：直接立项 **V4.5 零指纹模式（方案 A）**，保留现有指纹库作为旧包兼容兜底。
   - 若命中率受限于 Unity DX12 底层合批或顶点重排存在明显盲区：优先落地 **方案 B**（运行时动态推导 PreSkin 参数 + 极速探测静默缓存）。
