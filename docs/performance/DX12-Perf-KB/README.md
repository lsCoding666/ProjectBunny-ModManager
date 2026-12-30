# Project Bunny DX12 性能优化知识库（Read This First）

> **用途**：沉淀《绝区零》DX12 运行时（`D:\ProjectBunny-preskin-pr`）与 ModManager（`D:\ProjectBunny-Test\ModManager`）的所有实测硬件限制、已证伪死胡同、源码热路径调研报告、版本帧率演进及编译审计速查手册。**任何后续性能会话开始前请先读本文件，避免重复踩坑！**

## 目录索引
1. [01-百万槽位堆与descriptor_mirror根因复盘.md](./01-百万槽位堆与descriptor_mirror根因复盘.md) — **必读！** NVIDIA 百万槽位硬上限（2026-12-08 首证 + 2026-12-19 `DIRECT_DRAW_DIAG` 再证）与 `descriptor_mirror = 0` 白黄强发光完整证据链。
2. [02-Wave5-四大热点深度调研与改动清单-20261219.md](./02-Wave5-四大热点深度调研与改动清单-20261219.md) — Wave 5 Track 1~4 源码级调研与落地明细。
3. [03-后续优化候选与防踩坑清单.md](./03-后续优化候选与防踩坑清单.md) — Wave 10 剩余底座攻坚候选池、已完工项勾销与安全运维红线。
4. [04-Wave6-Wave8-ETW驱动性能优化全景复盘-20261219.md](./04-Wave6-Wave8-ETW驱动性能优化全景复盘-20261219.md) — Wave 6 -> Wave 7 -> Wave 8 从 `47.43 FPS` 到 **`74.83 FPS`（`+57.8%`）** 的完整数据账单与 ETW 实战方法论。
5. [05-Wave9-ETW深度复盘与Wave10底座攻坚方案-20261219.md](./05-Wave9-ETW深度复盘与Wave10底座攻坚方案-20261219.md) — Wave 9（`02aeef90d9f2`）四轨交付、65/65 WARP 审计、Mod 执行压缩至 `~0.12 ms/帧` 实证。
6. [06-Wave10-ETW复盘与Wave11-Lock消融方案-20261220.md](./06-Wave10-ETW复盘与Wave11-Lock消融方案-20261220.md) — Wave 10（`a0ef70c4be16`）三轨落地与 `dumpbin` 抓获 `gpuStart != 0` 堆 5 条 `lock` 指令复盘。
7. [07-Wave11-Lock消融与显存自动回收复盘-20261220.md](./07-Wave11-Lock消融与显存自动回收复盘-20261220.md) — Wave 11.2（`30a191a97b4c`）彻底消融 5 条硬件 `lock` 指令（`d3d12.dll` 占比 **`28.41% → 23.73%`**、纯底座首破百帧 **`100.51 FPS`**、`5->4` 降至 **`0.41 ms`**）+ 显存 LRU/预算自动回收 + 8K Mip-0 跳过 + 根治上游 `.dds` 误当 Buffer 翻倍占显存 Bug（整卡显存 **`15.1 → 11.8 GB`**，进程显存直降 **`3.6+ GB`**）。
8. [08-Wave12热路径与PreSkin-VB0防串模复盘-20261220.md](./08-Wave12热路径与PreSkin-VB0防串模复盘-20261220.md) — Wave 12 三路 ETW 热路径微调（重负载 **80 FPS** / 初始 **~90 FPS** / 零显存泄漏）+ 元数据 IB 哈希碰撞根因与 `vb0PreSkinProducerTag` 零配置防串模架构 + Mod 与转换器排障全记录。
9. [09-战斗切人卡顿与V4重型Mod独立缓存攻坚复盘-20261227.md](./09-战斗切人卡顿与V4重型Mod独立缓存攻坚复盘-20261227.md) — **里程碑（`v2.7.0` → `v2.7.1` / Wave 5.1–5.6）！** 战斗切人卡顿五轮优化（战斗显存淘汰 `488→0`、`valid_fails 3,392→2`、`d3d12.dll 37.94%→29.01%`）+ 38.3 万面超重型 V4 Mod（`eldreda`）离线探针连抓 3 大真凶（修复 `ExpressionParser` 裸 `null` 静默丢行 + 判空 `textureFilter` 放行 + 绘制内原生/已覆写 SRV 同槽暂存恢复，占卜屋帧率 **`55–60 → 73 FPS`**、GPU 占用 **`62% → 80%–92%`**）+ Wave 5.5–5.6 战斗高频切人收口（`remielle` 19 项 RabbitFX 属性突破 16 上限、后台 LRU 精准淘汰替代整表清缓存、零空分配 `vector`、永久阻断 64 次退避，实机战斗 `indep_cache` 达 **`100.0%` 满命中 / 零阻断 / 零失效**、`d3d12.dll 34.76% → 30.38%`）。
10. [10-PR1-9负优化审查与战斗双分辨率RT乒乓根治复盘-20261229.md](./10-PR1-9负优化审查与战斗双分辨率RT乒乓根治复盘-20261229.md) — **里程碑（`v2.10.0` / `v1.3.51.30` @ `069f083`）！** 审查修复 PR #1–#9 四处负优化/无感点（`TryExecuteFixedIndexed` 首行快拒与局部扩容判定、`IDxcCompiler3` TLS 复用+退出检测、`<70%` 充裕显存三档驻留根治 20s 误杀后台队友贴图 `evict 147→0` + `PTP_WORK` 激活命名空间后台预热 + 2D 回读过滤）+ 三轮战斗 ETW 深度攻坚（修复 `DX12DirectDescriptorPrefilterCache` `evaluated` 0% 负缓存命中 Bug、4KB 栈快照消除每笔 120KB 绑定查询零初始化、放行声明式 `ClearUav` 进 `IndependentDrawCache`、拆分 `NativeCbv` 与 `Texture2DSrv` 槽位掩码、4 路扁平 `IaViewHashMemo` 替代 13.1 万节点 `unordered_map`、**按资源内置 6 槽多分辨率 `copy_desc` RT/RTV 复用池 + `copy_desc o0` 无阻断缓存重放根治同帧双分辨率 HDR Pass 每帧两次重建 29MB RT 导致 10s 后掉回 58 帧的终极真凶** + 512 槽 PreSkin TLS 扩容），实机连续 35s×2 轮重度战斗从 **`46.29 FPS` 跃升至稳态 `91.9–112.7 FPS`（25s 均帧 `100.70 FPS`、`0 blocked`、`99.89%` 命中、`UnityPlayer.dll` 反超 `d3d12.dll`）**！
11. [11-附加DLL隔离注入与跨显卡DLSS5共存全链路复盘-20261230.md](./11-附加DLL隔离注入与跨显卡DLSS5共存全链路复盘-20261230.md) — **最新里程碑（`v2.11.0` / `v1.3.53.3` @ `50e02b41ab4c`）！** 类 XXMI `[System] extra_libraries` 外部隔离支架目录加载（游戏根目录零额外 PE）+ 根治 ReShade / OptiScaler / DLSS 5 共存四大底层拦路虎（① `DXGIHooks` 外源 SwapChain 虚表链式解包；② 排除游戏自带 `sl.interposer.dll` + `sPrimaryDeviceWrapped` 硬性前置门控防主设备漏包；③ **实机模块顺位 `#63 -> #67 -> #84` 取证定位后台线程晚于 `sl.dlss.dll` 导致 `SR None`，落地主线程首笔 `LoadLibrary*` IAT 零锁同步引导赶在 `#64` 预载 `dxgi.dll` 与 `OptiScaler.dll`**；④ GitHub Release 智能过滤 `-source.zip` + `.7z`/SFX/单层目录拍平 + 原位补丁 `OptiDllPath` 与 `[DlssNr] Enabled=true`）+ **`.pdata` 异常表双路径调用图交集定位 ImGui 运行时零改包无损中文汉化（595 词条 + 雅黑动态烘焙）** + **CNB 国内镜像优先 / GitHub 403 网页穿透三层加速（`extensions-mirror` `latest: false` + GPL-3.0 同包源码归档）** + **跨代际傻瓜式多倍帧生成（RTX 50 原生 `2x–6x`/动态多倍；非 50 系免改注册表内存态 DXGI 伪装 + 游戏自带无重影 `libxess_fg` `2x–4x`）**（487/487 xUnit 全绿）。
12. [scripts/](./scripts/) — 可复用实机诊断脚本（`pb_pipe_diag.py`、`capture_etw.ps1`、`audit_active_mods.py`、`build_audit_deploy.ps1`）与 C++ ETW 解析源码（`scripts/etw/etl_*.cpp`）。

