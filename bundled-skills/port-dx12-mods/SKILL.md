---
name: port-dx12-mods
description: 将 Project Bunny 上的 DX11 角色 Mod 移植到 DX12（v3 NativePaletteViews 单次 PreSkin 标准），或排查已有 DX12 Mod 的几何、蒙皮、双配置叠加爆模、include 正斜杠资源读取失败、DXR 光追掉帧、1-bone/4-bone 崩溃、材质槽、热键、冷启动及 F10 问题。适用于需要关联抓帧、重建资源、性能基线验收或制作 DX12 安装 ZIP 的任务。
---

# DX11 到 DX12 角色 Mod 移植（v3 标准）

以目标游戏版本的 DX12 原生抓帧为准，以 **v3-Ceiling（`descriptor_native_palette_views = 1` + 单次 PreSkin）** 为默认移植标准。用原 Mod 的 INI 还原网格分段、材质与按键语义；各阶段产物放在工作目录，游戏目录只跑已选定的实机方案。

## v3 架构硬性准则

1. **默认启用零全局追踪门控**。在 `d3dx.ini` 配置 `[DX12Gates] descriptor_native_palette_views = 1` 与 `[System] reserve_direct_draw_slots = 1`，消除全局逻辑描述符追踪开销。
2. **PreSkin 使用单次自定义蒙皮 CS，禁止 `handling = skip`**。每个独立顶点缓冲只声明 **1 份** `[TextureOverride_PreSkin_*]`（多个 IB 分段共享同一 VB 时严禁重复声明），通过 `cs_palette_srv_slot = 2`、`cs_preskin_palette_resource`、`cs_preskin_output_resource`、`cs_preskin_command_list` 零拷贝读取原生骨骼调色板，调用 `shaders/generic_lbs_skin_dx12.cso`（4-bone，Blend 步长 32 B）或 `shaders/generic_1bone_skin_dx12.cso`（1-bone，Blend 步长 4 B，含骨骼越界钳位）。**严禁**在 `[TextureOverride_PreSkin_*]` 上写 `handling = skip`——DXR 光追的 BLAS 会读取原生 `u0`，跳过原蒙皮会导致未初始化垃圾坐标使 BVH 耗时暴涨（+7 ms GPU）。
3. **瞬态计算输出缓冲必须池化复用**。凡每帧被 CS 全量覆盖的 `compute_scope = command_list` 输出缓冲（`*_SkinnedOut`、动态骨骼输出等），必须同时设置 `compute_full_write = 1`，避免每帧内核态重建资源卡顿。
4. **`NativePaletteViews` 下的材质槽位、通道区分与局部高光回退**。v3 下无需 `deadbeef` 哨兵；关闭全局逻辑视图追踪后 `ps_srv_format(n)` 会返回 `0`，常规绘制直接赋值 `ps-t3/4/5/6`。面部纯贴图覆盖（无几何替换，如妆容）须通过 `[ShaderOverride_*] filter_index` 按 `ps == ...` 区分主通道（`ps-t3`）与轮廓/阴影通道（`ps-t2`），防止污染阴影 LUT；单 Draw 内仅部分分段覆写高光槽（如 `ps-t7` 乳胶反射）时，声明空 `[Resource_OriginalT7]` 并在非乳胶分段执行 `ps-t7 = ref Resource_OriginalT7` 丢弃槽位补丁、回退游戏原生 `t7`。
5. **`d3dx.ini` 的 `[Include]` 必须使用反斜杠 `\`，且同角色严禁双挂 INI**。`d3d12.dll` 的 `PathRemoveFileSpecW` 不识别正斜杠 `/`，写 `/` 会把子目录 Mod 的 `sourceDir` 截断回游戏根目录并报 `failed to read resource`；同一角色若同时挂载旧版 `port.ini` 与 v3 `port_v2.ini`，两套 PreSkin/Draw 互抢会导致主体几何爆面。

## 工作步骤

1. **从待转换队列或本地包盘点原 Mod。** 先通过 `python -B scripts/pbmm_locate.py` 自动定位本机 `pbmm.exe`（依次查找环境变量 `PBMM_EXE`、用户 `PATH`、`%LOCALAPPDATA%\DX12ModManager\runtime.json` 及相对发布目录；若已加入 `PATH` 可直接调用 `pbmm`）。若用户从新版 .NET Mod 管理器的 GameBanana 浏览器下载了待转换 Mod，先调用 `& $pbmm pending list --status pending --json` 读取 `PendingMods` 队列及 `source-meta.json`（含角色、原包路径、GameBanana 来源与队列 ID）；同时用 `& $pbmm status --json` 核对当前游戏目录、v3 门控与运行状态。随后记录客户端版本、角色、目标皮肤、原 ZIP/目录和加载器版本，用 `scripts/port_audit.py report` 联合扫描包内所有 INI（含主配置与 `Makeup.ini` 等子配置），盘点 `drawindexed` 分段、重叠条件分支、纯贴图覆盖段（`texture_overrides`）、贴图、条件变量、跨文件重复 `global` 变量、Blend 步长（4B 1-bone / 32B 4-bone）及自定义 HLSL 依赖。
2. **定位 DX12 绘制和生产者（抓帧门控与 UAC 自动化）。** 先用 `& $pbmm status --json`（或 `& $pbmm capture-mode status --json`）确认当前运行中的游戏是否已就绪抓帧（`liveFrameCaptureReady`）。若尚未开启抓帧模式，**无需先征求同意即可直接调用 `& $pbmm capture-mode on --json`**（自动触发 UAC 提权，写入 `descriptor_native_palette_views = 0` 与 `[Hunting] hunting = 2`）；由于 `[DX12Gates]` 属于**冷启动门控**（`F10` 热重载无法回溯已跳过的描述符视图），随后**须征求用户同意重启游戏**并在画面中显示目标角色。角色就绪后直接运行 `& $pbmm capture --json`（或 `python -B scripts/capture_dx12.py capture`，纯命名管道通信，无需 Project Bunny 源码仓库，自动开启 Hunting 并完成完整 `FrameAnalysis` 抓帧）；**抓帧一旦成功立即自行调用 `& $pbmm capture-mode off --json`**（自动提权恢复 `descriptor_native_palette_views = 1` 并清理临时 `[Hunting]`），同时告知用户已关闭抓帧模式、下次重启游戏恢复满血 v3 性能（当前进程可先热重载预览效果）。随后匹配原生 IB、起始索引、索引数和实例数；纯贴图段可通过抓帧 `deduped/*.dds` 与原 Mod DDS 相似度确认目标 IB 与各 `ps` 通道槽位。用 `VB0 → UAV → Dispatch → SRV` 追溯蒙皮 `cs_hash`、`t0/t1` 哈希与调色板槽位（通常 `t2`）。确认映射后用 `stage`（自动识别 `if` 分支重叠或索引空隙并原位无损转 `r16_uint`，避免 `pack` 偏移漂移；也可传 `--offsets-out` 输出映射清单）和 `generate`（自动按顶点流去重 PreSkin）生成 **v3 单次 PreSkin** 几何基线。
3. **先几何，后材质。** 分部位启用几何，核对步长、流长度、最大索引（超 `65535` 须用 `r32_uint`）、索引格式、输出容量（`array = 顶点数`）和 `dispatch = ceil(顶点数 / 64), 1, 1`。几何与动作正常后恢复材质贴图绑定；跨通道或贴墙出现错纹时，用 `scripts/compare_draws.py` 对照两帧。
4. **接入动态计算与热键。** 检查自定义计算（如物理裙摆）的骨骼输入、执行顺序及性能预算（复杂解算须优化至 <0.5 ms，并用 `compute_scope = command_list` + `compute_full_write = 1`）。合并多份 INI 时统一放入单份 `port_v2.ini`，杜绝 `[Constants]` 中重复 `global` 声明（如 `global $active`）。
5. **功能、光追与性能联合验收。** 分项记录：冷启动、角色预览、**开启 DXR 光追**的大世界移动与转镜头、多角色同屏与来回切换（验证无双配置冲突、1-bone/4-bone 不崩溃且无显存泄漏）、相关战斗动作及双向 F10 重载（可通过 `pbmm reload --json` / `pbmm launch --json` 辅助）。对比空载基线与多 Mod 的帧率/GPU P50（PresentMon）。遇到设备丢失先用 `scripts/cold_trial.ps1` 归档日志与校验值，再逐部位隔离。
6. **交付可重建的版本并闭环队列状态。** 固化映射、v3 配置（`port_v2.ini`）、通用/专用 `.hlsl` 与 `.cso`、资源重建脚本、校验清单与实测记录。用 `scripts/pack_dx12.py`（传入 `--source-meta <PendingMods/.../source-meta.json>` 自动带入预览图与 GameBanana 来源链接）生成 DX12 安装 ZIP 并核对包内引用；随后使用 `pbmm install <DX12.zip> --enable --json` 安装（或交由用户在管理器导入），并用 `pbmm pending mark <队列ID> --status converted|installed --output-zip <DX12.zip> --json` 回写 `PendingMods` 状态；报告写明适用游戏版本、DLL 版本、实测场景与待验收项。

## 按任务读取

- [排障与案例](references/排障与案例.md)：覆盖 `include` 正斜杠 `failed to read resource`、同角色双 INI 叠加爆模、DXR 光追掉帧、1-bone 切人崩溃、`compute_full_write` 卡顿、面部 `filter_index` 与 `ps-t7` 回退、裙摆加速、贴墙淡出、设备丢失及 F10 排障。
- [内附脚本与交付](references/脚本与交付.md)：提供 v3 `d3dx.ini` 模板（反斜杠 `\` 规范）、脚本命令、通用蒙皮着色器、三套已验证角色（挽昼·艾尔达 / 林德薇恩 / 蕾米埃尔）v3 重建命令、MCP 抓帧前提及新版 .NET 管理器 / `pbmm.exe` CLI 与 `PendingMods` 协作命令。
