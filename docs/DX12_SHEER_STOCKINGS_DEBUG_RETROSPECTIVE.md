# ZZZ DX12 透肤丝袜变厚黑排查与通用修复复盘

- **日期**：2026-12-23 / 2026-12-24
- **涉及仓库**：`D:\ProjectBunny-preskin-pr`（`d3d12.dll` 运行时）、`D:\ProjectBunny-Test\ModManager`（Converter V4 编译器与启动器）
- **复现案例**：绝区零（ZZZ）大世界场景，Eldreda Sunbringer Night Vine（`eldreda-eldreda-sunbringer-night-vine-full-ver-4-2-v4`）
- **最终产物**：`d3d12.dll`（`10,933,760` 字节，SHA256 `68CD7E34B988BA2BAEEBC3ED77351EF59EEEF3AE576C4394BE23B5B49BB79B48`）

---

## 1. 问题现象

- 角色鞋子渲染正常，但大世界场景下腿部丝袜失去透肤效果，呈现厚黑质感，与上半身透肤材质明显不一致。
- 该效果由 Mod 内的 `[CommandList225C]` 与 `CustomShader2250..2253`（Compute Shader 材质参数改写链，即 `ps-cb3` 拷贝/修改/回写流程）控制：
  1. 先以 `(ps-t7->array > 1 || ps-t8->array > 1)` 识别大世界主渲染 Pass；
  2. 将 `ps-t7` / `ps-t8` 替换为 `Resource026`；
  3. 通过 `Resource225M3 = ref ps-cb3` 捕获当前材质常量缓冲，校验 `Resource225M3->size` 为 `2112` / `2128` / `2304` 后，运行 `CustomShader2251`（`dispatch = 3, 1, 1`）改写透肤参数写入 `Resource225O1`，再执行 `ps-cb3 = copy Resource225O1` → 绘制 → `ps-cb3 = ref Resource225M3` 还原。

---

## 2. 排查历程与四层通用根因

本次问题并非单一 Bug，而是由**编译器剪枝、运行时 CBV/状态机、以及 `NativePaletteViews=1` 极速路径描述符跟踪**四层串联缺陷共同导致。

### 阶段一：编译器剪枝与 CBV 还原链路（`ModManager` + `DX12CommandListExecutor.h`）
1. **Converter V4 误剪与 CBV 大小对齐**：在 `UnsupportedEffectPruner.cs` 与 `V4IniCodeGenerator.cs` 中修复了对材质 CBV 改写链的保留逻辑，并在生成 `port_v2.ini` 时兼容 DX12 256B 对齐后的 CBV 尺寸（如 `2128 || 2304`）。
2. **`DX12CommandListExecutor.h` 中 `explicitRef` 语义与默认堆 CBV 状态转换**：
   - `ps-cb3 = ref Resource225M3` 此前仅在 `explicitCopy` 或源名以 `Resource` 开头时进入资源别名路径，补齐 `explicitRef` 判定。
   - 当 `ps-cb3` 来自 `DEFAULT` 堆或未处于 `VERTEX_AND_CONSTANT_BUFFER` 状态且需 256B 尾部补齐时，在 GPU 侧通过专用 256B 对齐 `DEFAULT` CBV 缓冲完成 `CopyBufferRegion`，并显式处理源资源 `COPY_SOURCE` 状态切换与恢复，消除早先触发的游戏崩溃。
3. **RenderPass 内禁止独立 Compute Dispatch（`DX12CustomCompute.cpp:9678`）**：
   - 在 `DX12RunCustomCompute` 入口补充 `state->inRenderPass` 检查，避免在活动 RenderPass 内非法插入独立 Compute Dispatch 导致驱动崩溃。

### 阶段二：实机命名管道抓包定位真正阻塞点
上述修复部署后（`d3d12.dll` SHA256 `4805FFEB...`），大世界丝袜依然厚黑。直接通过实机命名管道 `\\.\pipe\ProjectBunny-DX12-5000` 抓包取证：

| 检查项 | 实机捕获结果 | 结论 |
|---|---|---|
| `STAGE_GATES` / `d3dx.ini` | `descriptor_native_palette_views = 1`，导致 `logical_descriptor_reads: false`、`logical_view_reads: false`、`physical_mirror_reads: true` | 运行时处于 `NativePaletteViews` 极速路径，全量逻辑视图查询关闭 |
| `TRACE_ARM op=draw_indexed ib_hash=baf88643` | 命中腿部绘制 `TextureOverride_Legs_LegsA_3Draw`，PS 为 `36b2c3c37e57ca47`（`shader_id=570`，`filter_index=1`） | 腿部主 Pass 正常命中 |
| `dxc.exe -dumpbin` 反汇编 `SHADER 570` | `PSV0` 绑定表确认：`ps-t7` 类型为 **`Tex2DArray`**；`ps-cb3` 大小为 `2120`B（DX12 256B 对齐为 `2304`B） | Mod 条件与实机 Shader 绑定完全匹配 |
| `TRACE_ARM op=dispatch` | 全帧 296 次 Dispatch 中，`dispatch(3, 1, 1)` 命中次数为 **0** | `[CommandList225C]` 外层条件直接为 FALSE，`CustomShader2250..2253` 从未执行 |

