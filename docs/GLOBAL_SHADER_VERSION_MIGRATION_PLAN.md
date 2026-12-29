# Project Bunny 大版本全局 Shader 哈希收敛与已装 Mod 一键复活计划

> 文档路径：`docs/GLOBAL_SHADER_VERSION_MIGRATION_PLAN.md`  
> 创建日期：2026-12-29  
> 适用仓库：`D:\ProjectBunny-Test\ModManager`（`lsCoding666/ProjectBunny-ModManager`，MIT）  
> 核心目标：**零修改 `d3d12.dll`、零误匹配风险、零热路径开销**，彻底打通《绝区零》大版本更新后“维护者抓一次新哈希 → 仓库与玩家本地所有新旧已装 Mod 一键批量复活”的最后一公里。

---

## 1. 问题根因与设计定调

### 1.1 为什么不走重型运行时着色器语义指纹？
《绝区零》大版本更新时，角色指纹的变化高度规律：
- **模型/缓冲几何哈希**（`dx12IbHash`、`t0PositionHash`、`t1BlendHash`、`ranges`）：只要官方不重做老角色模型，跨多个版本保持不变；
- **最常变但数量极少的是全角色共用的全局 Shader 哈希**：
  - 3 个蒙皮 Compute Shader（4-bone `0e413398e86f7c2d`、2-bone `0ddfde86216bfbee`、1-bone `943a90d03368f560`）；
  - ~10 余个角色渲染 Pixel Shader（`CharMainColor = 1`、`CharOutline = 2`、`FaceMainColor = 3`、`FaceOutline = 4`）。

有了 `Ctrl+Alt+F9` 免重启极速探针，维护者在大版本更新后抓 1–2 个角色拿到这批新全局哈希只需几分钟；强行在 `d3d12.dll` 里造重型跨格式语义指纹引擎反而会引入静默误匹配、冷启动/内存回退以及与上游 `StarBobis/ProjectBunny` 分叉的风险。

