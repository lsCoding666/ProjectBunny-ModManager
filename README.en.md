# Project Bunny DX12 Mod Manager (Zenless Zone Zero)

[简体中文](README.md) | **English**

Desktop Mod Manager, **Converter V4 Graph Compiler**, CLI tool (`pbmm.exe`), and bundled AI porting skill (`port-dx12-mods`) built for **Zenless Zone Zero** (`-use-d3d12`) and the [Project Bunny DX12](https://github.com/StarBobis/ProjectBunny) Native 2.0 / single-pass PreSkin standard.

> The underlying DX12 loader is based on [StarBobis/ProjectBunny](https://github.com/StarBobis/ProjectBunny) and the Native 2.0 / PreSkin fork ([lsCoding666/ProjectBunny](https://github.com/lsCoding666/ProjectBunny)).
>
> 🚀 **Headline Feature: Built-in Converter V4 Graph Compiler (Default) + 68 Characters / 103 Official Skins / 807 Parts** — convert most DX11 character mods (including multi-variant `merged.ini` packs, morph/shapekey & `MPhysics` spring-physics compute shaders, **`PB_DXIL_INLINE_V2` pixel-exact real-time `ShaderRegex` DXIL inlining**, dual-channel sheer lace cutout, 4K offscreen PBR bakes, and 2D UI menus) to native DX12 in **one click with zero manual capture and zero AI**!
>
> 📖 **Full step-by-step walkthrough & FAQ: [User Guide (docs/USER_GUIDE.en.md)](docs/USER_GUIDE.en.md)**

---

## Screenshots & In-Game Preview

### 1. Converter V4 Graph Compiler · Zero-AI One-Click Auto-Conversion Hub (Default Engine)
![Converter V4 Graph Compiler & Pending Queue](docs/screenshots/convertv4.png)
> Switch engines anytime between **`V4 Graph (Default) / Auto / V3`** right from the toolbar, import local DX11 archives (`.zip` / `.7z` / `.rar`) or convert GameBanana downloads in one click, emit `(DX12 v4)` packages with `.conversion-report.json` diagnostics, and apply live via F10 hot reload.

### 2. In-Game DX12 Rendering (One-Click Auto-Converted Astra Yao & Hoshimi Miyabi)
| Astra Yao (Zero-AI One-Click Auto-Convert) | Hoshimi Miyabi · General Miyabi |
| --- | --- |
| ![In-Game Astra Yao Auto-Converted](docs/screenshots/17-ingame-astra-converted.jpg) | ![In-Game DX12 v3 Rendering](docs/screenshots/07-ingame-dx12-miyabi.jpg) |

### 3. Installed DX12 Mods (Character Grouping, Mix-and-Match, Launch Vanilla & F10 Hot Reload)
![Installed DX12 Mods](docs/screenshots/01-installed-mods.jpg)

### 4. Character Profiles & Restart-Free Live Skin Probe (68 Characters · 103 Official Skins · 807 Parts)
| Built-in Character Profiles & Online Sync | Restart-Free Live Skin Probe (`Ctrl+Alt+F9`) |
| --- | --- |
| ![Character Profiles](docs/screenshots/15-character-profiles.jpg) | ![Live Skin Probe](docs/screenshots/18-live-skin-probe.jpg) |

### 5. Pending Queue One-Click Convert & Imported Archive
| Pending Queue (One-Click Auto-Convert & Triage) | Imported Archive (Auto-Archived Source Packages) |
| --- | --- |
| ![Pending Queue](docs/screenshots/16-one-click-convert.jpg) | ![Imported Archive](docs/screenshots/04-imported-archive.jpg) |

### 6. Built-in GameBanana Mod Browser (Direct API v11, Character Filter & NSFW Blur Overlay)
![GameBanana Mod Browser](docs/screenshots/02-gamebanana-browser.jpg)

### 7. Settings & DX12 Diagnostics (Engine Selector, Auto Proxy Detection, Live Probe & Gate Check)
![Settings & DX12 Diagnostics](docs/screenshots/06-settings-diagnostics.jpg)

---

## Key Features

- **Converter V4 Graph Compiler × DX12 Native 2.0 Runtime (Default, Zero-AI One-Click Auto-Convert)**
  - **Typed INI AST & Cross-File Namespace Resolution**: Replaces fragile line-by-line regexes with a fault-tolerant parser and two-pass symbol table — cleanly handles multi-INI shared namespaces (`include = DISABLED*.ini`), Unicode identifiers, and legacy `merged.ini` multi-variant heterogeneous vertex-count packs;
  - **HLSL Bytecode Reflection & Retail-Signed SM6 DXIL Precompilation**: Uses `d3dcompiler_47` + `dxcompiler/dxil` to classify shaders strictly by dataflow topology (100% immune to filename obfuscation), chains vertex morph compute shaders directly into zero-copy `raw40` PreSkin, and hoists 4K offscreen MRT PBR bakes to `[Present]` with dirty-checked caching (`cache_on_iniparams = auto`, zero GPU cost on unchanged frames);
  - **Real-Time `ShaderRegex` Inlining, Physics & Material Safety**: Primarily uses **`PB_DXIL_INLINE_V2`** (16-slot `space120` `ps_aux_slots` + 6-anchor SESE DXIL splicing with automatic fallback to offscreen 3-node optical-basis baking) for pixel-exact 1:1 DX11 `ShaderRegex` stockings/gloss/rim-light and RabbitFX glow-tattoo coexistence; natively supports **`MPhysics` persistent-state bone spring physics**, dual-channel hard cutout + sheer fabric, ZZZ 3.4+ `ps-t7` 14-layer stocking `Texture2DArray` overrides and `format == 10` float diffuse guards, cross-part `vs-cb1` bare-leg relocation, and 1-bone index clamping;
  - **Optional Two-Tier Auto Texture Compression (`Off` Default)**: Choose `Off` / `Balanced` (4K cap) / `Compact` (asymmetric 4K face + 2K other 3D channels) in Settings or CLI — Tier 1 pure-C# lossless Mip-0 stripping plus Tier 2 bundled `texconv.exe` parallel GPU DirectCompute BC7 encoding, with hard exemptions for 2D UI, `cs-t*` dimension-locked maps, 16-bit precision formats, and strict PNG sRGB/Linear isolation;
  - **3-Mode Engine Selector & Strict Offline Validation**: Switch between **V4 Graph (Default) / Auto / V3 Classic** anytime; V4 packages carry `-v4` / `(DX12 v4)` identity (seamlessly upgrading legacy `-v3` installs while preserving `.wardrobe.json` presets) and must pass `.conversion-report.json` + `PortIniValidator` checks (including missing replacement IB guard `v3-missing-replacement-ib`);
  - **5 Zero-Hot-Path-Overhead Runtime Primitives (`d3d12.dll` P1–P5)**: Preserves full `descriptor_native_palette_views = 1` performance while adding graphics-stage `Buffer<T>` SRVs, `[Present]` MRT offscreen rendering, `Texture2DArray` direct-draw replacement, dirty compute caching, and Win11 SwapChain lifetime protection.
- **68 Characters / 103 Official Skins / 807 Parts & Restart-Free Live Skin Probe (`Ctrl+Alt+F9`)**
  - Ships with built-in character skin fingerprints and native `DX12 ↔ DX11` CRC32 hash bridging, with one-click **Online Profile Update**;
  - Profile new characters or official skins live in-game without restarting or disabling v3 gates — extracts clean character parts and DX11 bridge hashes in seconds;
  - Only rare non-standard packs (e.g. pure DX11 shader-injection FX or custom physics scripts) are triaged as **AI Port Needed** with a one-click prompt copy for the bundled `port-dx12-mods` skill.
- **Native ZZMI Rendering Parity on DX12**
  - **TTLib Split-Sheer & Per-Pixel Translucency**: Paired with `d3d12.dll` pass-end deferral (`defer = end_render_pass`) and shared shaders in `DX12ModManager\core\pb_core.ini` to faithfully render sheer veils, lace, and stockings without DLSS motion ghosting;
  - **Dynamic Texture Slot Routing & Shared Fallback Core**: Aligns with ZZMI `SlotFix` priority to route Face color / hair shadow depth / outlines / 2D-vs-Array slots cleanly via `CommandList\PB\SetTextures` with shared `FlatNormalMap` / `EmptyGlowMap` fallbacks;
  - **Native `F6` Global Mod Toggle & OSD Toast**: Press **`F6`** in-game to toggle all enabled mods on/off cleanly (gating PreSkin buffers simultaneously to prevent mesh corruption) with a lightweight corner OSD toast.
- **Launch Vanilla & DX12 Mod Lifecycle Management**
  - **Launch Vanilla** safely stashes the proxy `d3d12.dll` to launch a clean, unmodded game for updates or troubleshooting, and automatically restores the loader on the next normal launch;
  - Drag & drop either DX11 or DX12 archives (DX11 archives auto-route through V4 conversion), character grouping, parsed `[Key*]` hotkey cheat sheets, backslash `\` normalization in `d3dx.ini`, conflict auto-disable, and live F10 hot reload via Named Pipe.
- **Auto System Proxy Detection, Complete Runtime Bundle & `--profile` Isolation**
  - Defaults to **Auto-detect System Proxy (Recommended)**, dynamically following Windows system proxy changes without restarting the manager;
  - Detects and installs the complete Project Bunny DX12 runtime bundle (`d3d12.dll`, `dxcompiler.dll`, `dxil.dll`, `runtime-meta.json`, `texconv.exe`, and license notices) and clean `d3dx.ini`;
  - Built-in GameBanana API v11 browser with character filter, NSFW blur overlay, MD5 verification, full **English / 简体中文** live switching, and `--profile <name> [--reset-profile] [--isolated-skills]` isolation.

---

## Quick Start

> For the full illustrated walkthrough (including V4 engine options, Live Skin Probe, AI porting, and troubleshooting), read the **[User Guide](docs/USER_GUIDE.en.md)**.

1. Download the latest `ProjectBunny-ModManager-*-win-x64.zip` from [Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) and extract it to an ASCII path (requires [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)).
2. Double-click **`ProjectBunnyModManager.exe`** (accept the UAC prompt once so it can safely write to `Program Files`, `d3dx.ini`, and `~/.agents/skills`).
3. Follow the first-run prompt to pick your Zenless Zone Zero folder (containing `ZenlessZoneZero.exe`) and install the latest Project Bunny DX12 runtime (`d3d12.dll` bundle + `d3dx.ini`).
4. Download a DX11 mod in the **GameBanana Browser** (or click **+ Import DX11 Archive...** / drag & drop a local DX11 `.zip`/`.7z`/`.rar` into **PendingMods**), ensure the engine is set to **`V4 Graph`**, and click **One-Click Auto-Convert & Import** to play immediately with live F10 hot reload.

---

## `pbmm.exe` CLI Reference

All commands support `--json` structured output and standard exit codes for scripts and AI agents:

```powershell
# Inspect environment health, v3 gates, running PIDs & pending queue stats
pbmm status --json

# Converter V4 preflight, one-click convert & install (.zip / .7z / .rar / folder / pendingId + optional texture compression)
pbmm convert check <dx11-mod.7z> --converter v4 --json
pbmm convert run <dx11-mod.7z> --converter v4 --texture-compression off --install --enable --json

# Launch stdio MCP server for direct AI Agent access without opening the GUI
pbmm mcp

# Offline mod diagnostics (variables & replacement IB validation) & corpus regression audit
pbmm diagnose <modId> --json
pbmm corpus-audit <modsDir> --compare-v3-v4 --json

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
For the complete build / test / publish guide and troubleshooting, see [docs/BUILD.en.md](docs/BUILD.en.md).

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