---

## 一、固定基准测试环境
- **硬件 / 游戏**：RTX 5080（Tier 3），《绝区零》v3.4.0（`-use-d3d12`），4K，光追 ON，帧生成 OFF。
- **固定点位**：占卜屋门口固定机位，挂载 **31 套** 已启用 v3 Mod（当前前台角色叶瞬光 `ye-shunguang-5aa4f4-v3`，含 RabbitFX 发光与遮罩）。
- **默认门控（`d3dx.ini`）**：`reserve_direct_draw_slots = 1`、`descriptor_native_palette_views = 1`、`descriptor_mirror = 1`（默认开启）、`mod_runtime_optimizations = 1`、`expression_short_circuit = 1`。
- **无 Mod 地板参考（`mod_execute = 0`）**：`81.7–85.9 FPS`（`11.65–12.24 ms`）。

---

## 二、红线禁区：已实证的硬件/引擎死胡同（严禁重复尝试！）

| # | 已证伪方向 | 确凿实测证据 | 正确替代方案 |
|---|---|---|---|
| **1** | **试图在 NVIDIA 显卡上为 ZZZ 主堆启用 `reserve_direct_draw_slots`（DirectDraw 原位槽）或直接关闭 `descriptor_mirror = 0`** | ZZZ 主渲染 CBV/SRV/UAV shader-visible 堆大小正好为 `1,000,000`。**2026-12-08 独立 D3D12 测试 + 2026-12-19 实机 `DIRECT_DRAW_DIAG`** 双重证实：RTX 5080 上 `CreateDescriptorHeap(1,000,064)` 返回 `0x80070057 (E_INVALIDARG)`，退回 0 预留槽，导致 `direct_batches = 0`（100% 走 `ModDrawSrvLegacy`）。关闭 `descriptor_mirror = 0` 会令所有 `ps-tN` 动态贴图与 `RFXCaptureGlow` 失效，角色全身 50x 白黄强发光。详见 [01](./01-百万槽位堆与descriptor_mirror根因复盘.md)。 | 保持 `descriptor_mirror = 1`，全力优化 `ModDrawSrvLegacy`（零拷贝/无锁/复用）与 `DX12CpuDescriptorPages` 写入路径；绝不从游戏逻辑 1M 堆内部偷尾槽（环绕覆盖必花屏/崩溃）。 |
| **2** | **试图把 `generic_lbs_skin_dx12.cso` 改为 Root SRV（`SetComputeRootShaderResourceView`）** | `generic_lbs_skin_dx12.hlsl:24` 调用了 `SourceVertices.GetDimensions(count, stride)`（`bufinfo`）。D3D12 Root SRV 不携带 `NumElements`，会导致 D3D12/WARP 行为未定义。 | 保留 Descriptor Table 绑定，通过栈数组 `SavedComputeBindings`、TLS 池化 `DX12CustomComputeSession` 和同堆跳过 `SetDescriptorHeaps` 提速。 |
| **3** | **对已安装 `port_v2.ini` 跑外部一次性正则脚本删 `[ShaderRegex_ArmDrawChain]`** | `[ShaderRegex_ArmDrawChain]` 全部 31 套合计仅占 `0.14 ms/帧`；且 `2026-12-19 15:40:01` 的一次性正则脚本遇到双空行文件时直接吞掉了 30/140 套 Mod 的全部 `[Resource*]` 与 `[TextureOverride*]`。 | 仅通过 `ModManager` 的单元测试覆盖过的 `V3ScheduleEmitter.cs` 生成/迁移 INI，严禁手写正则批量改写已安装 `port_v2.ini`。 |
| **4** | **在 INI 层用 `CommandListProxy`（`CommandList\PB\RFXSubDraws = ref ...`）做动态批处理** | 2026-12-19 实测负优化 `+1.80 ms/帧`（`46.24 -> 42.68 FPS`）。 | 在 C++ 运行时侧缓存/合并，而非 INI 代理重定向。 |
| **5** | **从旧 ZIP 还原 `port_v2.ini` 后忘记清理 `a354e7dd`** | `v1.8.0` 及以前旧包里含 `[TextureOverride_*_UncoveredSkip]`（`hash = a354e7dd`），会冻结 Unity 全局后处理 Quad 的 Bloom RT，导致切角色时残留蓝色星星残影。 | 凡还原历史 ZIP 后必须立刻执行 `pbmm.exe repair-v3` 清理 `a354e7dd`。 |

