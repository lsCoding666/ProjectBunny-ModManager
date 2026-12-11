# Project Bunny DX12 Mod Manager (Zenless Zone Zero)

[简体中文](README.md) | **English**

Desktop Mod Manager, CLI tool (`pbmm.exe`), and bundled AI porting skill (`port-dx12-mods`) built for **Zenless Zone Zero** (`-use-d3d12`) and the [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) v3 standard (`descriptor_native_palette_views = 1` + single-pass PreSkin).

> The underlying DX12 loader is based on [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) and the v3 PreSkin fork ([lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)).
>
> 📖 **Full step-by-step walkthrough & FAQ: [User Guide (docs/USER_GUIDE.en.md)](docs/USER_GUIDE.en.md)**

---

## Screenshots & In-Game Preview

### 1. In-Game DX12 v3 Rendering (Hoshimi Miyabi · General Miyabi)
![In-Game DX12 v3 Rendering](docs/screenshots/07-ingame-dx12-miyabi.jpg)

### 2. Installed DX12 Mods (Character Grouping, Hotkey Preview, v3 PreSkin Badges & F10 Hot Reload)
![Installed DX12 Mods](docs/screenshots/01-installed-mods.jpg)

### 3. Built-in GameBanana Mod Browser (Direct API v11, Character Filter & NSFW Blur Overlay)
![GameBanana Mod Browser](docs/screenshots/02-gamebanana-browser.jpg)

### 4. Downloads & Conversion Library (`PendingMods` Queue & Imported Archive)
| Pending Queue (One-Click AI Port Prompt) | Imported Archive (Auto-Archived Source Packages) |
| --- | --- |
| ![Pending Queue](docs/screenshots/03-pending-queue.jpg) | ![Imported Archive](docs/screenshots/04-imported-archive.jpg) |

### 5. AI Skill Manager (One-Click Deploy & Sync for Bundled `port-dx12-mods`)
![AI Skill Manager](docs/screenshots/05-ai-skills.jpg)

### 6. Settings & DX12 Diagnostics (`d3d12.dll` Detection/Install, v3 Gate Health Check & Capture Mode)
![Settings & DX12 Diagnostics](docs/screenshots/06-settings-diagnostics.jpg)

---

## Key Features

- **First-Run Onboarding & `d3d12.dll` Fingerprinting**
  - Automatically identifies the `d3d12.dll` in your game directory (missing / third-party proxy DLL / legacy Project Bunny / v3 NativePaletteViews + single-pass PreSkin).
  - After picking your game folder, downloads and installs Project Bunny DX12 v3 from GitHub Releases (or falls back offline to the bundled `runtime\d3d12.dll`), backs up any existing DLL, and generates a clean v3 `d3dx.ini`.
