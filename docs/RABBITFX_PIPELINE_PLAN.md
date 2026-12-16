# Project Bunny DX12 原生 RabbitFX 管线执行计划与交接文档

> 文档路径：`D:\ProjectBunny-Test\ModManager\docs\RABBITFX_PIPELINE_PLAN.md`  
> 更新时间：2026-12-16  
> 关联规划：`docs/ZZMI_PARITY_ROADMAP.md`  
> 当前代码基线：`lsCoding666/ProjectBunny-ModManager` `main` (`070d877`) + 本地未提交的 RabbitFX Stage 1 实现

---

## 1. 背景与目标

在 `D:\ProjectBunny-Test\PendingMods` 的 28 个真实 DX11 Mod 批量体检中，有 **6 个（约 21%）** 使用了 ZZMI `RabbitFX`：
- 4 款带网格的角色 Mod（5 份压缩包，其中 Remielle 有重复副本）：使用 `FXMap`（蕾丝/丝袜/内衣镂空透明）和/或 `Glowmap`（发光纹路/剑纹）。
- 1 款纯贴图哈希发光补丁（`745386-Velina Glow Eyes`，`hash = 2414f4b9`）：无网格 IB，仅靠 DX11 贴图哈希触发。

**核心架构决策（零 `d3d12.dll` 改动）**：
不走 DX11 `[ShaderRegex]` 实时改写游戏 DXIL 字节码/根签名的脆弱路线，而是直接复用 Phase 3B 已验证稳定的 **`DX12ModManager\core\pb_core.ini` + `defer = end_render_pass` + 离屏捕获/全屏合成** 架构，在游戏原生后处理 Bloom 之前的同一浮点 HDR RenderPass 末尾完成镂空合成与发光叠加。

---

## 2. 已核实的 RabbitFX 贴图通道与调用语义

通过对 `gamebanana.com/mods/531649` 官方规范与本地 4 款真实 Mod 贴图（PIL 解码统计）交叉核实：

1. **`FXMap`（新语法 `Resource\RabbitFX\FXMap = ...` / 旧语法 `ps-t18 = ...`）**
   - **Alpha 通道（A）**：控制镂空与透明覆盖度（`0` = 挖空丢弃，`255` = 完全不透明保留，中间值 = 柔和抗锯齿/半透明过渡）。
   - **Red 通道（R）**：用于 `CommandList\RabbitFX\ColorShift` 局部 HSV 换色遮罩（二期按需支持）。
   - 样本验证：`Lace.dds`（BC7_SRGB，A: zero=3604/mid=265/full=227）、`Lingerie.png`（A: zero=1487/mid=28/full=2581）、`FXmap2.dds`（BC7_UNORM，A: zero=2381/mid=28/full=1687）、`2.dds` / `5.dds`。
2. **`Glowmap`（新语法 `Resource\RabbitFX\Glowmap = ...` / 旧语法 `ps-t17 = ...`）**
   - **RGB 通道**：发光颜色（未发光区为黑）；**Alpha 通道（A）**：发光遮罩/强度系数。
   - **参数**：`$\RabbitFX\brightness`（亮度倍增，如 `2`～`90`，在内部 `R16G16B16A16_FLOAT` HDR 缓冲下即使显示器未开 HDR 也会自动触发游戏原生 Bloom）、`$\RabbitFX\interpolate`（`0` = 叠加发光，`1` = 朝目标色过渡）、`$\RabbitFX\H / S / V`（色相角度偏移、饱和度/明度百分比偏移）。
3. **3 种真实 INI 调用模式（全部需要兼容）**
   - **模式 A（常规）**：`SetTextures` → `FXMap/Glowmap` → `RabbitFX\Run` → 多个 `drawindexed`（如 `Lindverne`、`Remielle`）。
   - **模式 B（先 Run 后 SetTextures）**：`ps-t17/ps-t18` + `RabbitFX\Run` → `SetTextures` → 多个 `drawindexed`（如 `Yuzuha OG NSFW`）。
   - **模式 C（跨 CommandList 持久化）**：在子段落 `[CommandListLace]` / `[CommandListLingerie]` 里调用 `RabbitFX\Run`，返回上层 `[CommandListDrawUpper]` 后才执行 `drawindexed`（如 `Yuzuha Naughty Rebel`）。