---

## 三、占卜屋固定点位帧率演进记录（31 套 Mod，`descriptor_mirror = 1` 画面 100% 正常）

| 阶段 | 关键改动 | 稳态 FPS | 帧时间 (ms) | 相对基线 | 产物 SHA256（前 12 位） |
|---|---|---|---|---|---|
| 初始基线（2026-12-19 上午） | Track A/B + Track B2 | `47.43 FPS` | `21.08 ms` | 基线 | `9fcf8d0d38c4` |
| Pass 1 & Pass 2 | 命名空间变量计划、`IndependentDraw` 缓存地基、离屏 `outputOverride` 尾合批、PreSkin 局部减负 | `51.99 FPS` | `19.23 ms` | `+4.56 FPS` (`-1.85 ms`) | — |
| Wave 3 | `DerivedCallerPsoSnapshot`、`ModDraw` 零分配/池化、`HookWorkFlags` relaxed 化 | `50.76 FPS` | `19.70 ms` | `+3.33 FPS` (`-1.38 ms`) | — |
| Wave 4 | 修复 `tlsIndependentCache` 4 大 0% 命中阻塞（命中率跃升至 **95.7%**）+ 3 态固定槽检查 | **`56.59 FPS`** | **`17.67 ms`** | **`+9.16 FPS` (`-3.41 ms`)** | `266ad3bfd211` / `743ead36ee7e`（含 `DIRECT_DRAW_DIAG`） |
| **Wave 5（实测完成）** | Track 1~4 全线落地（`ModDrawSrvLegacy` 零拷贝去锁 + `fastNegMemo` 复活 + `[Present]` 编译条件与纯变量段缓存 + `nativeTex2DSrvBits` 位图 + `DX12CpuDescriptorPages` 16MB->1MB + `TextureHashEager` 自动门控） | **`56.96 FPS`** | **`17.56 ms`** | `+9.53 FPS` (`-3.52 ms`)；瀑布：`mod_draw_commands=1.26ms`, `mod_draw_apply=1.06ms`, `mod_present=1.03ms`, `mod_dispatch=1.02ms`, `mod_keys=0.41ms`, `mod_execute=0 -> 74.69 FPS (13.39ms)` | `1488f29953e3` |
| **Wave 6（实测完成）** | 解除 `fastNativeSrvPath` 与 `CurrentSrvPropertyWithState` 的误门控（`!DescriptorMirror -> !DescriptorSrv`）、通用 `[Present]` 执行器支持 `postSkipTargets` + `postOnly` 编译条件跳转 + 线程局部 `pureSegments` 缓存、`DX12CommandPhaseCurrent` 无锁原子读、`ReadAcquire` 消除每帧 Present CAS、按 `$active` 门控跳过非当前角色热键 Win32 轮询 | **`58.8–59.6 FPS`** | **`16.88–17.15 ms`** | `+11.4~12.2 FPS` (`-4.06 ms`)；`mod_present+mod_keys` 从 `1.44ms -> 0.12ms`！剩余 4 大块：`mod_dispatch 1.17ms`、`mod_draw_commands 1.02ms`、`mod_draw_match 0.87ms`、`mod_draw_apply 0.68ms`、`static/pso/residual 0.81ms`（`mod_execute=0` 地板 `80.98 FPS / 12.35ms`） | `fef33c405154` |
| **Wave 7（实测完成，首次稳态破 60 FPS）** | 4 路大改：切断 `CopyBufferRegion`/`Map-Unmap` 无用回读与 OS Loader Lock 风暴 + `MarkDefaultBufferGpuWritten` TLS 无锁化；统一 `ShaderOverrideNegativeCache`（修 0% 命中）+ `readSrvProps` 根签名预解析与位图直读 + `psHash` TLS 缓存 + `mComputeResources` 池化 + 8192-bit 双哈希布隆 + 修复 `gHasShaderFixCandidates`；`pendingDrawSrvRestore` 原位上移 `DX12SimulateContext` + 同环兄弟根表复用 + 跳过 1M 环堆 sighting 锁；PreSkin 直写 `resizedVertex` UAV 去 `CopyBufferRegion`/4 Barrier + 零分配 POD 键探测 + `TryForwardNoopDispatch` + 稳定 `gPreSkinOutputResizeGeneration` | **`59.93 FPS`** | **`16.69 ms`** | `+12.50 FPS` (`-4.39 ms`)；`nvidia-smi` 实证 GPU 仅占 **61–65%**（100% CPU 受限！）；`mod_draw_*+mod_dispatch` 从 `3.74ms -> 2.74ms`（`-1.00ms`），`mod_draw_apply=0.28ms`、`mod_draw_match=0.23ms`、`mod_execute=0 -> 76.32 FPS (13.10ms, GPU 78–80%)` | `764c4f0d3d2c` |
| **Wave 8（实测达成 75 FPS！）** | 基于 5 秒 ETW 硬件采样 + `d3d12.pdb` 精准狙击 `TID=41408` 渲染线程：`nativeTexture2DSrvs` 无锁 seqlock + 批处理位图 + 非对称 RCU 零原子 `FastHeapPodTlsCache` + 修复 `>256` 槽堆 `bigMru[8]` 抖动 + 零冷写 `EraseCurrentRecord` + `CopyDescriptors` 连续目标槽批合并 + 单行 `FastBlock` / 2KB L1 位图；全量 ASCII `ToLower` + 零分配 `EqualsI`/`StartsWithI` + `SetShaderConstant` 进独立缓存 + 透明 `drawLocalAliasKeys` + `postSkipTargets` 去空转；`GpuVa` 去全局独占锁 + 平铺 32MiB 分片 + 稳住 `gPreSkinActiveGeneration`；`DX12ActiveIaState` 原位 Reset + 代际平铺 `computeBufferStates` + PSO 决策缓存预分配与选择性退役环 | **`74.83 FPS`** (`74.65–75.01`) | **`13.37 ms`** | **`+27.40 FPS` (`-7.71 ms`, `+57.8%`)**！单波暴涨 `+14.90 FPS (-3.32 ms)`；GPU 占用升至 **81–82%**；`mod_execute=0` 底座跃升至 **`92.98 FPS (10.76 ms, GPU 92%)`**；全 31 套 Mod 总开销仅剩 **`2.61 ms`**（`mod_draw_match=0.05ms`, `mod_draw_apply=0.26ms`, `mod_draw_commands=0.56ms`, `mod_dispatch≈0.69ms`, `skipAll/bindings/present≈1.05ms`） | `e3e0f74d8fc8` |
| **Wave 9（ETW 四轨落地 + 65/65 WARP 全绿）** | 32B AoS `NativeTexture2DSrv` + `CopyChunkedSlotIfChanged` 去锁去 `shared_ptr` + 单块零拷贝镜像透传 + 2-way `FastHeapPodTlsCache` + 2048 槽 `gResourceGenEpochs` + `ResourceWrapper` 直传；代际平铺 `DX12TextureTransitions` + `DX12CallerOutputs` 零分配/门控 + `FlatDecisionTable` + 256 槽 `gFastStatePtrTls` + `DX12LazyProfScope`；修复 PreSkin POD 探测死代码 Bug + `CompiledDirectPreSkinPlan` + `resizedCpu` UAV 复用 + `lastRetainedPreSkinHeap`；解除 `SetShader` 缓存阻塞 + `readSrvProps` 直读 32B AoS + 无锁 `IniParams` + `SyncDescriptorHeaps` 6× 锁消除 + 延迟 2KB IA 拷贝 | **`~75 FPS`**（玲兔女郎 148.1 绘制/帧；`mod_execute=0` `92.56 FPS`） | `13.3–15.2 ms`（按前景/角色） | 同机位 GPU 占用 **`64–69% -> 76–80%`（`+11%`）**；`ntdll` **`-25%`**、`SRWLOCK` **`-38.4%`**；`5->4` 录制底座 **`1.05 -> 0.83 ms`**、`3_no_drawcmd_disp` **`84.29 -> 88.27 FPS`**；`indep_cache` 命中 **97.5%**（`blocked` 减半至 `2/帧`）；Mod 解释/匹配/探测 CPU 合计压至 **`~0.12 ms/帧`** | `02aeef90d9f2` |
| **Wave 10（三轨底座减负 + 65/65 WARP 全绿）** | 轻量 `sTlsFastReaderSlot` + 延迟 `DescriptorCopyCallScope` + CPU 堆 64B AoS `NativePaletteBufferRecord` + `NeedsHeapVersion`/`NeedsSlotIdentity` + 单页 `InvalidateWriteVersionRange`；全局 `DX12DiagProf::LazyScope`（~260 处）+ `mDescriptorIncrementCache[4]` + `ResourceWrapper::GetGPUVirtualAddress` 快返；`gBufferResolveDestroyEpochAtomic` + TLS 缓存前置 `GpuVa` 分片锁 + `PreSkinRedirectPossible` 内联 min/max+64-bit 布隆过滤 + `DX12ResourceAliasStore` 快返 | **`76.6–78.7 FPS`**（玲兔女郎 152.2 绘制/帧；`mod_execute=0` **`93.52 FPS`**） | **`12.71–13.05 ms`** | `+2~3 FPS`；`5->4` 录制底座再降 **`0.83 -> 0.73 ms`（累计 `-30%`）**；`DX12DiagProf::Scope`（`42->0`）、`CurrentThreadReaderSlot`（`80->0`）、`PreSkinIaRedirect`（`65->0`）全清零；`TryResolveFromGpuVaWrapper` `-56%`；ETW+`dumpbin` 揪出 `gpuStart != 0` 堆 5 条硬件 `lock` 指令共 `1,080` 样本留待 Wave 11 | `a0ef70c4be16` |
| **Wave 11.2（硬件 `lock` 消融 + 显存自动回收 + 根治 `.dds` 双分配 Bug）** | 无 `lock` 脏标记+奇偶提交 `DX12DescriptorHeapVersion`、`nativeTex2DSrvBits`/`liveSlotBits` 全量单字节无锁原子化 + 8B 快跳过；`gLoadedResources` LRU + `IDXGIAdapter3` 78% 预算守护 + `IndependentDrawCache` 活跃刷新 + `<captured>` 别名解绑 + 8K Mip-0 零开销跳过 + 拷贝池/PreSkin/TLS 清理 + 修复 `ResourceConfigLooksLikeBuffer` 把 `.dds` 误当原始 Buffer 双分配 | **`78.6–78.9 FPS`**（叶瞬光 147.6 绘制/帧；`mod_execute=0` **`100.51 FPS` 首破百帧！**） | **`12.67–12.73 ms`** | **`d3d12.dll` ETW 暴跌 `28.41% -> 23.73%`（`-20.4%`）**，5 处 `lock` 热点清零；`3_no_drawcmd_disp` **`+9.73 FPS`**（`97.52 FPS`）；`5->4` 录制底座降至 **`0.41 ms`**（相对 W8 `-61%`）；整卡显存 **`15.1 -> 11.8 GB`**（空余 `4.1 GB`），自动回收 `2.94 GB` + Mip-0 省 `832 MB` + `other_tex_mb` 归 `0` | `30a191a97b4c` |
| **Wave 12（三路 ETW 终极微调：稀疏跳槽 + GpuVa 去 512 扫描 + IA/别名缓存）** | `CopyDescriptors` 8B `std::countr_zero` 稀疏跳槽 + 拆分 `RecordConstantBufferView` 512B 栈帧与纯 CBV 零调用快返 + `DX12CpuDescriptorPages` 首 64B 紧打包 + `DescriptorCopyCallScope` 零初始化消除；消灭 `gResourceLock` 512×144B 线性扫描 + 32B `GpuVaWrapperEntry` + 区间校验 256 槽负缓存前置；`IASetVertexBuffers` 单槽快路径 + `vbAuxDirtyMask` + `DX12ResourceAliasStore::Resolve` 版本化无锁 TLS 缓存 | **`79.2–80.1 FPS`**（刚进游戏初始态 **~90 FPS**，切一圈角色+UI 稳态 **~80 FPS**；`mod_execute=0` **`100.26 FPS`**） | **`12.49–12.62 ms`** | `GpuVa` 线性扫描（`149->0`）、`DescriptorCopyCallScope`（`94->0`）、`AliasStore::Resolve`（`42->0`）清零，`SetGraphicsRootDescriptorTable` `-48%`、`IASetVertexBuffers` `-40%`；长时切角色累计自动回收 **`5.48 GB`**（318 张）+ Mip-0 省 **`1.76 GB`**，进程显存稳在 `9.3 GB`，按 F10 仅变动 `8 MB`（零泄漏实证） | `ff8eff1eb6f8` |
| **v1.3.48（PreSkin VB0 身份防串模 + 命名空间活跃守卫）** | 针对元数据式 `DX12HashIaBufferContentView` 等索引数网格碰撞，落地 `vb0PreSkinProducerTag` 逐绘制校验 + 同命名空间 `PreSkin` 8-Present 活跃守卫 + 全量现有 v3 Mod 零配置自动关联 | **同 Wave 12**（未打 Mod 角色跑图省去 30+ 次/帧误判绘制与 264 MB 死锁显存） | **同 Wave 12** | 彻底根治开 F6 后地图砖柱变黑三角、报亭/喵吉阴影丢失、未打 Mod 角色（真斗胸口）串模问题；全套 WARP 审计全绿，已合入 `5718bed` 并打包 `ModManager v1.11.0` | `072177978cfd` |
| **v2.7.1 / Wave 5.2–5.6（重型 V4 缓存突破 + 战斗 100% 满命中）** | 修复 `ExpressionParser` 裸 `null` 静默丢行；放行判空 `textureFilter`；绘制内原生/已覆写 SRV 同槽暂存零开销恢复；`mSavedCallerSrvSlots` 零空分配 `vector`；后台 LRU 精准 `weak_ptr` 淘汰不整表清缓存；`$A=$B` 源覆写自动降级；`readResourceProps` 上限 `16→256` 打通 `remielle` 多部件 RabbitFX；静态 `.dds` 按名校验豁免；永久不可缓存绘制 64 次退避；单桶 `kMaxVariants 4→8` | **占卜屋 38.3 万面 `eldreda` 前台 `55–60 → 73 FPS`**（GPU `62% → 80%–92%`） | **`13.7 ms`**（超重型 V4 前台） | 实机战斗 4 套重型 V4 高频切人 `indep_cache` 达 **`9,653 / 0 blocked (100.0%)`**、`valid_fails = 0`、`d3d12.dll 34.76% → 30.38%`；5/5 WARP 审计全绿，已合入 `f4f4668` 并随 `ModManager v2.7.1` 发布 | `61b4261ce10f` |

