# Project Bunny DX12 Mod Manager 使用说明

**简体中文** | [English](USER_GUIDE.en.md) · [← 返回 README](../README.md)

本指南面向《绝区零》（Zenless Zone Zero）DX12 玩家与 Mod 移植者，基于实录教学流程编写，覆盖从**首次解压安装 `d3d12.dll`、部署 AI Skill、GameBanana 下载原版 DX11 Mod、安全抓帧 + AI 自动移植，到最终进游戏验收与热键速查**的完整步骤。

## 目录

- [一、环境准备与首次初始化](#一环境准备与首次初始化)
- [二、实战演练：从零下载并 AI 移植第一个 DX12 Mod（以艾莲为例）](#二实战演练从零下载并-ai-移植第一个-dx12-mod以艾莲为例)
- [三、日常管理已安装 DX12 Mod 与热键速查](#三日常管理已安装-dx12-mod-与热键速查)
- [四、下载与转换库（`PendingMods`）使用技巧](#四下载与转换库pendingmods使用技巧)
- [五、`pbmm.exe` 命令行与 `--profile` 隔离模式](#五pbmmexe-命令行与---profile-隔离模式)
- [六、常见问题排查（FAQ）](#六常见问题排查faq)

---

## 一、环境准备与首次初始化

### 1. 运行环境要求
- **操作系统**：Windows 10 / Windows 11（64 位）
- **运行库**：[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- **游戏本体**：已安装的《绝区零》PC 客户端（包含 `ZenlessZoneZero.exe`）
- **AI 助手（如需自动移植 DX11 Mod）**：支持 `~/.agents/skills` 规范的 AI 编程工具（如 Antigravity、Codex、Claude Code 等）

### 2. 下载、解压与首次启动
1. 前往 [GitHub Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) 下载最新的 `ProjectBunny-ModManager-v*-win-x64.zip`，解压到**纯英文目录**（例如 `D:\Tools\ProjectBunnyModManager\`）。
2. 双击主程序 **`ProjectBunnyModManager.exe`**。
   - 程序内嵌 Windows 管理员清单（`requireAdministrator`），启动时会弹出一次 UAC 授权提示，点 **「是」** 即可。后续写入 `Program Files`、`d3dx.ini` 与 `~/.agents/skills` 都不会中途报权限不足。
3. **选择游戏目录并安装 `d3d12.dll` 运行时**：
   - 首次打开时，按提示定位到包含 `ZenlessZoneZero.exe` 的游戏目录（例如 `D:\Program Files\miHoYo Launcher\games\ZenlessZoneZero Game`）。
   - 如果游戏目录尚未安装 Project Bunny DX12 v3 加载器，管理器会自动弹出安装确认框：

   ![首次启动自动引导安装 d3d12.dll](screenshots/08-first-run-runtime.jpg)

   - 点击 **「是(Y)」**，管理器会自动下载/部署 v3 `d3d12.dll` 并生成标准 v3 `d3dx.ini`（完成后底部弹出绿色成功提示）。
   - > **网络提示**：在线安装 `d3d12.dll` 需要访问 GitHub Releases；如果本机直连 GitHub 较慢，请先开启本地代理（或在「设置与诊断」中填写 HTTP 代理地址），也可以直接使用发布包内离线自带的 `runtime\d3d12.dll`。

### 3. 一键部署 AI Skill（移植 DX11 Mod 前必做）
1. 点击左侧导航栏 **「AI Skill 管理」**。
2. 找到内置技能卡片 **`port-dx12-mods`**，点击右侧 **「一键安装到 ~/.agents」**，将移植技能与通用 DX12 蒙皮着色器部署到 `%USERPROFILE%\.agents\skills\port-dx12-mods`。

![AI Skill 管理](screenshots/05-ai-skills.jpg)

3. 建议顺手到 **「设置与诊断」** 底部点击 **「加入用户 PATH」**，这样 AI Agent 在任意终端都能直接调用 `pbmm` 命令。

---

## 二、实战演练：从零下载并 AI 移植第一个 DX12 Mod（以艾莲为例）

下面按完整实录顺序，演示如何把 GameBanana 上的一套原版 DX11 皮肤（`Ellen_Operation_Yum "With toggles!"`）移植为 DX12 v3 Mod 并实机生效。

### 第 1 步：在 GameBanana 浏览器挑选并下载原版 Mod
1. 点击左侧 **「GameBanana 浏览」**，可通过顶部角色下拉框直接筛选目标角色（如 `Ellen Joe`），支持按最新 / 最近更新 / 最多点赞 / 最多下载 / 最多浏览排序及关键词搜索。
2. 点击喜欢的 Mod 卡片打开右侧详情抽屉，浏览预览图与说明，然后点击文件右侧的 **「下载到待转换」**，即可加入下载队列（自动校验 MD5 并缓存封面图）：

![GameBanana 详情抽屉与一键下载](screenshots/09-gb-detail-download.jpg)

> **NSFW 模糊遮罩**：带有敏感内容评级的卡片默认高斯模糊显示，点开详情后点击封面可临时解除；右上角与设置页可随时切换 `模糊遮罩 / 全部隐藏 / 直接显示`。

### 第 2 步：复制 AI 移植指令发送给 AI
1. 下载完成后，切到左侧 **「下载与转换库 → 待转换队列」**，可以看到刚下载好的原版压缩包。
2. 点击 **「复制 AI 移植指令」**，直接粘贴发送给你的 AI 助手（指令中已自动带上原包路径、角色名、GameBanana 来源与队列 ID）：

![待转换队列与复制 AI 移植指令](screenshots/03-pending-queue.jpg)

3. AI 收到后会自动调用 `port-dx12-mods` 技能盘点原包结构（网格、分段、贴图、热键与 1-bone/4-bone 蒙皮类型）。

### 第 3 步：首次移植该角色 → 开启安全抓帧模式并进游戏切出角色
如果你是**第一次移植该角色的皮肤**（本地还没有该角色当前版本的 DX12 原生抓帧），AI 在盘点完成后会提示开启抓帧模式：

1. 回到管理器 **「设置与诊断」**，打开 **「抓帧模式」** 开关（`v1.1.0+` 开启抓帧模式时会自动暂挂当前全部已启用 Mod，并写入 `descriptor_native_palette_views = 0`、`reserve_direct_draw_slots = 0`、`hunting = 2`，防止带 v3 Mod 进图崩溃或污染抓帧）。
2. 点击左下角 **「启动游戏」**（默认自动附加 `-use-d3d12` 参数以 DX12 模式启动《绝区零》）：

![开启安全抓帧模式并启动游戏](screenshots/12-capture-mode-on.jpg)

3. 进入游戏后，打开**角色列表 / 时装预览界面**并切换到目标角色（例如艾莲），**让该角色的 3D 模型正常显示在屏幕上即可**（无需手动按 F8）：

![游戏内切出目标角色准备抓帧](screenshots/13-ingame-capture-ellen.jpg)

4. 切回 AI 对话窗口，告诉 AI「已在角色界面显示，可以开始抓帧」——AI 会自动通过 `pbmm capture` 完成原生抓帧，并全自动完成网格/蒙皮/材质/热键转换与 DX12 v3 ZIP 打包。

> **小提示**：同一角色在同一游戏版本下**只需要抓一次帧**；以后再给这个角色移植其他皮肤，可以直接复用已有映射档案，无需重复抓帧。

### 第 4 步：导入生成的 DX12 安装包并启用
- 如果你的 AI 终端拥有足够权限，AI 会直接调用 `pbmm install <DX12.zip> --enable` 自动完成导入；
- **如果 AI 运行在普通权限终端（无法自动提权写入 `Program Files` 游戏目录）**：完全不用重新跑移植——AI 已经把最终的 DX12 `.zip` 打包好了并会在回复里给出压缩包路径。你只需：
  1. 定位到 AI 生成的 DX12 `.zip` 安装包；
  2. 在管理器 **「已安装 Mod」** 点右上角 **「安装 DX12 ZIP」**（或直接把 `.zip` 拖进管理器窗口），或者在「下载与转换库」点对应条目的 **「导入已转换 DX12 ZIP」**；
  3. 导入完成后，把该 Mod 右侧开关拨到 **「已启用」**：

![导入生成的 DX12 安装包并启用](screenshots/14-imported-ellen-mod.jpg)

### 第 5 步：退出游戏 → 关闭抓帧模式 → 重启游戏实机验收
> **推荐操作顺序**：由于 `descriptor_native_palette_views` 是冷启动门控，建议**先退出游戏**，再去关闭抓帧模式，最后重新启动游戏。

1. 先完全退出正在运行抓帧模式的《绝区零》。
2. 回到管理器 **「设置与诊断」**（或首页顶部提示横幅），点击 **「关闭抓帧并恢复 Mod」**：
   - 自动恢复 `descriptor_native_palette_views = 1` 与 `reserve_direct_draw_slots = 1`、移除 `[Hunting]`；
   - 自动智能恢复抓帧前暂挂的其他角色 Mod（若新 Mod 与某个旧 Mod 同角色冲突，会自动优先保留新 Mod）。
3. 点击左下角 **「启动游戏」** 重新进游戏，切到艾莲即可看到移植后的 DX12 v3 实机效果，且可直接使用键盘热键实时切换配件/服装样式：

![艾莲 DX12 v3 实机渲染效果](screenshots/10-ingame-dx12-ellen.jpg)

---

## 三、日常管理已安装 DX12 Mod 与热键速查

![已安装 DX12 Mod](screenshots/01-installed-mods.jpg)

### 1. 防冲突互斥与反斜杠保护
- **自动互斥**：启用新 Mod 时自动检测并停用同角色、同目录或共用 `TextureOverride` 目标哈希的已启用配置，彻底杜绝双配置叠加爆模。
- **反斜杠规范**：写入 `d3dx.ini` 时强制使用 Windows 反斜杠 `\` 并自动修复历史遗留正斜杠 `/`，防止 `failed to read resource`。
- **F10 热重载**：正常 v3 模式下，游戏运行期间在管理器里开关 Mod 会自动通过 Project Bunny 命名管道触发实时热重载；也可随时点左下角 **「热重载 (F10)」** 手动重载。

### 2. 查看 Mod 详情、原帖链接与完整热键表
点击任意已安装 Mod 卡片左侧的**封面图**或右侧 **「热键/详情」** 按钮，即可打开详情弹窗：

![Mod 详情与热键速查弹窗](screenshots/11-mod-hotkeys-dialog.jpg)

- **自动解析热键**：自动读取入口 INI 里的全部 `[Key*]` 段并格式化按键（如 `↑`、`CTRL + ↓`、`→`）与常见部位中英对照，支持 **「复制热键表」** 一键复制。
- **封面与来源维护**：从「下载与转换库」导入的 Mod 会自动继承封面图与 GameBanana 原帖链接；你也可以在弹窗中随时更换本地封面、修改名称/角色分组、补充原帖链接与备注。
- **安全卸载**：支持一键卸载托管 Mod；游戏根目录残留的旧版 `port.ini` 也可安全单文件删除（不会影响游戏目录其他文件）。

---

## 四、下载与转换库（`PendingMods`）使用技巧

| 待转换队列 | 已导入归档 |
| --- | --- |
| ![待转换队列](screenshots/03-pending-queue.jpg) | ![已导入归档](screenshots/04-imported-archive.jpg) |

- **双分栏管理**：
  - **「待转换队列」**：仅展示尚未导入游戏的皮肤，保持视野干净；
  - **「已导入归档」**：皮肤转换并导入游戏后自动移入归档，随时可重新导入或点右上角 **「清空已导入原包」** 释放磁盘空间（不会影响游戏内已安装的 DX12 Mod）。
- **导入后自动清理（可选）**：如果不打算保留下载过的原版 DX11 压缩包，可在 **「设置与诊断」** 打开 **「导入游戏后自动删除 PendingMods 原包」** 开关。

---

## 五、`pbmm.exe` 命令行与 `--profile` 隔离模式

### 1. `--profile` 隔离配置档（录屏演示 / 干净测试）
桌面端与 `pbmm.exe` 均支持隔离配置档参数，完全不碰你日常使用的 `settings.json` 与 `PendingMods`：

```powershell
# 启动独立演示配置档（独立 settings.json 与 PendingMods-demo）
ProjectBunnyModManager.exe --profile demo

# 启动前自动清空 demo 配置档，每次重拍一键回到全新未初始化状态
ProjectBunnyModManager.exe --profile demo --reset-profile

# 连 AI Skill 目标目录也一并隔离（无损演示“未安装 -> 一键安装 Skill”）
ProjectBunnyModManager.exe --profile demo --reset-profile --isolated-skills

# CLI 同样支持对应隔离配置档
pbmm --profile demo --isolated-skills status --json
```

### 2. `pbmm.exe` 常用命令速查
所有命令支持 `--json` 输出与标准退出码，供脚本与 AI Skill 集成：

| 场景 | 命令示例 |
| --- | --- |
| 环境体检与状态 | `pbmm status --json` |
| 运行时 `d3d12.dll` 管理 | `pbmm runtime status\|install --online\|install --bundled\|uninstall --json` |
| 安全抓帧模式切换 | `pbmm capture-mode status\|on\|off --json`（高级调试可加 `--keep-mods`） |
| 触发原生抓帧 | `pbmm capture --json` / `pbmm capture --metadata --json` |
| Mod 安装 / 启停 / 卸载 | `pbmm list --json`<br>`pbmm install <DX12.zip> --enable --source-url <url> --preview <jpg> --json`<br>`pbmm enable\|disable\|toggle\|uninstall <modId> --json` |
| 启动游戏 & 热重载 | `pbmm launch --json`（默认 `-use-d3d12`，加 `--no-d3d12` 可关闭）<br>`pbmm reload --json` |
| GameBanana & 待转换队列 | `pbmm gb categories\|list\|search <词>\|detail <id>\|download <id> --json`<br>`pbmm pending list --status pending --json`<br>`pbmm pending mark <id> --status installed --output-zip <zip> --json` |
| AI Skill 管理 | `pbmm skill list\|install-bundled\|install <zip/dir>\|export <name> <zip>\|uninstall <name> --json` |
| 配置与 PATH | `pbmm config get\|set --game <dir> --pending-dir <dir> --lang System\|zh-CN\|en-US --proxy <url> --json`<br>`pbmm install-path --json` |

---

## 六、常见问题排查（FAQ）

### 1. 首次下载 `d3d12.dll` 或访问 GameBanana 失败 / 很慢？
- 下载 `d3d12.dll` 需连接 GitHub Releases，浏览皮肤需连接 GameBanana API。请在 **「设置与诊断 → HTTP 代理地址」** 填入本地代理（如 `http://127.0.0.1:7890`）并点 **「保存全部设置」**；若离线使用，发布包内已自带 `runtime\d3d12.dll` 可直接本地安装。

### 2. AI 移植完成后提示无权限自动导入到游戏目录？
- 这是因为游戏装在 `Program Files` 受保护目录而 AI 终端是普通权限。直接按 AI 回复给出的最终 DX12 `.zip` 路径，回到已提权的管理器里点击 **「安装 DX12 ZIP」**（或拖拽 `.zip` 到窗口）并启用即可。

### 3. 开启抓帧模式进图时游戏崩溃（`0x887a002b`）？
- 务必使用 `v1.1.0` 及以上版本的「安全隔离抓帧模式」：开启抓帧前必须暂挂所有 v3 Mod 并置 `reserve_direct_draw_slots = 0`；如果从旧版本升级上来发现首页横幅提示“抓帧模式下仍有 Mod 挂载”，先点 **「暂挂 Mod 安全隔离」** 再重启游戏抓帧。抓完后记得退出游戏并关闭抓帧模式。

### 4. 启动游戏后还是 DX11，或者 Mod 没生效？
- 在「设置与诊断」确认开启了 **「强制 DX12 (`-use-d3d12`)」**，实际启动命令预览应为 `ZenlessZoneZero.exe -use-d3d12`（注意是**单横杠 `-use-d3d12`**，不是 `--use-d3d12`）。

### 5. 游戏内开关 Mod 没反应 / 抓帧模式切换不生效？
- 日常开关 Mod 时看左下角是否显示 **「热重载就绪」**，也可切回游戏直接按 **`F10`**。
- **抓帧模式（`descriptor_native_palette_views`）属于冷启动门控，F10 无法热切换**，每次开启或关闭后都必须重启《绝区零》。

### 6. 游戏弹出「检测到新版本，请返回登录界面获取最新版本」循环？
- 这是《绝区零》客户端热更校验问题，与 Mod 管理器无关。建议先**临时关闭系统代理/加速器**（避免国服热更 CDN 与登录服版本号不一致），或打开一次**米哈游启动器**检查客户端更新。
