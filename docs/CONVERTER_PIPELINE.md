# DX11 → DX12 自动转换器架构与排障速查 (`CONVERTER_PIPELINE.md`)

本文档记录 v1.4.0 P2 编译器化重构后的四阶段管线架构、模块职责以及高频故障的精准定位表。

---

## 1. 四阶段单向依赖管线

入口调度器：[Dx11AutoConverterService.cs](../src/ProjectBunny.Core/Services/Dx11AutoConverterService.cs)（~273 行），仅负责编排 4 个阶段，无耦合逻辑：

```text
  原始 ZIP / RAR / 7z / 目录
            │
            ▼
  [Stage 0] ModSourceVfs.cs (173 行)
            统一只读虚拟文件系统（屏蔽压缩包与文件夹差异）
            │
            ▼
  [Stage 1] Dx11ModFrontend.cs (1,243 行)  ──▶  Dx11ConverterIr.cs (452 行)
            词法/INI 解析、命名空间扁平化、Wrapper/AGL 展开、提取 Draw/Resource/HLSL IR
            │
            ├──────────────────────────────┬──────────────────────────────┐
            ▼                              ▼                              ▼
  [Stage 2a] Dx11ProfileMatcher.cs   [Stage 2b] HlslDx12Shim.cs    [Stage 2c] Dx11AssetUpgrader.cs
             (820 行)                           (598 行)                      (476 行)
             DX11↔DX12 指纹匹配                 DX11 2D/HSL CS 垫片           IB/VB/Blend 资产升级
             角色线索判定与拦截                 RWTexture2D 持久化            Merge CS 生成
            │                              │                              │
            └──────────────────────────────┴──────────────────────────────┘
                                           │
                                           ▼
  [Stage 3] V3ScheduleEmitter.cs (1,969 行)
            生成 v3 `port_v2.ini`（单次 PreSkin、材质槽绑定、热键菜单）+ v3 诊断校验 + 打包 DX12 ZIP
```

---

## 2. 症状 → 精准排查文件速查表

遇到具体 Mod 转换报错、不生效或显示异常时，直接按现象定位文件：

| 现象 / 症状 | 根因模式 | 优先排查文件与位置 |
|---|---|---|
| **Cosplay Mod 归错角色**（例如「薇薇安穿林德薇恩皮肤」命中到林德薇恩） | 外层压缩包标题干扰角色线索，或 0-hash 语义回退强行命中 | `Dx11ProfileMatcher.cs`（`DetectCharacterHints` 内部 INI 优先；禁止对已有已验证 DX11 哈希的部位做 0-hash fallback；非纯贴图 Mod 要求 `>= 1` 命中 3D 网格） |
| **层级命名空间 `Author\Sub` 引用丢失 / 报未定义段落** | 命名空间扁平化正则未覆盖反斜杠 `\` 或跨命名空间限定名 | `Dx11ModFrontend.cs`（`FlattenModNamespaces` 与 `Resource\|CommandList\|CustomShader` 引用重写） |
| **AGL / DMM 槽位包装段或 `drawindexed = auto` 导致原模型未隐藏 / 报错** | 包装段调用了外部 Helper 或无条件 `handling = skip` 被误归类为纯 skip | `Dx11ModFrontend.cs`（保留 `ibWrapperHasUnconditionalSkipHashes` 无条件记录，仅把 `drawindexed = auto` 存根排除出 `skipOnlyOverrides`） |
| **Mod 导入成功但游戏里完全不生效（尤其纯贴图或 `Resource\ZZMI\<Slot>`）** | 外部 `Resource\ZZMI\Diffuse` 等内置槽位未映射，或纯贴图区间重绘未绑定 `ps-tN` | `Dx11ModFrontend.cs` + `V3ScheduleEmitter.cs`；运行时侧对应 `d3d12.dll` 的 `DX12ModPrepareIndependentIndexedDraw` |
| **菜单换色（服装/头发/雨伞/内衣 HSL 调色）不生效或脸部发黑/异常** | 2D Compute Shader 烘焙输出未持久化 `RWTexture2D`，或面部主通道/阴影通道未用 `filter_index` 隔离 | `HlslDx12Shim.cs` + `V3ScheduleEmitter.cs`；确保 Runtime 为 v1.4.0+（含 `EnsurePersistentRwTexture` 与默认 Compute Sampler 回退） |
| **纯 `RabbitFX` / `KatMatcapFX` 发光/材质包被拦截或无效果** | DX11 `ShaderRegex` 注入 DXBC，DX12 暂未内置对应 DXIL 插件 | `Dx11ProfileMatcher.cs`（`isPureRabbitFx` 拦截逻辑）；带模型的 Mod 仅跳过 FX 段落，模型主体正常转换 |
| **自动转换 0 警告时 UI 报 `NullReferenceException`** | `AutoConvertResult.Warnings` 为 `null` 未判空 | `Dx11AutoConverterService.cs`（保证返回非空集合）+ `StagingQueueViewModel.cs` / `InstalledModsViewModel.cs` |
| **打开「下载与转换库」界面卡顿** | 每次切页重复对整个 `PendingMods` 目录做全量解压预检 | `StagingQueueViewModel.cs`（已改为读取 `%LocalAppData%\DX12ModManager\preflight-cache.json`，仅在手动点刷新或文件变更时重算） |

---

## 3. 回归验证标准

修改转换器任何阶段后，按以下顺序验证：

1. **阶段单测 + 全量单测**：
   ```powershell
   dotnet test tests/ProjectBunny.Core.Tests/ProjectBunny.Core.Tests.csproj -c Release
   ```
   重点关注 `Dx11ConverterPipelineStageTests.cs` 及全部 112 项测试。
2. **Golden Snapshot 字节级等价性**：
   对重构类改动（不改变输出语义时），用 4 套覆盖复杂场景的典型 Mod（多变体菜单、2D HSL 换色、多子部位拼接、纯贴图覆写）比对全部生成文件（基线 311/311 文件 SHA256 一致）。
3. **v3 诊断自检**：
   `V3ScheduleEmitter` 输出的 `port_v2.ini` 会自动经过内置 v3 诊断校验（检查未定义段落引用、重复 `global` 变量、路径反斜杠规范等），报错即阻断坏包导入。