---

## 四、编译、5/5 WARP GPU 审计、命名管道与部署速查

### 1. 编译（必须先加载 `vcvars64.bat`）
```powershell
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vcvars = "$(& $vswhere -latest -products * -property installationPath)\VC\Auxiliary\Build\vcvars64.bat"
# 审计版：
cmd /c "`"$vcvars`" >nul && cmake --build D:\ProjectBunny-preskin-pr\build\pr-audit-u --target dx12_runtime_audit -j 16"
# 正式生产版（无计时开销）：
cmd /c "`"$vcvars`" >nul && cmake --build D:\ProjectBunny-preskin-pr\build\release-fast-u --target DirectX12 -j 16"
```

### 2. 必过 5 项 WARP GPU 审计（缺一不可，全部 exit 0 才允许部署）
在 `D:\ProjectBunny-preskin-pr` 下并行运行：
- `.\build\pr-audit-u\src\DirectX12\audit\dx12_runtime_audit.exe`
- `.\build\pr-audit-u\src\DirectX12\audit\dx12_runtime_audit.exe --d3d11on12-interop`
- `.\build\pr-audit-u\src\DirectX12\audit\dx12_runtime_audit.exe --device-controls-parity`
- `.\build\pr-audit-u\src\DirectX12\audit\dx12_runtime_audit.exe --shader-override-rendering-parity`
- `.\build\pr-audit-u\src\DirectX12\audit\dx12_runtime_audit.exe --customshader-remaining-parity`