- **DX12 v3 Mod Lifecycle Management**
  - Drag & drop or browse to install DX12 ZIP packages; view cover art, GameBanana source links, notes, and parsed `[Key*]` hotkey cheat sheets grouped by character.
  - Normalizes `[Include]` paths in `d3dx.ini` to Windows backslashes `\` (preventing `PathRemoveFileSpecW` truncation and `failed to read resource` errors caused by forward slashes `/`).
  - Automatically detects and disables conflicting active mods sharing the same character, folder, or `TextureOverride` target hash to eliminate double-mount model corruption.
  - Triggers live F10 hot reload over the Project Bunny Named Pipe (`\\.\pipe\ProjectBunny-DX12-{pid}`) and launches Zenless Zone Zero directly with `-use-d3d12`.
- **v3 Gate Diagnostics & Safe Capture Mode Isolation**
  - Checks `[DX12Gates] descriptor_native_palette_views` and `[System] reserve_direct_draw_slots`, and queries live `STAGE_GATES` from the running game process to distinguish config state from live process state.
  - One-click **Safe Capture Mode**: enabling automatically suspends all active mods (preventing GPU crash `0x887a002b` and clean-capture pollution) and writes `descriptor_native_palette_views = 0`, `reserve_direct_draw_slots = 0`, `hunting = 2`; disabling restores v3 gates and smart-merges suspended mods back in.
- **GameBanana Browser, `PendingMods` Library & `--profile` Isolation**
  - Browse, search, filter by character, and download original DX11 mods via GameBanana API v11 into `PendingMods/` (automatically saving `source-meta.json` and `preview.jpg`, and moving imported items to **Imported Archive**).
  - Works seamlessly with the bundled `port-dx12-mods` AI Skill and `pbmm.exe` CLI for an end-to-end pipeline: download DX11 mod → safe capture & AI port → package DX12 v3 ZIP → import & close queue item.
  - Supports `--profile <name> [--reset-profile] [--isolated-skills]` for clean demos and isolated testing.
- **Bilingual UI (Auto-Follow System) & Zero Hardcoded Paths**
  - Full **English / 简体中文** UI with live switching in Settings (no restart required). Defaults to **Follow System** — automatically uses English on non-Chinese Windows systems and Simplified Chinese on Chinese systems.
  - Registers its install path to `%LOCALAPPDATA%\DX12ModManager\runtime.json` on startup so skills and scripts auto-discover `pbmm.exe` across drives/machines; one-click **Add to User PATH** included in Settings.

---

## Quick Start

> For the full illustrated walkthrough (including safe frame capture, AI porting, and troubleshooting), read the **[User Guide](docs/USER_GUIDE.en.md)**.

1. Download the latest `ProjectBunny-ModManager-*-win-x64.zip` from [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) and extract it to an ASCII path (requires [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)).
2. Double-click **`ProjectBunnyModManager.exe`** (accept the UAC prompt once so it can safely write to `Program Files`, `d3dx.ini`, and `~/.agents/skills`).
3. Follow the first-run prompt to pick your Zenless Zone Zero folder (containing `ZenlessZoneZero.exe`) and install the Project Bunny DX12 v3 runtime (`d3d12.dll` + `d3dx.ini`).
4. To enable AI-assisted DX11 → DX12 porting, open **AI Skills** and click **Install to ~/.agents** on `port-dx12-mods`, then click **Add to User PATH** in **Settings & DX12**.

---

## `pbmm.exe` CLI Reference

All commands support `--json` structured output and standard exit codes for scripts and AI agents:

```powershell
# Inspect environment health, v3 gates, running PIDs & pending queue stats
pbmm status --json

# Project Bunny DX12 runtime (d3d12.dll) status / install / uninstall
pbmm runtime status --json
pbmm runtime install --online --json
pbmm runtime install --bundled --json
pbmm runtime uninstall --json

# Safe capture mode toggle & Named Pipe native frame capture
pbmm capture-mode status --json
pbmm capture-mode on --json
pbmm capture --json
pbmm capture-mode off --json

# Mod lifecycle, v3 gate repair, hot reload & DX12 game launch
pbmm list --json
pbmm install <DX12-Mod.zip> --enable --json
pbmm enable <modId> --json
pbmm disable <modId> --json
pbmm uninstall <modId> --json
pbmm repair-v3 --json
pbmm reload --json
pbmm launch --json

# GameBanana API v11 & PendingMods queue
pbmm gb search "miyabi" --json
pbmm gb download 751770 --json
pbmm pending list --status pending --json
pbmm pending mark gb-751770 --status installed --output-zip <DX12.zip> --installed-id <modId> --json

# AI Skills, config (including UI language) & User PATH
pbmm skill install-bundled port-dx12-mods --json
pbmm config set --lang en-US --json
pbmm install-path --json
```

---

## Repository Structure

```text
├── ProjectBunnyModManager.sln
├── src/
│   ├── ProjectBunny.Core/     # d3dx.ini parser, mod lifecycle, runtime installer, pipe IPC, GameBanana client
│   ├── ProjectBunny.App/      # .NET 8 WPF Fluent UI desktop manager (English / Chinese)
│   └── ProjectBunny.Cli/      # pbmm.exe command-line interface
├── tests/
│   └── ProjectBunny.Core.Tests/  # xUnit test suite
└── bundled-skills/
    └── port-dx12-mods/        # Bundled DX11 -> DX12 v3 AI porting skill & scripts
```

## Building from Source

Requires **.NET 8 SDK** (Windows x64):

```powershell
# Run unit tests
dotnet test ProjectBunnyModManager.sln

# Publish CLI and Desktop App to publish/
dotnet publish src/ProjectBunny.Cli/ProjectBunny.Cli.csproj -c Release -o publish --no-self-contained
dotnet publish src/ProjectBunny.App/ProjectBunny.App.csproj -c Release -o publish --no-self-contained
```

---

## Credits

- [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) — Underlying DX11 / DX12 modding loader framework
- [WPF-UI](https://github.com/lepoco/wpfui) & [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)