---

## 3. 已完成的 Stage 1 实现清单（本地工作区，尚未提交）

### 3.1 代码改动文件（均在 `D:\ProjectBunny-Test\ModManager`）

| 文件 | 改动摘要 |
| :--- | :--- |
| `src/ProjectBunny.Core/Services/Dx12ModService.cs` | 新增共享常量 `CommandList\PB\RFXRun` / `RFXDraw` / `RFXReset` 及 `$\PB\rfx_*`、`Resource\PB\RFXPendingMask/Glow`；在 `EnsureSharedCoreFiles()` 生成 3 个新 HLSL 着色器并写入 `pb_core.ini` 完整状态机与合成管线。 |
| `src/ProjectBunny.Core/Services/Converter/V3ScheduleEmitter.cs` | 检测 `modUsesRabbitFx` 并计算 3D Draw 可达的 `CommandList` 集合（不触碰 2D `[Present]` UI）；在 `TranslateDrawBody()` 中将新/旧 RabbitFX 贴图与参数映射为 `Resource\PB\RFXPending*` / `$\PB\rfx_pending_*`，将 `CommandList\RabbitFX\Run` 转译为 `CommandList\PB\RFXRun`，并将 3D `drawindexed` 路由至 `CommandList\PB\RFXDraw`；在 `[TextureOverride_*Draw]` 末尾追加 `CommandList\PB\RFXReset`。 |
| `src/ProjectBunny.Core/Services/Converter/Dx11ConverterIr.cs` | 新增 `RabbitFxRunRegex`，并在 `HasTransitiveDrawCall()` 中识别 `CommandList\PB\RFXDraw`。 |
| `src/ProjectBunny.Core/Services/Converter/ExternalLibraryAdapter.cs` | 更新 RabbitFX 提示文案为“已自动转译 FXMap 透明镂空与 GlowMap 发光为 DX12 原生延迟合成管线”。 |
| `src/ProjectBunny.Core/Services/PortIniValidator.cs` | 放行 `CommandList\PB\RFXRun/RFXDraw/RFXReset`、`$\PB\rfx_*`、`Resource\PB\RFXPendingMask/Glow`，避免 v3 自检误报悬空调用或未声明跨命名空间变量。 |
| `tests/ProjectBunny.Core.Tests/Dx11ConverterPipelineStageTests.cs` | 新增单测 `V3ScheduleEmitter_RoutesRabbitFxNewAndLegacySlotsAndEmitsSharedCoreShaders`。 |

### 3.2 `pb_core.ini` 管线设计细节

