# DX11 → DX12 自动转换器架构与排障速查 (`CONVERTER_PIPELINE.md`)

本文档记录当前默认引擎 **Converter V4 图编译器（`Services/ConverterV4/`）**（含 3D 角色皮肤与 Tier-1/Tier-2 2D UI 贴图包自动转换）以及保留的 v3 四阶段回退管线（`Services/Converter/`）架构与高频故障定位表。

---

## 1. 默认引擎：Converter V4 图编译器（`Services/ConverterV4/`）

入口调度器：[Dx11AutoConverterService.cs](../src/ProjectBunny.Core/Services/Dx11AutoConverterService.cs)（默认 `ConverterEngineVersion.V4`）──▶ [V4ConverterService.cs](../src/ProjectBunny.Core/Services/ConverterV4/V4ConverterService.cs)

```text
  原始 ZIP / RAR / 7z / 目录
            │
            ▼
  [VFS] ModSourceVfs.cs
        统一只读虚拟文件系统（屏蔽压缩包与文件夹差异）
            │
            ▼
  [AST] Ast/IniParser.cs + IniExprParser.cs + NamespaceResolver.cs
        保留行号/相位（Normal/Pre/Post）的结构化 AST 解析与跨文件命名空间限定消解
            │
            ├──▶ 若 LooksLikeUiOr2dTexturePack == true（无 3D 几何流、以 2D 贴图覆盖为主）：
            │    ▼
            │    V4UiTexturePackageConverter.cs
            │    • Tier-1 纯静态全局 UI 包：剥离 `this = ref` 为 `this = Resource...`，零 ShaderRegex 静态 SRV 回填
            │    • Tier-2 动态条件 UI 主题包：重映射 DX11 3D 角色 IB 被动在场探针（`$menu = 1`）+ 注入 `[ShaderRegex_PbUiSpritePs]`
            │      （匹配 `ps_6_0..ps_6_7` 输入签名含 `; COLOR ` 的 2D UI PS，检查 `ps-t0/1/2`）+ 剥离 `help.ini` / `$ZzmiVersion`
            │    • 输出 `"category": "Utility"` 的 DX12 v4 安装包（置顶「功能工具（全局）」，免角色互斥冲突）
            │
            └──▶ 常规 / 进阶 3D 角色皮肤 Mod：
                 ▼
  [Reflection & Contracts]
        Reflection/ (D3dCompilerInterop, DxcCompilerInterop, HlslReflectionModel, HlslSemanticClassifier)
        Contracts/  (ZzzShaderContractCatalog, ShaderRegexIntentMatcher)
                 │
                 ▼
  [Graph Passes] Graph/ModExecutionGraph.cs
        • PreSkinChainBuilder.cs      ── 单次 PreSkin（1-Bone/4-Bone）、多流拼接 Concat、`ShapeKeys`/`LiveMorph` 变形链
        • OffscreenBakeBuilder.cs     ── 离屏 2D/HSL 换色 CS 垫片、持久化 `RWTexture2D` 与 2D 交互菜单编译
        • TemporalLatchPass.cs        ── 跨帧状态变量锁存与 `[Present]` 时序整理
        • UnsupportedEffectPruner.cs  ── 无损剪枝外部缺失通知（`ShaderFixes\help.ini`）与不支持的纯注入残留
                 │
                 ▼
  [Codegen & Gate] Emit/V4IniCodeGenerator.cs + V4DiagnosticReport.cs + PortIniValidator.cs
        生成挂载 `DX12ModManager\core\pb_core.ini` 的 `port_v2.ini`（含 `SetTextures`、`TTLib` 丝袜透明、`RabbitFX` 发光/镂空）
        + 零错误静态诊断自检 + 打包 DX12 ZIP
```

### 保留回退管线：v3 四阶段管线（`Services/Converter/`，`--converter v3`）

`ModSourceVfs.cs` ──▶ `Dx11ModFrontend.cs` / `Dx11ConverterIr.cs` ──▶ `Dx11ProfileMatcher.cs` + `HlslDx12Shim.cs` + `Dx11AssetUpgrader.cs` ──▶ `V3ScheduleEmitter.cs`。

---

## 2. 症状 → 精准排查文件速查表

