# Project Bunny DX12 Mod Manager 文档导航

本目录收录随仓库版本管理的所有**用户文档、架构设计、排障知识库、历史复盘交接、性能分析与基线语料数据**。

> [!NOTE]
> `mod-porting/`、`performance/`、`infra/` 中的部分历史交接与实机复盘记录保留了当时的本机实验路径（如 `D:\ProjectBunny-Test\PendingMods`、`elev_build.ps1` 等），仅用于还原取证背景；仓库内的跨文档引用均已改为相对路径，克隆到任意路径均可正常阅读。

---

## 一、面向玩家（使用说明）

- [使用说明文档（简体中文）](USER_GUIDE.md)
- [User Guide (English)](USER_GUIDE.en.md)
- `screenshots/` — `README.md` 引用的界面与实机效果图

---

## 二、核心架构与转换器开发（根目录主文档）

- [CONVERTER_PIPELINE.md](CONVERTER_PIPELINE.md) — 转换器管线总览与排障速查
- [CONVERTER_V3_VS_V4.md](CONVERTER_V3_VS_V4.md) — V3 与 V4 技术路线对比
- [CONVERTER_V4_ARCHITECTURE.md](CONVERTER_V4_ARCHITECTURE.md) — Converter V4 图编译器主架构设计（原工作区影子摘要已合并去重）
- [CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md](CONVERTER_V4_PURE_IR_ARCHITECTURE_PLAN.md) — 纯 IR 架构规划
- [CONVERTER_V4_PURE_IR_RETROSPECTIVE.md](CONVERTER_V4_PURE_IR_RETROSPECTIVE.md) — 纯 IR 重构中期复盘
- [CONVERTER_V4_2_5_OVERHAUL_SUMMARY.md](CONVERTER_V4_2_5_OVERHAUL_SUMMARY.md) — v2.4.0 → v2.5.0 重构与百套 Mod 验收总结
- [CONVERTER_V4_MULTI_PART_SKELETON_ASSEMBLY_PLAN.md](CONVERTER_V4_MULTI_PART_SKELETON_ASSEMBLY_PLAN.md) — 多部件骨架组装方案
- [CONVERTER_V4_POSTSKIN_AND_SAVERESTORE_PLAN.md](CONVERTER_V4_POSTSKIN_AND_SAVERESTORE_PLAN.md) — PostSkin 与 Save/Restore 方案
- [CONVERTER_V4_PROGRESS.md](CONVERTER_V4_PROGRESS.md) — V4 实施进展记录
- [CONVERTER_V4_RETROSPECTIVE.md](CONVERTER_V4_RETROSPECTIVE.md) — V4 阶段复盘
- [MOD_FIX_KNOWLEDGE_BASE.md](MOD_FIX_KNOWLEDGE_BASE.md) — **实机排障与通用修复知识库（KB-001 ~ KB-097）**
- [GLOBAL_SHADER_VERSION_MIGRATION_PLAN.md](GLOBAL_SHADER_VERSION_MIGRATION_PLAN.md) — 大版本全局 Shader 哈希收敛与已装 Mod 无感自动迁移方案
- [DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md](DX12_SHEER_STOCKINGS_DEBUG_RETROSPECTIVE.md) — 大世界透纱黑丝排查复盘
- [DX12_REMAINING_GAPS_AND_XXMI_FORK_ANALYSIS.md](DX12_REMAINING_GAPS_AND_XXMI_FORK_ANALYSIS.md) — DX12 剩余缺口与 XXMI Fork 对比分析
- [FINGERPRINT_ARCHITECTURE_AND_FINGERPRINT_FREE_FEASIBILITY.md](FINGERPRINT_ARCHITECTURE_AND_FINGERPRINT_FREE_FEASIBILITY.md) — 角色指纹架构与免指纹可行性分析
- [RABBITFX_PIPELINE_PLAN.md](RABBITFX_PIPELINE_PLAN.md) — RabbitFX 管线规划
- [ZZMI_PARITY_ROADMAP.md](ZZMI_PARITY_ROADMAP.md) — ZZMI 功能对齐路线图

---

## 三、Mod 移植复盘、交接与语料基线（`mod-porting/`）