1. **新增 3 个 HLSL 着色器（位于 `<GameDir>\DX12ModManager\core\shaders\`）**
   - `pb_rfx_cutout_depth.hlsl`：双线性采样 `t3`（`FXMap`），`if (c.a < 0.02) discard;`，用于只写深度不写颜色（`write_mask[0..7] = 0`, `depth_write_mask = all`）。
   - `pb_rfx_glow_capture.hlsl`：双线性采样 `t3`（`Glowmap`），以 `depth_func = equal`、`depth_write_mask = zero` 将可见像素的 Glow RGBA 捕获到 `Resource\PB\RFXGlow`（`R16G16B16A16_FLOAT`）。
   - `pb_rfx_glow_composite_ps.hlsl`：全屏合成 `Resource\PB\RFXGlow`，执行 `H/S` HSV 偏移 + `eff_brightness = brightness * (1 + V*0.01)`，输出 `float4(glowRgb * a, a * interp)`，配合 `blend[0] = add one inv_src_alpha` 统一兼容 `interpolate = 0`（纯叠加）与 `interpolate = 1`（混合替换）。
2. **`FXMap` 4 步渲染流程（在 `CommandListRFXDraw` 内）**
   - `CustomShader\PB\RFXCutoutDepth`（写可见表面深度，镂空区 `discard`）
   - `CustomShader\PB\RFXCaptureColor`（原版游戏光照 PS + `depth_func = equal` 捕获到 `Resource\PB\TTLColor`）
   - `CustomShader\PB\RFXCaptureMask`（复用 `pb_ttl_mask_a.hlsl` + `depth_func = equal` 捕获 Alpha 到 `Resource\PB\TTLMask`）
   - `CustomShader\PB\RFXComposite`（复用 `pb_ttl_composite_vs/ps.hlsl`，`root_const = (1.0, 1.0, 1.0, 0.995)`，`mask_invert = 1` 使 `coverage = mask.a` 合成回主缓冲）
3. **跨材质自动归位状态机**
   - `CommandListRFXRun`：锁存当前 pending 状态，设 `$rfx_active = 1`、`$rfx_drawn_since_run = 0`，清空 pending 槽位。
   - `CommandListRFXDraw`：若 `$rfx_active == 1` 则置 `$rfx_drawn_since_run = 1` 并走 FX/Glow 管线；否则直通普通 `drawindexed`。
   - `CommandListSetTextures` 入口：若 `$rfx_active == 1 && $rfx_drawn_since_run == 1`，自动调用 `CommandList\PB\RFXReset` 防止上一组材质的 FXMap 污染下一组普通材质（同时保留“先 Run 后 SetTextures”在尚未 draw 前不清空）。

### 3.3 已完成的自动化验证与本地部署状态

- `dotnet test tests\ProjectBunny.Core.Tests\ProjectBunny.Core.Tests.csproj`：**214 / 214 全部通过**。
- `DXC (ps_6_0)` 与 `FXC (ps_5_0)` 编译校验：3 个新 HLSL 全部 **EXIT 0**。
- `publish\pbmm.exe`：已重新 Release 单文件发布。
- `publish\ProjectBunnyModManager.exe`：**尚未重新发布**（因为当时用户桌面进程 `ProjectBunnyModManager` 正在运行，需在用户关闭管理器后执行 `dotnet publish src\ProjectBunny.App\ProjectBunny.App.csproj ... -o publish`）。
- 游戏目录 `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game\DX12ModManager\core\`：已同步最新的 `pb_core.ini` 与 3 个 HLSL。
- 4 款试验 Mod 已用新版 `pbmm.exe` 重转并原地重装进游戏目录（保留原启用状态）：
  1. `remielle-remielle-og-variant-seraphic-sin-v02-nsfw-v3`（**已启用**，`RFXRun=4, RFXDraw=91`）
  2. `yuzuha-ukinami-yuzuha-naughty-rebel-v3`（**已启用**，`RFXRun=2, RFXDraw=33`）
  3. `yuzuha-ukinami-ukinami-yuzuha-og-nsfw-order-swtich-v3`（未启用，`RFXRun=2, RFXDraw=47`）
  4. `lindverne-lindverne-sunbringer-hot-girl-lewd-order-switch-v3`（未启用，`RFXRun=6, RFXDraw=72`）

---

## 4. 下一步执行计划（供下一个 Agent 直接接手）

### Step 1：实机进游戏验收 4 款试验 Mod 并针对性调优
进游戏（或按 `F10` 热重载）逐一核查以下 4 个重点，并记录实机表现：
1. **Remielle Seraphic Sin**（`FXMap` 8K 蕾丝）：检查上衣、裙摆、翅膀边缘镂空是否干净、有无黑边/穿模/描边错位。
2. **Yuzuha Naughty Rebel**（跨 `CommandList` `FXMap`）：检查领口/袖口蕾丝（`Lace.dds`）和内衣（`Lingerie.png`）镂空是否生效，以及普通衣服部件是否保持正常不透明。
3. **Yuzuha OG NSFW**（旧语法 `ps-t17/ps-t18` + 先 `Run` 后 `SetTextures`）：检查丝袜镂空与 `brightness=2, interpolate=1` 发光是否生效。
4. **Lindverne Hot girl Lewd**（`FXMap` + `Glowmap` 组合）：检查多组丝袜/蕾丝帽/蕾丝手套镂空，以及腹部纹路（`ResourceSwordFX`, `brightness=2`）发光与 Bloom 光晕。

#### 实机高频排查点与快速调优把手（如实机出现异常，优先查这 5 项）
1. **若 `FXMap` 部位整块消失或闪烁（深度测试过严）**：
   - 检查 `CustomShaderRFXCaptureColor` / `RFXCaptureMask` / `RFXCaptureGlow` 的 `depth_func = equal`：在 ZZZ 逆向深度（Reverse-Z）+ TAA 抖动或部分显卡精度下，`equal` 可能偶发像素丢失；可先改为 `depth_func = greater_equal`（Reverse-Z 下 `greater_equal` 对应“离相机更近或相等”），或参照 `TTLCaptureColor` 去掉 `RFXCutoutDepth` + `depth_func` 改为 `depth_write_mask = zero` 对比测试。
2. **若半透明丝袜（非纯 0/1 镂空，A ∈ (0.02, 0.99)）遮住了后面透明层**：
   - 当前 `pb_rfx_cutout_depth.hlsl` 阈值是 `c.a < 0.02`；若希望仅对高不透明实体写深度、半透明薄纱不挡背后物体，可将写深度阈值收紧为 `c.a < 0.5`（同时 `CaptureColor/Mask` 用 `greater_equal` 而不是 `equal`，避免 `0.02~0.5` 半透明区被 `equal` 过滤掉）。
3. **若 `Glowmap` 发光过亮/过暗或无 Bloom**：
   - 检查游戏 `d3d12` 运行时日志确认 `RFXGlow` 是否成功 `copy_desc o0`（确认 `o0` 格式为 `R16G16B16A16_FLOAT`）；若 `brightness` 曲线偏硬，可参考 RabbitFX v7.6 对 `brightness` 做柔和映射或调整 `pb_rfx_glow_composite_ps.hlsl`。
4. **若 `Outline Pass (ps == 2)` 在镂空区域仍画出外轮廓黑线**：
   - 当前 `CommandListRFXDraw` 在 `has_fx == 1` 且 `ps == 2` 时直接跳过绘制（已避免镂空区残留黑描边）；若某 Mod 希望实心区保留描边，后续可在 `ps == 2` 时仅走 cutout 而不整段跳过。
5. **若 `DX12ModManager\core\pb_core.ini` 报错或未加载**：
   - 检查游戏根目录 `d3d12_mod.log`（或 `ProjectBunny` 日志）中是否有 `pb_core.ini` 解析告警（例如 `CustomShaderRFX*` 状态键拼写或 HLSL 编译报错）。

### Step 2：补齐 UI 管理器重编与回归体检
1. 让用户关闭桌面上的 `ProjectBunnyModManager.exe` 后，执行：
   ```powershell
   Set-Location "D:\ProjectBunny-Test\ModManager"
   dotnet publish src\ProjectBunny.App\ProjectBunny.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
   dotnet publish src\ProjectBunny.Cli\ProjectBunny.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
   ```
2. 重跑 `dotnet test -c Release` 确保 214+ 全绿；对 `PendingMods` 再次抽检确认未破坏非 RabbitFX 的 23 个 Mod。

### Step 3：提交、文档同步与发版（`v1.7.2`）
1. 更新 `docs/ZZMI_PARITY_ROADMAP.md`，记录 RabbitFX `FXMap + Glowmap` 原生支持已落地。
2. `git add` 并提交 `lsCoding666/ProjectBunny-ModManager` 到 `main`，按需打 tag `v1.7.2` 发布。

### Step 4：二期按需扩展（非阻塞，视玩家反馈决定）
- **`CommandList\RabbitFX\ColorShift`**：基于 `FXMap.r` 通道对离屏捕获颜色做局部 HSV 偏移并合成。
- **纯贴图哈希发光小补丁**（如 `745386-Velina Glow Eyes`）：在 `profiles/*.json` 的 `CharacterPartProfile` 补录原版贴图 DX11→DX12 哈希映射，使无 IB 网格的纯贴图 RabbitFX 包也能自动匹配对应部位。
- **`EngineFX` / `blendmode = 1`**：武器引擎发光联动（依赖运行时提取原版 W-Engine 发光色 Buffer，优先级低）。
