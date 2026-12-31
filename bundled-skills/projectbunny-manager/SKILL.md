---
name: projectbunny-manager
description: 通过 Project Bunny DX12 Mod Manager MCP（`pb_*` 工具）自动化管理《绝区零》DX12 Mod、待转换队列、Converter V4 转换、衣橱预设、角色指纹库、附加 DLL 注入（优先级/模式/启停）、DLSS5 图形增强路线与全局配置。无需开启管理器 GUI。当用户要求查状态、开关/安装/转换/诊断 Mod、调衣橱变量、管理附加 DLL 注入顺序或切换 DLSS5/多帧生成路线时加载本技能。
---

# Project Bunny DX12 Mod Manager MCP 操控指南

本技能面向已挂载 `projectbunny-mod-manager` MCP Server（启动命令：`pbmm.exe mcp`）的 AI Agent。

> **默认规则**：所有操作**全部直接使用 `pb_*` MCP 工具**完成，无需启动 `ProjectBunnyModManager.exe` GUI。若用户同时开着管理器界面，MCP 修改配置后会通过 `settings.json` 自动触发 GUI 热刷新；涉及游戏内生效的操作（热重载、抓帧、实时探针）仅需游戏进程在运行。

---

## 1. MCP 客户端接入配置示例

将 `pbmm.exe` 配置为 stdio MCP Server（兼容 Claude Desktop / Cursor / Windsurf / Antigravity / DSH 等）：

```json
{
  "mcpServers": {
    "projectbunny": {
      "command": "pbmm.exe",
      "args": ["mcp"]
    }
  }
}
```

如需在隔离测试配置档运行（不触碰真实配置）：

```json
{
  "mcpServers": {
    "projectbunny": {
      "command": "pbmm.exe",
      "args": ["mcp", "--profile", "agent-sandbox"]
    }
  }
}
```

---

## 2. 工具总览（14 个高内聚工具）

| 工具 | 职责 | 常用 `action` / 参数 |
|---|---|---|
| `pb_status` | 环境总览：游戏目录、v3 门控、已装/启用 Mod 数、待转换队列数、激活路线、注入总开关 | （只读） |
| `pb_mod_list` | 列出已装 Mod | `enabledOnly`, `character`, `search` |
| `pb_mod_manage` | 安装 / 启用 / 禁用 / 切换 / 卸载 Mod | `enable`, `disable`, `toggle`, `install`, `uninstall` |
| `pb_mod_diagnose` | 静态诊断 Mod 错误，或带变量覆写解释生效分支 | `mode: "diagnose" \| "explain"`, `vars` |
| `pb_convert` | DX11 → DX12 预检与自动转换（默认 V4 图编译器） | `check`, `run`（支持 `converter`, `textureCompression`, `install`, `enable`） |
| `pb_pending` | 待转换队列管理 | `list`, `import`, `mark`, `prompt` |
| `pb_wardrobe` | 衣橱变量与预设管理 | `show`, `set`, `preset_list`, `preset_save`, `preset_apply`, `preset_delete` |
| `pb_profile` | 角色皮肤指纹库查询与远端同步 | `list`, `show`, `sync` |
| `pb_inject_list` | 查看附加 DLL 总开关、按优先级排序的条目与注入计划警告 | （只读） |
| `pb_inject_manage` | 管理附加 DLL 注入并自动同步 `d3dx.ini` | `set_master`, `add`, `remove`, `enable`, `disable`, `mode`, `move`, `sync`, `check` |
| `pb_graphics_status` | GPU 架构检测、内置 DLSS5 路线、当前激活状态与只读健康体检 | （只读） |
| `pb_graphics_manage` | 图形增强路线与浮层控制 | `activate`, `deactivate`, `i18n`, `source`, `mfg`, `clean_wild`, `restore_wild`, `diag` |
| `pb_config` | 读取或批量修改管理器全局设置 | `get`, `set`（`values` 对象传入 camelCase 字段） |
| `pb_runtime_control` | 运行时状态与游戏内实时控制 | `runtime_status`, `reload`, `launch`, `capture_mode`, `lock_keys`, `foreground_guard`, `capture`, `skin_probe`, `repair_v3`, `migrate_shaders` |

---

## 3. 常见工作流配方

### 配方 A：导入 DX11 Mod → 预检 → V4 转换 → 安装启用 → 游戏热重载
1. `pb_convert(action="check", source="<压缩包路径或pendingId>")` 检查是否 `Ready` / `ReadyWithWarnings`；
2. 若通过，调用 `pb_convert(action="run", source="...", converter="v4", install=true, enable=true)`；
3. 若游戏正在运行，调用 `pb_runtime_control(action="reload")` 立即生效。

### 配方 B：管理附加 DLL 注入与调整加载优先级
1. 先用 `pb_inject_list()` 查看当前 `#Order`、模式与告警；
2. 添加 DLL：`pb_inject_manage(action="add", dllPath="...", mode="chain")`；
3. 调整优先级：`pb_inject_manage(action="move", target="ReShade64.dll", position="top")`（支持 `up` / `down` / `top` / `bottom` / `0` 起整数索引）；
4. 单条开关或改模式：`pb_inject_manage(action="disable", target="...")`、`pb_inject_manage(action="mode", target="...", mode="cbt")`；
   - **安全规则**：由 DLSS5 / OptiScaler / AMDNR 路线托管的入口被锁定为 `chain`（`RuntimeChain`），禁止改为 `remote` / `cbt`。

### 配方 C：DLSS5 图形增强体检与切换
1. 调用 `pb_graphics_status()` 获取 GPU 推荐路线、当前激活状态及健康检查项；
2. 若体检提示游戏根目录存在野生注入残留，先调用 `pb_graphics_manage(action="clean_wild")` 归档；
3. 激活路线：`pb_graphics_manage(action="activate", routeId="<推荐路线ID>")`；
4. 按需设置多帧生成与中文浮层：
   - `pb_graphics_manage(action="mfg", mfg="auto")`（可选 `default|auto|2x|3x|4x|5x|6x`）
   - `pb_graphics_manage(action="i18n", enabled=true)`。

### 配方 D：批量修改全局设置
- 调用 `pb_config(action="get")` 查看当前值；
- 调用 `pb_config(action="set", values={ "converterEngineMode": "V4", "textureCompressionMode": "Balanced", "autoDisableConflictingMods": true })` 写入并自动触发已开启 GUI 的热刷新。

---

## 4. 兜底说明
仅当当前会话**未挂载** `projectbunny` MCP Server 时，可通过终端调用同源 CLI `pbmm.exe --help` 执行对应命令（或提示用户按第 1 节配置接入 MCP）。