| 现象 / 症状 | 根因模式 | 优先排查文件与位置 |
|---|---|---|
| **UI 贴图包 / 反虚化 / 角色 `ShaderRegex` 突然不生效** | `<游戏目录>\ShaderFixes\` 残留了按 `F9` 导出的原版 `<hash>-<stage>.bin + .asm.txt`（`explicitStages != 0` 屏蔽 `ShaderRegex`），或混合管线静态空模板冻结 | `Dx12ModService.cs`（`QuarantineF9ShaderDumpResidue` 已在热重载/启停/关抓帧时自动归档）；运行时侧 `DX12CommandListExecutor.h::FindTargetTextureOverride` & `DX12ShaderOverrideRuntime.cpp` |
| **动态 UI 主题包在穿上同角色 3D 皮肤 Mod 后不切换** | 3D 皮肤走 `match_type = indexed_draw` 独立快路径及缓存命中时漏跑同 IB 上的被动 `$menu = 1` 探针，或原包 DX11 IB 哈希过时 | `V4UiTexturePackageConverter.cs`（角色 IB 探针重映射）+ 运行时 `DX12ShaderOverrideRuntime.cpp::DX12ModPrepareIndependentIndexedDraw`（`entry.writtenGlobals` 重放） |
| **Cosplay Mod 归错角色**（如「薇薇安穿林德薇恩皮肤」命中到林德薇恩） | 外层压缩包标题干扰角色线索，或 0-hash 语义回退强行命中 | `Dx11ProfileMatcher.cs`（`DetectCharacterHints` 内部 INI 优先；非纯贴图 Mod 要求 `>= 1` 命中 3D 网格） |
| **大世界角色躯干/双腿半透明且伴随 DLSS/TAA 运动虚影** | 原包 3D caller-PSO `[CustomShader*]` 写了裸 `blend = ADD SRC_ALPHA INV_SRC_ALPHA`，广播污染了 Motion Vector MRT | `V4IniCodeGenerator.cs` / `V3ScheduleEmitter.cs`（`SanitizeCallerBlendCustomShader` 自动剥离 3D caller-PSO 裸 `SRC_ALPHA`） |
| **多套外观切换 Mod 首段贴图错乱** | `run = CommandList\PB\SetTextures` 错缩进到条件子分段内，首段 `drawindexed` 使用了上一帧槽位 | `V4IniCodeGenerator.cs` / `V3ScheduleEmitter.cs`（顶层 `drawindexed` 前强制先刷 `SetTextures`） |
| **菜单换色（HSL 调色）不生效或脸部阴影异常** | 2D CS 烘焙输出未持久化 `RWTexture2D`，或面部主通道（`ps == 3`）/轮廓阴影通道（`ps == 4`）未按 `filter_index` 隔离 | `OffscreenBakeBuilder.cs` / `HlslDx12Shim.cs` + `pb_core.ini` 面部 `filter_index` |
| **无 3D 模型的纯独立 `KatMatcapFX` / 纯 `RabbitFX` 脚本包被拦截** | 纯脚本包依赖 DX11 `ShaderRegex` 改写原生 DXBC（注：**带 3D 模型的 `RabbitFX` 发光/镂空已由 V4 + `pb_core.ini` 原生支持**） | `UnsupportedEffectPruner.cs` / `Dx11ProfileMatcher.cs` |

---

## 3. 回归验证标准

修改转换器任何模块后，按以下顺序验证：

1. **全量单元测试（必跑）**：
   ```powershell
   dotnet test tests/ProjectBunny.Core.Tests/ProjectBunny.Core.Tests.csproj -c Release
   ```
   确保 **290+ 项测试全部通过（0 warnings, 0 errors）**，重点覆盖 `ConverterV4FoundationTests.cs`、`ConverterV4GraphCompilerTests.cs`、`V4UiTexturePackageConverterTests.cs`、`UtilityModCategoryTests.cs` 与 `Dx12ModServiceTests.cs`。
2. **静态诊断门禁自检**：
   所有 V4 / v3 输出的 `port_v2.ini` 均自动通过 `V4DiagnosticReport` / `PortIniValidator` 零错误校验（未定义段落引用、重复 `global`、反斜杠路径规范、禁止 PreSkin `handling = skip`、禁止 `a354e7dd` 全局四方片无界 skip）。