- [交接文档-DX11转DX12移植.md](mod-porting/交接文档-DX11转DX12移植.md)
- [交接报告-DX12移植-挽昼与蕾米埃尔.md](mod-porting/交接报告-DX12移植-挽昼与蕾米埃尔.md)
- [进度报告-DX12原生2.0与V4图编译器实施进展-20261221.md](mod-porting/进度报告-DX12原生2.0与V4图编译器实施进展-20261221.md)
- [复盘-ConverterV4图编译器实机联调与通用改动总结-20261221.md](mod-porting/复盘-ConverterV4图编译器实机联调与通用改动总结-20261221.md)
- [复盘-ConverterV4实机联调-mod8全量排查与核心修复-20261225.md](mod-porting/复盘-ConverterV4实机联调-mod8全量排查与核心修复-20261225.md)
- [修复计划-a2a95c五包转换失败专项攻坚-20261227.md](mod-porting/修复计划-a2a95c五包转换失败专项攻坚-20261227.md)
- [复盘-艾尔妲a2a95c旗帜DXIL中段嫁接与头发条件几何全链路修复-20261230.md](mod-porting/复盘-艾尔妲a2a95c旗帜DXIL中段嫁接与头发条件几何全链路修复-20261230.md)
- [修复计划-20261230批次门户Bug专项攻坚.md](mod-porting/修复计划-20261230批次门户Bug专项攻坚.md)
- [复盘-20261230批次门户Bug修复与多目标合一架构落地.md](mod-porting/复盘-20261230批次门户Bug修复与多目标合一架构落地.md)
- [复盘-Eldreda-NightVine-v4.2-DX12移植与转换器踩坑经验-20261220.md](mod-porting/复盘-Eldreda-NightVine-v4.2-DX12移植与转换器踩坑经验-20261220.md)
- [移植计划-Eldreda-NightVine-v4.2-DX12-档位1-20261220.md](mod-porting/移植计划-Eldreda-NightVine-v4.2-DX12-档位1-20261220.md)
- [复盘-DX12通用反虚化与隐藏UID适配经验-20261222.md](mod-porting/复盘-DX12通用反虚化与隐藏UID适配经验-20261222.md)
- [复盘与规划-DX12静态UI贴图Mod运行时打通与V4自动转换设计-20261222.md](mod-porting/复盘与规划-DX12静态UI贴图Mod运行时打通与V4自动转换设计-20261222.md)
- [排查记录与架构笔记-DX12动态UI贴图运行时链路与取证日志方案-20261222.md](mod-porting/排查记录与架构笔记-DX12动态UI贴图运行时链路与取证日志方案-20261222.md)
- `benchmarks/` — 语料审计基线 JSON：
  - [corpus-audit-v4-baseline-20261220.json](mod-porting/benchmarks/corpus-audit-v4-baseline-20261220.json)
  - [corpus-compare-v3-v4-20261221.json](mod-porting/benchmarks/corpus-compare-v3-v4-20261221.json)

---

## 四、DX12 性能排查与分析（`performance/`）

- [DX12-占卜屋CPU单线程瓶颈根因与优化方案-20261219.md](performance/DX12-占卜屋CPU单线程瓶颈根因与优化方案-20261219.md)
- [交接报告-DX12占卜屋性能优化复盘与下一阶段架构方案-20261219.md](performance/交接报告-DX12占卜屋性能优化复盘与下一阶段架构方案-20261219.md)
- [交接报告-ProjectBunny-DX12性能排查.md](performance/交接报告-ProjectBunny-DX12性能排查.md)
- **DX12 性能优化知识库（`performance/DX12-Perf-KB/`，含 ETW / 管道诊断源码脚本）**：
  - [DX12-Perf-KB/README.md](performance/DX12-Perf-KB/README.md) — 总索引与诊断工具说明
  - [01-百万槽位堆与descriptor_mirror根因复盘.md](performance/DX12-Perf-KB/01-百万槽位堆与descriptor_mirror根因复盘.md)
  - [02-Wave5-四大热点深度调研与改动清单-20261219.md](performance/DX12-Perf-KB/02-Wave5-四大热点深度调研与改动清单-20261219.md)
  - [03-后续优化候选与防踩坑清单.md](performance/DX12-Perf-KB/03-后续优化候选与防踩坑清单.md)
  - [04-Wave6-Wave8-ETW驱动性能优化全景复盘-20261219.md](performance/DX12-Perf-KB/04-Wave6-Wave8-ETW驱动性能优化全景复盘-20261219.md)
  - [05-Wave9-ETW深度复盘与Wave10底座攻坚方案-20261219.md](performance/DX12-Perf-KB/05-Wave9-ETW深度复盘与Wave10底座攻坚方案-20261219.md)
  - [06-Wave10-ETW复盘与Wave11-Lock消融方案-20261220.md](performance/DX12-Perf-KB/06-Wave10-ETW复盘与Wave11-Lock消融方案-20261220.md)
  - [07-Wave11-Lock消融与显存自动回收复盘-20261220.md](performance/DX12-Perf-KB/07-Wave11-Lock消融与显存自动回收复盘-20261220.md)
  - [08-Wave12热路径与PreSkin-VB0防串模复盘-20261220.md](performance/DX12-Perf-KB/08-Wave12热路径与PreSkin-VB0防串模复盘-20261220.md)
  - [09-战斗切人卡顿与V4重型Mod独立缓存攻坚复盘-20261227.md](performance/DX12-Perf-KB/09-战斗切人卡顿与V4重型Mod独立缓存攻坚复盘-20261227.md)
  - [10-PR1-9负优化审查与战斗双分辨率RT乒乓根治复盘-20261229.md](performance/DX12-Perf-KB/10-PR1-9负优化审查与战斗双分辨率RT乒乓根治复盘-20261229.md)
  - [11-附加DLL隔离注入与跨显卡DLSS5共存全链路复盘-20261230.md](performance/DX12-Perf-KB/11-附加DLL隔离注入与跨显卡DLSS5共存全链路复盘-20261230.md)
  - `scripts/` — `audit_active_mods.py`、`build_audit_deploy.ps1`、`capture_etw.ps1`、`pb_pipe_diag.py` 与 `scripts/etw/*.cpp`（不含本地编译产物 `etl_prof.exe` 与 `__pycache__`）

---

## 五、分发更新与上游跟踪（`infra/`）

- [CNB_分发更新迁移交接文档.md](infra/CNB_分发更新迁移交接文档.md)
- [交接报告-ProjectBunny上游更新检查.md](infra/交接报告-ProjectBunny上游更新检查.md)

## 六、构建与测试

- [BUILD.md](BUILD.md) — 从源码构建、运行测试与发布打包
- [BUILD.en.md](BUILD.en.md) — Build / test / publish from source (English)