# Project Bunny DX12 Mod Manager (Zenless Zone Zero)

[简体中文](README.md) | **English**

Desktop Mod Manager, CLI tool (`pbmm.exe`), and bundled AI porting skill (`port-dx12-mods`) built for **Zenless Zone Zero** (`-use-d3d12`) and the [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) v3 standard (`descriptor_native_palette_views = 1` + single-pass PreSkin).

> The underlying DX12 loader is based on [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) and the v3 PreSkin fork ([lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)).
>
> 📖 **Full step-by-step walkthrough & FAQ: [User Guide (docs/USER_GUIDE.en.md)](docs/USER_GUIDE.en.md)**

---

## Screenshots & In-Game Preview

### 1. In-Game DX12 v3 Rendering (One-Click Auto-Converted Astra Yao & Hoshimi Miyabi)
| Astra Yao (Zero-AI One-Click Auto-Convert) | Hoshimi Miyabi · General Miyabi |
| --- | --- |
| ![In-Game Astra Yao Auto-Converted](docs/screenshots/17-ingame-astra-converted.jpg) | ![In-Game DX12 v3 Rendering](docs/screenshots/07-ingame-dx12-miyabi.jpg) |

### 2. Installed DX12 Mods (Character Grouping, Mix-and-Match, Launch Vanilla & F10 Hot Reload)
![Installed DX12 Mods](docs/screenshots/01-installed-mods.jpg)

### 3. Character Profiles & Restart-Free Live Skin Probe (66 Characters · 86 Official Skins)
| Built-in Character Profiles & Online Sync | Restart-Free Live Skin Probe (`Ctrl+Alt+F9`) |
| --- | --- |
| ![Character Profiles](docs/screenshots/15-character-profiles.jpg) | ![Live Skin Probe](docs/screenshots/18-live-skin-probe.jpg) |

### 4. Downloads & Conversion Library (One-Click Auto-Convert / AI Triage & Imported Archive)
| Pending Queue (One-Click Auto-Convert & Triage) | Imported Archive (Auto-Archived Source Packages) |
| --- | --- |
| ![Pending Queue](docs/screenshots/16-one-click-convert.jpg) | ![Imported Archive](docs/screenshots/04-imported-archive.jpg) |

### 5. Built-in GameBanana Mod Browser (Direct API v11, Character Filter & NSFW Blur Overlay)
![GameBanana Mod Browser](docs/screenshots/02-gamebanana-browser.jpg)

### 6. Settings & DX12 Diagnostics (Auto System Proxy Detection, Live Skin Probe & v3 Gate Check)
![Settings & DX12 Diagnostics](docs/screenshots/06-settings-diagnostics.jpg)

---

## Key Features

- **Native ZZMI Rendering Parity on DX12 (v1.7.0)**
  - **TTLib Per-Pixel Translucency**: Paired with `d3d12.dll` pass-end draw deferral (`defer = end_render_pass`) and shared mask capture/composite shaders in `DX12ModManager\core\pb_core.ini` to faithfully render sheer veils, lace, and translucent fabrics;
  - **Dynamic Texture Slot Routing & Shared Fallback Core**: Routes Diffuse/NormalMap/LightMap/MaterialMap dynamically via `CommandList\PB\SetTextures` using native texture format/dimensions/mips, shares global `FlatNormalMap` / `EmptyGlowMap` fallbacks, and uses `MaterialGroup` inheritance to prevent multi-material IB texture bleed;
  - **Native `F6` Global Mod Toggle & OSD Toast**: Press **`F6`** in-game to toggle all enabled mods on/off cleanly (gating PreSkin buffers simultaneously to prevent mesh corruption) with a lightweight corner OSD toast;
  - **Unified External Library Adapter (`ExternalLibraryAdapter`)**: Centralizes classification, translation, safe degradation, and preflight warnings for `ZZMI\SetTextures`, `TTL`, `RabbitFX`, and legacy `Shapekeys` references.
- **66 Characters / 86 Official Skin Profiles & Zero-AI One-Click Auto-Conversion (v1.4.0+)**
  - Ships with built-in character skin fingerprints and native `DX12 ↔ DX11` CRC32 hash bridging, with one-click **Online Profile Update**;
  - Modular 4-stage DX11 → DX12 compiler pipeline converts standard character meshes, materials, hotkey menus, and 2D HSL recolor shaders in one click (**no manual capture, no AI needed**);
  - Complex mods with custom HLSL (e.g. physics skirts) are automatically triaged as **AI Port Needed** with a one-click prompt copy for the bundled `port-dx12-mods` skill; disk-backed preflight caching keeps the queue instant.