### 3. 命名管道通信规范（`ProjectBunny-DX12-<PID>`）
- 发送 UTF-8 字符串，**不要带尾部 `\n`**。
- 使用**单次 `$c.Read($buf, 0, 65536)`**（不要用 `while (-not $c.IsMessageComplete)`，会卡 10 秒等 EOF）。
- 常用命令：`STATUS`、`STAGE_GATES`、`DIRECT_DRAW_DIAG`、`DIRECT_DRAW_DIAG\treset`、`KEY\treload_config\ttap\t0\t0`。

### 4. 部署三端对齐规范
- 严禁强杀 `ZenlessZoneZero.exe` 或 `ProjectBunnyModManager.exe`；部署游戏目录前先检测 `Get-Process -Name ZenlessZoneZero`。
- 每次正式版 `d3d12.dll` 必须三端 SHA256 一致：
  1. `D:\ProjectBunny-preskin-pr\build\release-fast-u\src\DirectX12\d3d12.dll`
  2. `D:\ProjectBunny-Test\ModManager\publish\runtime\d3d12.dll`（同步更新 `runtime-meta.json` 小写 `sha256`，UTF-8 无 BOM）
  3. `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game\d3d12.dll`

### 5. 5 秒实机 ETW 硬件 CPU 采样 + `nvidia-smi` 诊断速查
- **判断 CPU / GPU 受限**：`nvidia-smi --query-gpu=utilization.gpu,utilization.memory,clocks.gr,power.draw --format=csv,noheader,nounits`。
- **抓取 5 秒实机 CPU 采样（管理员权限，无需重启游戏）**：
  ```powershell
  wpr.exe -start CPU -filemode
  Start-Sleep -Seconds 5
  wpr.exe -stop <out.etl>
  ```
- **解析要点**：`PerfInfo/SampledProfile` (opcode 46) 在 ISR/DPC 上下文触发，`EventHeader.ProcessId == -1`，需先 2-pass 解析 `ThreadGuid` 建立 `tid -> pid` 映射；结合同目录 `D:\ProjectBunny-preskin-pr\build\release-fast-u\src\DirectX12\d3d12.pdb` 与 `C:\Windows\System32\ntdll.dll` 导出表即可直出单核渲染线程 Top 函数与 `SRWLOCK`/堆分配热点。