### 阶段三：锁定 `NativePaletteViews=1` 下的两个核心描述符缺口
顺着实机证据反查 `src\DirectX12\Tracking\`，定位到两个隐藏在极速路径下的通用缺陷：

1. **缺陷 A：`NativeTexture2DSrv` 丢弃 `Texture2DArray` 视图**
   - `DX12ResourceTrackerHooks.cpp:355`（`StoreNativeTexture2DSrvSlotRaw`）仅接受 `desc->ViewDimension == D3D12_SRV_DIMENSION_TEXTURE2D`，遇到 `D3D12_SRV_DIMENSION_TEXTURE2DARRAY` 直接清空槽位。
   - 导致 `ps-t7->array` 在运行时恒返回 `0`，`[CommandList225C]` 首行 `if ... && (ps-t7->array > 1 || ps-t8->array > 1)` 恒为 FALSE，整段透肤改写链被跳过。

2. **缺陷 B：`NativePaletteViews=1` 下描述符表 CBV 缺少查询回退**
   - `DX12DescriptorQuery.cpp:1218`（`DX12FindDescriptorSummariesByCpuHandle`）在 `!CompleteLogicalViews()` 时直接提前返回全 0。
   - `DX12BindingTracker.cpp` 的 4 处描述符表解析点（`:1250`、`:1298`、`:1419`、`:4328`）只给 `D3D12_DESCRIPTOR_RANGE_TYPE_SRV` 接了 `DX12FindNativeTexture2DSrv` 回退，**完全没有给 `D3D12_DESCRIPTOR_RANGE_TYPE_CBV` 接回退**。
   - 即使修通 `Texture2DArray`，随后的 `Resource225M3 = ref ps-cb3` 与 `Resource225M3->size` 仍会因查不到描述符表 CBV 而失效。

---

## 3. 零开销通用修复设计

为保证 `NativePaletteViews=1` 极速路径不产生性能回退，两项修复均以**零额外内存分配、零额外热路径锁、零额外拷贝循环**为设计红线：

1. **复用 32 字节对齐槽位（`DX12DescriptorRecords.h`）**
   - `DX12ChunkedDescriptorStore<NativeTexture2DSrvRecord>::Slot` 保持 `alignas(32)` / `sizeof(Slot) == 32` 不变。
   - 利用 `flagsAndOccupied` 中尚未使用的高 2 位：
     - `kFlagIsTex2DArray = 1u << 6`：标记 `Texture2DArray` SRV，复用已有 `UINT16 arraySize` 字段存储数组切片数。
     - `kFlagIsCbv = 1u << 7`：标记描述符表 CBV，复用 `resourceGeneration`（64 位）存 `BufferLocation`，复用 `width` + `height`（共 32 位）存 `SizeInBytes`。
   - `ReadSlotPackedLockFree` 允许 `kFlagIsCbv` 槽位（`resource == nullptr`）无锁读取，使现有 `CopyStagingNativeTexture2DSrvRangeRaw` 在 `CopyDescriptors` 时**自动一并搬运 Texture2D、Texture2DArray 与 CBV**，无需新增任何数组或循环。
   - `ReadSlotLockFree` 过滤掉 `kFlagIsCbv`，新增 `ReadCbvSlotLockFree` / `TryReadNativeCbvLockFree` 专供 CBV 读取。

2. **无锁写入与按需反查（`DX12ResourceTrackerHooks.cpp` / `DX12DescriptorQuery.cpp` / `DX12BindingTracker.cpp`）**
   - `StoreNativeTexture2DSrvSlotRaw` 放行 `D3D12_SRV_DIMENSION_TEXTURE2DARRAY`。
   - `RecordConstantBufferView` 在 `NativePaletteViews=1` 热路径直接调用 `StoreNativeCbvSlotRaw` 写入 `{BufferLocation, SizeInBytes}`（仅 seqlock + 整型写，不做资源查找）；若该槽原为 Palette 缓冲则仅清 Palette（`skipTex2DClear = true`）。
   - `DX12FindNativeTexture2DSrv` 按 `rec.isTex2DArray` 还原 `D3D12_SRV_DIMENSION_TEXTURE2DARRAY` 及 `Texture2DArray.ArraySize`。
   - 新增 `DX12FindNativeCbv`，仅在 Mod 实际查询描述符表 CBV 时才按需调用 `CompleteDescriptorSummaryBufferGpuVaInfo` 解析底层 `ID3D12Resource`、`resourceOffset` 与 `viewSize`。
   - `DX12BindingTracker.cpp` 全部 4 处描述符表查询点对 `D3D12_DESCRIPTOR_RANGE_TYPE_CBV` 接入 `DX12FindNativeCbv` 回退。

---

## 4. 改动文件清单与部署校验

### `D:\ProjectBunny-preskin-pr`（本次 `d3d12.dll` 变更）
- `src/DirectX12/Tracking/DX12DescriptorRecords.h`：32B 紧凑槽位扩展 `kFlagIsTex2DArray` / `kFlagIsCbv`、`PackFromCbvDesc`、`ReadCbvSlotLockFree`、`TryReadNativeCbvLockFree`。
- `src/DirectX12/Tracking/DX12ResourceTrackerHooks.cpp`：放行 `TEXTURE2DARRAY`，新增 `StoreNativeCbvSlotRaw` 并接入 `RecordConstantBufferView`。
- `src/DirectX12/Core/DX12ModState.h`：声明 `DX12FindNativeCbv`。
- `src/DirectX12/Tracking/DX12DescriptorQuery.cpp`：`DX12FindNativeTexture2DSrv` 支持 `TEXTURE2DARRAY`，实现 `DX12FindNativeCbv`。
- `src/DirectX12/Tracking/DX12BindingTracker.cpp`：4 处描述符表查询点接入 `DX12FindNativeCbv`。
- `src/DirectX12/ModRuntime/DX12CommandListExecutor.h`：`explicitRef` 语义与默认堆 CBV 状态切换/256B 对齐拷贝保护。
- `src/DirectX12/ModRuntime/DX12CustomCompute.cpp`：`state->inRenderPass` 保护。

### 构建与双端同步记录
- 编译命令：`ninja -C D:\ProjectBunny-preskin-pr\build\release-v230 src/DirectX12/d3d12.dll`（exit code 0）
- 产物 SHA256：`68CD7E34B988BA2BAEEBC3ED77351EF59EEEF3AE576C4394BE23B5B49BB79B48`
- 已同步路径（校验一致）：
  - `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game\d3d12.dll`
  - `D:\ProjectBunny-Test\ModManager\publish\runtime\d3d12.dll`

---

## 5. 经验沉淀与排查建议

1. **不要只靠静态推演，尽早用实机命名管道取证**：早期仅从 `port_v2.ini` 和 `DX12CommandListExecutor.h` 推断容易忽略运行时的 `d3dx.ini` 门控状态；一旦通过 `\\.\pipe\ProjectBunny-DX12-<PID>` 抓到 `STAGE_GATES` + `TRACE_ARM op=dispatch` + 实机 PS 反汇编，两处根因在几分钟内即可闭环确认。
2. **命名管道 PowerShell 读取注意单次读取**：`\\.\pipe\ProjectBunny-DX12-<PID>` 是单请求单响应长连接协议，读取时应单次 `$pipe.Read($buf, 0, 262144)` 后立即 `$pipe.Dispose()`，不可循环读到 `0`，否则会挂起占用管道。
3. **`NativePaletteViews=1` 极速路径的隐性盲区**：凡是 Mod 依赖描述符元信息（如 `->array`、`->size`、描述符表 `ps-cb*` / `ps-t*` 的 `ref` 与 `copy`），在 `logical_view_reads=false` 模式下必须显式检查 `NativePaletteViews` 回退链路是否覆盖了对应的 `ViewDimension` 和 `DescriptorRangeType`。
4. **Release 零成本扩展技巧**：优先审计现有热路径紧凑槽位的空闲 bit 与对齐填充字节，通过位标记复用已有 `ChunkedDescriptorStore` 与 `CopyDescriptors` 搬运路径，可避免引入新的缓存行缺失与额外遍历开销。

> **后续演进（`v3.2.0`）**：对于更复杂的 DX11 混淆 DXBC `ShaderRegex` 丝袜/材质引擎（含 34 次方各向异性油光、10 贴图 `t72..t84` 屏幕空间 `ddx/ddy` 接缝边缘光及 RabbitFX 发光纹身协同），参见 [`MOD_FIX_KNOWLEDGE_BASE.md`](MOD_FIX_KNOWLEDGE_BASE.md) 中的 **KB-095**（DXBC-Albedo SM6 Compute 提升 + 3 节点光学基兜底与四波 ETW 性能根治）与 **KB-096**（**`PB_DXIL_INLINE_V2` 像素级 1:1 实时 DXIL SESE 内联 `ShaderRegex` 主路径**）。