- **Restart-Free Live Skin Probe (`Ctrl+Alt+F9`)**
  - Profile new characters or official skins live in-game without restarting or disabling v3 gates — extracts clean character parts and DX11 bridge hashes in seconds;
  - Traditional cold-start Safe Capture Mode remains available as an optional fallback for deep multi-pass debugging.
- **Launch Vanilla & DX12 v3 Mod Lifecycle Management**
  - **Launch Vanilla** safely stashes the proxy `d3d12.dll` to launch a clean, unmodded game for updates or troubleshooting, and automatically restores the loader on the next normal launch;
  - Drag & drop DX12 ZIP install, character grouping, parsed `[Key*]` hotkey cheat sheets, backslash `\` normalization in `d3dx.ini`, conflict auto-disable, and live F10 hot reload via Named Pipe.
- **Automatic System Proxy Detection (Live Hot-Switch)**
  - Defaults to **Auto-detect System Proxy (Recommended)**, dynamically following Windows system proxy changes without restarting the manager, alongside manual HTTP/SOCKS5 proxy, re-detect, and connection test controls.
- **First-Run Onboarding, Complete DX12 Runtime Bundle & `--profile` Isolation**
  - Detects and installs the Project Bunny DX12 v3 runtime bundle (`d3d12.dll`, `dxcompiler.dll`, `dxil.dll`) and clean v3 `d3dx.ini`;
  - Built-in GameBanana API v11 browser with character filter, NSFW blur overlay, MD5 verification, and `--profile <name> [--reset-profile] [--isolated-skills]` isolation.
- **Bilingual UI (Auto-Follow System) & Zero Hardcoded Paths**
  - Full **English / 简体中文** UI with live switching, automatic `runtime.json` path registration for cross-drive `pbmm.exe` discovery, and one-click **Add to User PATH**.

---

## Quick Start

> For the full illustrated walkthrough (including safe frame capture, AI porting, and troubleshooting), read the **[User Guide](docs/USER_GUIDE.en.md)**.

1. Download the latest `ProjectBunny-ModManager-*-win-x64.zip` from [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) and extract it to an ASCII path (requires [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)).
2. Double-click **`ProjectBunnyModManager.exe`** (accept the UAC prompt once so it can safely write to `Program Files`, `d3dx.ini`, and `~/.agents/skills`).
3. Follow the first-run prompt to pick your Zenless Zone Zero folder (containing `ZenlessZoneZero.exe`) and install the Project Bunny DX12 v3 runtime (`d3d12.dll` + `d3dx.ini`).
4. Download your favorite DX11 mod in the **GameBanana Browser**, then click **One-Click Auto-Convert & Import** in **PendingMods** to play immediately (only complex custom-HLSL mods require deploying `port-dx12-mods` in **AI Skills** for AI-assisted porting).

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
- [tonewright/overtone-releases](https://github.com/tonewright/overtone-releases) — Overtone (*Wuthering Waves*), whose built-in character fingerprint library inspired our character profile design
- [myparsleycat/XXMI-Libs-Package-Forked](https://github.com/myparsleycat/XXMI-Libs-Package-Forked) — DX12 runtime shim for *Wuthering Waves* and *Zenless Zone Zero*, inspiring our live skinning probe, DX11↔DX12 hash bridging, and static DXIL SRV reflection
- [annesixed-commits/XXMI-Libs-Package-Forked](https://github.com/annesixed-commits/XXMI-Libs-Package-Forked) — *Zenless Zone Zero* DX12 performance tuning reference and frame-rate benchmark baseline
- [SpectrumQT/XXMI-Libs-Package](https://github.com/SpectrumQT/XXMI-Libs-Package) & [bo3b/3Dmigoto](https://github.com/bo3b/3Dmigoto) — Upstream 3DMigoto / XXMI / ZZMI ecosystem and INI format conventions
- [WPF-UI](https://github.com/lepoco/wpfui) & [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) — .NET desktop Fluent UI & MVVM libraries

---

## License

- **Project Bunny DX12 Mod Manager (this repository)**: Licensed under the [MIT License](LICENSE).
- **Bundled Runtime Components (Aggregate Distribution)**:
  - `runtime/d3d12.dll` is a modified build of [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny), licensed under **GPL-3.0**. Full modified source code is available at [lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny) (`LICENSE.txt` included in release archives).
  - `runtime/dxcompiler.dll` and `runtime/dxil.dll` are redistributed from Microsoft DirectX Shader Compiler under the **University of Illinois/NCSA Open Source License** (`dxc-LICENSE.TXT` included in release archives).