### 1.2 真正卡脖子的“最后一公里”在哪？
核查当前源码后确认，虽然全局 CS / PS 哈希数量极少，但目前**在转换期被硬编码复制到了每一个已装 Mod 的 `port_v2.ini` 里**：
1. **PS 哈希分散在每个 Mod 中**：
   - [V4DrawEmitter.cs](../src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs#L136-L190) 与 [V3ScheduleEmitter.cs](../src/ProjectBunny.Core/Services/Converter/V3ScheduleEmitter.cs#L411-L450) 把 `ZzzShaderContractCatalog`（主色 `1`、描边 `2`、大世界面部 `3`）及 `skin.ShaderFilters` 直接写进每个 Mod 的 `port_v2.ini`。
2. **`cs_hash` 写死在每个 Mod 与 762 个部位配置中**：
   - [V4PreSkinEmitter.cs](../src/ProjectBunny.Core/Services/ConverterV4/Emit/V4PreSkinEmitter.cs#L285-L287) 将 `part.PreSkin.CsHash` 直接输出为 `cs_hash = 0e413398e86f7c2d`；
   - `d3d12.dll` 侧的 `IsComputePreSkinTextureOverride` 依赖 `cs_hash` 做 O(1) Dispatch 过滤（保证战斗帧率与零热路径开销，**必须保留该机制**）。

**后果**：一旦大版本重编译蒙皮 CS 或角色 PS，即使维护者 5 分钟把仓库 `profiles/*.json` 全部更新完，**玩家硬盘里已经转换安装好的几十上百个老 Mod 依然写着旧哈希，不逐个重转就会大面积失效**。

### 1.3 设计原则
- **纯 `ModManager` 侧闭环，0 行 `d3d12.dll` 改动**：保持 100% 确定性精确哈希、0 误匹配风险、0 性能/RAM 回退、0 上游同步分叉。
- **SSOT（单一数据源）+ 可远端同步**：全局 CS/PS 哈希统一收敛进 `profiles/shader-catalog.json`，随现有远端指纹同步通道下发——大版本更新当天，玩家无需等管理器发新 exe，点一次“同步指纹库”即可复活所有老 Mod。
- **向下兼容所有旧版已装 Mod**：不破坏旧 `port_v2.ini`，迁移过程精准、幂等、可审计。

---

## 2. 核心架构方案（三大支柱）

```mermaid
flowchart TD
    Probe["大版本更新后 1-2 次 Ctrl+Alt+F9 极速探针"]
    CLI["维护者命令: pbmm profile sync-global-shaders"]
    Catalog["SSOT: profiles/shader-catalog.json\n(当前 CS/PS 哈希 + 历史 legacyHashes 映射)"]
    Remote["GitHub / CNB 远端指纹同步"]
    Sync["玩家侧: 同步指纹库 / 启动管理器"]
    CoreIni["问题 1 闭环: EnsureSharedCoreFiles\n自动刷新 pb_core.ini 全局 PS 过滤表 (ps == 1..4)"]
    Migrate["问题 2 闭环: MigrateInstalledModsGlobalCsHashes\n精准替换已装 Mod 中旧蒙皮 cs_hash -> 新 cs_hash"]
    HotReload["F10 热重载: 所有新旧已装角色 Mod 零重转直接复活"]

    Probe --> CLI --> Catalog --> Remote --> Sync
    Sync --> CoreIni --> HotReload
    Sync --> Migrate --> HotReload
```

---

## 3. 详细改造设计

### 模块一：全局着色器目录 `profiles/shader-catalog.json`（SSOT）

新建随 `profiles/` 分发、并接入现有 `CharacterProfileService` 远端同步链路的全局配置文件 `profiles/shader-catalog.json`（内嵌默认兜底副本于 `ZzzShaderContractCatalog.cs`，确保离线/旧目录零崩溃）：

```json
{
  "schemaVersion": 1,
  "gameVersion": "3.4.0",
  "updatedAt": "2026-12-29T00:00:00Z",
  "skinningComputeShaders": {
    "4bone": {
      "current": "0e413398e86f7c2d",
      "legacy": []
    },
    "2bone": {
      "current": "0ddfde86216bfbee",
      "legacy": []
    },
    "1bone": {
      "current": "943a90d03368f560",
      "legacy": []
    }
  },
  "pixelShaderFilters": {
    "charMainColor": {
      "filterIndex": 1,
      "hashes": [
        "36b2c3c37e57ca47",
        "bfff786484e2c872",
        "32b7f5e35fa1f857",
        "1c472eb14974c127",
        "76cdc9a0f188b4e0"
      ]
    },
    "charOutline": {
      "filterIndex": 2,
      "hashes": [
        "6ca74992200d35ca",
        "1535d3f1a8b3e11f",
        "fbbfc85f9f7cf461"
      ]
    },
    "faceMainColor": {
      "filterIndex": 3,
      "hashes": [
        "075576ea576f3608",
        "2be89314d8642787",
        "6edb4566066ba8fb",
        "b3485ad316a37da4",
        "3725225f05757e50"
      ]
    },
    "faceOutline": {
      "filterIndex": 4,
      "hashes": [
        "cad3db915e063bfa"
      ]
    }
  }
}
```

**关键设计点**：
- **优先级链与现有一致**：本地用户覆盖（`%LocalAppData%\DX12ModManager\profiles-local\shader-catalog.json`）> 远端同步缓存（`profiles-remote\shader-catalog.json`）> 安装包内置（`profiles\shader-catalog.json`）> 代码常量兜底。
- **历史映射表（`legacy` → `current`）**：每次大版本蒙皮 CS 哈希变化，只需将上一版 `current` 推入对应类别的 `legacy` 数组并写入新 `current`——**无论玩家跳过 1 个版本还是 5 个版本，旧哈希都能一步精准映射到最新版本**。
- **自动校验无冲突**：加载 `shader-catalog.json` 时校验同一个 PS 哈希绝不允许出现在两个不同 `filterIndex` 组中；校验同一个 CS 哈希绝不允许同时出现在不同 bone 类别的 `current`/`legacy` 中。

---

### 模块二：解决核心问题 1 —— 将全局 `ShaderOverride_PS_*` 收敛进 `pb_core.ini`

#### 2.1 `Dx12ModService.EnsureSharedCoreFiles` 自动输出全局 PS 过滤表
在 [Dx12ModService.cs](../src/ProjectBunny.Core/Services/Dx12ModService.cs) 生成 `DX12ModManager\core\pb_core.ini` 时（位于 `[ShaderRegex_ArmDrawChain]` 之后、`[CommandListSetTextures]` 之前），从 `GlobalShaderCatalogService` 读取 `pixelShaderFilters`（以及从已加载的 `profiles/*.json` 中收集去重、且与全局组无 `filterIndex` 冲突的 `filter_index ∈ {1,2,3,4}` 角色 PS 哈希），统一发射：

```ini
; === Auto-managed Global ZZZ Character PS Filters (SSOT via shader-catalog.json) ===
[ShaderOverride_PB_PS_1_36b2c3]
hash = 36b2c3c37e57ca47
allow_duplicate_hash = true
filter_index = 1
...
[ShaderOverride_PB_PS_2_6ca749]
hash = 6ca74992200d35ca
allow_duplicate_hash = true
filter_index = 2
...
[ShaderOverride_PB_PS_3_2be893]
hash = 2be89314d8642787
allow_duplicate_hash = true
filter_index = 3
...
[ShaderOverride_PB_PS_4_cad3db]
hash = cad3db915e063bfa
allow_duplicate_hash = true
filter_index = 4
```

**对老 Mod 的兼容性分析**：
- 旧版已装 Mod 的 `port_v2.ini` 里原本带有旧版本的 `[ShaderOverride_PS_*]`（均带 `allow_duplicate_hash = true`）：
  - **同版本时**：`pb_core.ini` 与老 Mod 的 `filter_index` 完全一致，重复声明无冲突、无性能损失；
  - **大版本 PS 哈希变动后**：老 Mod 里的旧哈希不再命中游戏新 Shader（成为无害死代码），而 `pb_core.ini` 里刷新的**新哈希**会正确给新 Shader 打上 `ps == 1/2/3/4`，老 Mod 里的 `if ps == 2`、`if ps == 3`、`if ps != 2`、`CommandList\PB\SetTextures` **零改动立即恢复正常**！

#### 2.2 精简新转换 Mod 的 `V4DrawEmitter` / `V3ScheduleEmitter` 输出
- 当 `options.UseSharedCoreFallbackResources == true`（常规管理器内安装模式）：
  - [V4DrawEmitter.cs](../src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs#L136-L190) 不再向每个 Mod 重复输出已被 `pb_core.ini` 收录的 `filter_index ∈ {1,2,3,4}` `[ShaderOverride_PS_*]` 段；
  - 仅保留该角色独有的特殊通道（如 `PureTextureFilterIndex >= 5` 或存在冲突的特例哈希）。
- 当 `options.UseSharedCoreFallbackResources == false`（独立分享包导出模式）：
  - 依然从 `GlobalShaderCatalogService` 输出完整 `[ShaderOverride_PS_*]` 段，保证脱离 `pb_core.ini` 也能独立运行。

---

### 模块三：解决核心问题 2 —— `cs_hash` 一键批量迁移与转换期自动归一

#### 3.1 转换期自动归一（`V4PreSkinEmitter` / `V3ScheduleEmitter`）
- 在输出 `cs_hash = ...` 前，通过 `GlobalShaderCatalogService.ResolveLatestSkinningCsHash(part.PreSkin.CsHash, part.PreSkin.BlendStride)` 解析：
  - 若 `part.PreSkin.CsHash` 命中 `legacy` 列表，自动归一为同类别（4-bone / 2-bone / 1-bone）的最新 `current` 哈希；
  - 这样哪怕某些老角色 `profiles/*.json` 的 `preSkin.csHash` 字段尚未批量刷写，新转换出的 Mod 也自动携带最新版本蒙皮 CS 哈希。

#### 3.2 已装 Mod 精准一键迁移器（`Dx12ModService.MigrateInstalledModsGlobalCsHashes`）
参照现有 [Dx12ModService.cs](../src/ProjectBunny.Core/Services/Dx12ModService.cs#L227) 中 `SanitizeInstalledModsSharedQuadSkips` 的成熟模式，新增精准迁移方法：

1. **触发时机**：
   - 在 `SyncRemoteProfiles`（远端指纹库同步完成）检测到 `shader-catalog.json` 更新后自动提示/执行；
   - 在 `EnsureSharedCoreFiles` / 管理器“修复/同步全局着色器哈希”按钮 / CLI 命令 `pbmm.exe migrate-shaders` 中显式触发。
2. **精确匹配与替换规则（绝不误伤自定义 CS）**：
   - 仅扫描 `DX12ModManager\mods\` 下处于活跃目录的 `.ini` 文件（自动跳过 `disabled` / `.bak` / 备份目录）；
   - 按行精准匹配 `^(?<prefix>[ \t]*cs_hash[ \t]*=[ \t]*)(?<hash>[0-9a-fA-F]{8,16})(?<suffix>[ \t]*(?:;.*)?)$`；
   - **白名单门控**：仅当 `<hash>` **精确存在于 `shader-catalog.json` 的某个 `legacy` 数组中**，才替换为该类别对应的 `current` 哈希（例如旧 4-bone CS 只替换成新 4-bone CS，旧 1-bone CS 只替换成新 1-bone CS）；
   - 任何非历史蒙皮 CS（如自定义形态键 CS、物理裙摆 CS、未知实验 CS）**原样不动**；
   - 保持原文件换行符与 UTF-8 无 BOM 编码，无改动不触碰文件时间戳（严格幂等），迁移前记录变更摘要日志（修改了哪些 Mod、哪个文件、替换计数）。
3. **协同处理**：
   - 同时调用 `EnsureSharedCoreFiles(gameDirectory)` 刷新 `pb_core.ini`；
   - 若游戏正在运行且管道可达，可直接触发 `pbmm reload`（F10 热重载），玩家无需重启游戏即可看到老 Mod 恢复正常。

#### 3.3 维护者侧 1 分钟大版本刷库 CLI（`pbmm.exe profile sync-global-shaders`）
大版本更新当天，你只需进游戏按 1–2 次 `Ctrl+Alt+F9`（比如 1 个普通 4-bone 角色 + 1 个含面部/1-bone 角色），然后运行一条命令：

```powershell
# 1. 先干跑预检，查看新旧 CS/PS 哈希对照表
pbmm.exe profile sync-global-shaders --probe "<probe1.json>" --probe "<probe2.json>"

# 2. 确认无误后一键落盘：更新 shader-catalog.json（旧哈希自动归档进 legacy）
#    + 可选同步更新 profiles/*.json 的 preSkin.csHash 与 gameVersion + 重建 index.json
pbmm.exe profile sync-global-shaders --probe "<probe1.json>" --probe "<probe2.json>" --game-version "3.5.0" --update-profiles --apply
```

**探针自动识别逻辑（零黑盒、高确定性）**：
- **蒙皮 CS 分类**：利用探针里已有的 `preskins[].inferred.{position_slot, blend_slot, palette_slot, blend_stride}`：
  - `blend_stride == 32` → `4bone`；
  - `blend_stride == 16` → `2bone`；
  - `blend_stride == 4` → `1bone`；
  - 仅在探针里确认有关联蒙皮 Draw 的 CS 才纳入候选，且在 `--apply` 前清晰打印 `旧哈希 -> 新哈希` 对比表供人工一眼核对。
- **全局 PS 收集**：汇总探针中角色蒙皮 IB 上观测到的主色/描边/面部 PS 哈希（结合现有 `Known*` + `shader_layouts` 的贴图槽特征提示待确认新增项），确认后写入 `shader-catalog.json`。

---

## 4. 风险检查与防护红线

| 潜在风险 | 防护措施 |
| :--- | :--- |
| **`profiles/*.json` 中不同角色对同一 PS 哈希定义了冲突的 `filter_index`** | 聚合入 `pb_core.ini` 前执行冲突检测（单元测试作为 CI 门禁直接扫描全库 68 个角色 JSON）；任何冲突哈希禁止进入全局表，保持角色内局部发射。 |
| **误改玩家 Mod 里的自定义 Compute Shader `cs_hash`** | 迁移器采用**严格已知历史白名单**（只替换 `legacy` 数组中登记过的原版游戏蒙皮 CS 哈希），不匹配任何正则模糊替换；自定义 CS 100% 不受影响。 |
| **旧版已装 Mod 的 `[ShaderOverride_PS_*]` 与新版 `pb_core.ini` 重复导致冲突** | 全部段带 `allow_duplicate_hash = true` 且相同哈希使用相同 `filter_index`；实机确认 `d3d12.dll` 允许同 `filter_index` 重复声明无副作用。 |
| **远端同步拉取损坏的 `shader-catalog.json` 导致大面积失效** | 反序列化校验 `schemaVersion`、十六进制哈希格式、冲突检测与非空断言；校验失败直接拒绝覆盖并回退内置默认目录。 |
| **新版本 `port_v2.ini` 精简了全局 `ShaderOverride_PS_*` 后，若玩家单独拷贝 Mod 给没装 `pb_core.ini` 的人** | 仅在 `UseSharedCoreFallbackResources == true`（管理器托管安装）时省略；CLI/导出独立包模式自动补全自包含 `ShaderOverride_PS_*`。 |

---

## 5. 预计改动清单与验证步骤

### 改动文件清单（全部在 `ModManager` 仓库，0 Runtime 改动）
1. **数据文件与构建同步**：
   - `profiles/shader-catalog.json`（新建：初始基线 3.4.0 全局 CS/PS 哈希）
   - `profiles/index.json` / `src/ProjectBunny.App/ProjectBunny.App.csproj`（确保构建与发布自动打包 `shader-catalog.json`，远端索引支持同步）
2. **核心服务**：
   - `src/ProjectBunny.Core/Models/GlobalShaderCatalogModels.cs`（新建：强类型模型与校验）
   - `src/ProjectBunny.Core/Services/GlobalShaderCatalogService.cs`（新建：多级加载、冲突校验、`legacy -> current` 映射查询与写入）
   - `src/ProjectBunny.Core/Services/ConverterV4/Contracts/ZzzShaderContractCatalog.cs`（桥接读取 `GlobalShaderCatalogService`，保留常量兜底）
   - `src/ProjectBunny.Core/Services/Dx12ModService.cs`（① `EnsureSharedCoreFiles` 向 `pb_core.ini` 写入全局 `[ShaderOverride_PS_*]`；② 新增 `MigrateInstalledModsGlobalCsHashes` 精准迁移已装 Mod）
   - `src/ProjectBunny.Core/Services/ConverterV4/Emit/V4DrawEmitter.cs` & `V4PreSkinEmitter.cs`（共享核心模式去重全局 PS 段 + 自动归一最新 `cs_hash`）
   - `src/ProjectBunny.Core/Services/Converter/V3ScheduleEmitter.cs`（同步复用归一逻辑）
   - `src/ProjectBunny.Core/Services/CharacterProfileService.cs`（远端同步 `shader-catalog.json` 并在变更时通知迁移）
3. **CLI 与 UI 入口**：
   - `src/ProjectBunny.Cli/Program.cs`（新增 `pbmm migrate-shaders` 与 `pbmm profile sync-global-shaders`）
   - `src/ProjectBunny.App/`（设置页/指纹库页增加「同步并刷新已装 Mod 全局着色器哈希」一键按钮与变更提示）
4. **单元测试**：
   - `tests/ProjectBunny.Core.Tests/GlobalShaderMigrationTests.cs`（覆盖：全库 68 角色 `shaderFilters` 0 冲突门禁、`pb_core.ini` 生成断言、旧 `cs_hash` 跨多代精准替换与幂等性、自定义 CS 零误改、远端损坏 JSON 回退、V4 共享/独立双模式输出断言）

### 验收命令与标准
1. **单测基线**：
   ```powershell
   dotnet test tests/ProjectBunny.Core.Tests/ProjectBunny.Core.Tests.csproj -c Release
   ```
   全量通过（现有 290+ 项 + 新增迁移与冲突门禁单测），0 warnings、0 errors。
2. **模拟大版本演练（本地无损验证）**：
   - 在临时目录复制 3–5 个真实已装 Mod 的 `port_v2.ini`，在 `shader-catalog.json` 中模拟把 `0e413398e86f7c2d` 移入 `legacy` 并替换为测试哈希，运行迁移器验证：
     - 所有 4-bone `cs_hash` 100% 精准更新，1-bone/自定义 CS 0 误改；
     - 二次运行修改文件数为 0（幂等）；
     - `pb_core.ini` 同步刷出最新 PS 过滤段。
3. **实机回归**：
   - 用更新后的 `pb_core.ini` 与新转换 Mod 在绝区零实机执行 `pbmm reload`，验证角色主色、面部、描边与 PreSkin 蒙皮 100% 正常，无 F10 报错、无帧率回退。

---

## 6. 附录：与 DXIL 语义指纹方案的关系

本方案已能用极低成本覆盖绝大多数版本更新场景。此前讨论的“运行时 DXIL `PSV0/OSG1` 轻量语义兜底”仅作为**远期技术储备**：唯有当未来出现“游戏高频热更 PS 哈希，玩家无法等待维护者同步一次 `shader-catalog.json`”的极端情况时，再按需在 `d3d12.dll` 侧增量评估。
