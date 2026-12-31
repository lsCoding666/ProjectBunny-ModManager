# Project Bunny DX12 Mod Manager — User Guide

[简体中文](USER_GUIDE.md) | **English** · [← Back to README](../README.en.md)

This guide is written for **Zenless Zone Zero** DX12 players and mod porters. It walks through the complete workflow from **first-run `d3d12.dll` installation, automatic system proxy detection, downloading DX11 mods from GameBanana, one-click auto-porting vs. AI-assisted porting, to in-game verification, Launch Vanilla, and hotkey lookup**.

## Table of Contents

- [1. Prerequisites & First-Time Setup](#1-prerequisites--first-time-setup)
- [2. Two Ways to Port Character Mods: V4 Graph One-Click Auto-Convert vs. AI-Assisted Port](#2-two-ways-to-port-character-mods-v4-graph-one-click-auto-convert-vs-ai-assisted-port)
- [3. Managing Installed DX12 Mods, Launch Vanilla & Hotkey Cheat Sheet](#3-managing-installed-dx12-mods-launch-vanilla--hotkey-cheat-sheet)
- [4. Using the Downloads & Conversion Library (`PendingMods`)](#4-using-the-downloads--conversion-library-pendingmods)
- [5. `pbmm.exe` CLI & `--profile` Isolation Mode](#5-pbmmexe-cli--profile-isolation-mode)
- [6. Troubleshooting & FAQ](#6-troubleshooting--faq)

---

## 1. Prerequisites & First-Time Setup

### 1.1 System Requirements
- **OS**: Windows 10 / Windows 11 (64-bit)
- **Runtime**: [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- **Game**: Installed PC client of *Zenless Zone Zero* (containing `ZenlessZoneZero.exe`)
- **AI Coding Assistant (optional, only for complex mods)**: Most standard character mods now convert in one click without AI; an agent supporting `~/.agents/skills` (e.g. Antigravity, Codex, Claude Code) is only needed for complex custom-HLSL mods (such as physics skirts).

### 1.2 Download, Extract & First Launch
1. Download the latest `ProjectBunny-ModManager-v*-win-x64.zip` from [GitHub Releases](https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest) and extract it to an **ASCII-only folder** (e.g. `D:\Tools\ProjectBunnyModManager\`).
2. Double-click **`ProjectBunnyModManager.exe`**.
   - The app embeds an administrator manifest (`requireAdministrator`) and asks for UAC elevation once at startup. Click **Yes** so writing to `Program Files`, `d3dx.ini`, and `~/.agents/skills` works without permission errors.
   - **Language**: The UI automatically follows your Windows display language (**English** on non-Chinese systems, **Simplified Chinese** on Chinese systems). You can switch anytime under **Settings & DX12 → Language** without restarting.
3. **Select Game Folder & Install `d3d12.dll` Runtime**:
   - On first launch, browse to the folder containing `ZenlessZoneZero.exe` (e.g. `D:\Program Files\HoYoPlay\games\ZenlessZoneZero Game`).
   - If the Project Bunny DX12 v3 loader is missing or outdated, the manager prompts you to install it automatically:

   ![First-run automatic d3d12.dll installation prompt](screenshots/08-first-run-runtime.jpg)

   - Click **Yes** to download/deploy v3 `d3d12.dll` and generate a standard v3 `d3dx.ini` (a green success notification confirms completion).
   - > **Automatic System Proxy Detection**: Online `d3d12.dll` download, profile updates, and GameBanana browsing default to **Auto-detect System Proxy (Recommended)**, reading your Windows system proxy and hot-switching live without restarting the manager. You can also configure a manual HTTP/SOCKS5 proxy or direct connection under **Settings & DX12 → Proxy Mode**, or use the offline `runtime\d3d12.dll` bundled inside the release ZIP.

### 1.3 Deploy the Built-in AI Skill (Only Needed for Method 2: AI-Assisted Porting)
1. Open **AI Skills** from the left navigation rail.
2. Locate **`port-dx12-mods`** under Bundled Skills and click **Install to ~/.agents** to deploy the porting skill and DX12 PreSkin shaders to `%USERPROFILE%\.agents\skills\port-dx12-mods`.

![AI Skill Manager](screenshots/05-ai-skills.jpg)

3. In **Settings & DX12**, scroll to the bottom and click **Add to User PATH** so your AI agent can call `pbmm` from any terminal.

---

## 2. Two Ways to Port Character Mods: V4 Graph One-Click Auto-Convert vs. AI-Assisted Port

After downloading an original DX11 mod in **GameBanana** or importing a local archive, the manager automatically runs preflight triage using the default **Converter V4 Graph Compiler**:

| Porting Method | Best For | Frame Capture / AI Needed? |
|---|---|---|
| **Method 1: V4 Graph One-Click Auto-Convert (Default & Recommended)** | Most DX11 character mods (outfits, multi-variant `merged.ini`, shared-namespace `include = DISABLED*.ini` split packs, morph/shapekey & `MPhysics` spring-physics compute shaders, **`PB_DXIL_INLINE_V2` pixel-exact real-time `ShaderRegex` stockings/gloss/rim-light & RabbitFX glow-tattoo coexistence**, dual-channel sheer lace cutout, 4K offscreen PBR bakes, 14-layer stocking `Texture2DArray` & 2D UI menus; **68 characters / 103 official skins / 807 parts built-in**) | **No capture, no AI** — one click compiles a `(DX12 v4)` package, imports, and hot-reloads |
| **Method 2: AI-Assisted Port** | Rare non-standard custom physics scripts, ancient unindexed hashes, or deep manual tuning | Uses an AI assistant with the bundled `port-dx12-mods` skill |

> **Current Boundary**: Pure `RabbitFX` / `KatMatcapFX` shader-injection effect packs (which rely on DX11 `ShaderRegex` patching DXBC without 3D meshes) are currently unsupported and automatically flagged in the queue.

### Shared Step 1: Download from GameBanana or Import a Local DX11 Archive
1. **Online Download**: Open **GameBanana** in the left rail, filter by character, open the detail drawer, and click **Download to Queue** (MD5 checksum and cover image are handled automatically):

![GameBanana detail drawer and download](screenshots/09-gb-detail-download.jpg)

2. **Local Import**: Already have a DX11 archive (`.zip` / `.7z` / `.rar`) on disk? Click **+ Import DX11 Archive...** in **Downloads & Queue** (or drag & drop directly onto the window) to auto-detect the character/skin and convert with V4.

> **NSFW Filter**: Cards tagged with content ratings are blurred by default. Click the cover inside the drawer to unblur temporarily, or toggle between `Blur / Hide / Show` using the top-right button or Settings.

---

### Method 1: V4 Graph One-Click Auto-Convert (Default & Recommended, Zero Capture & Zero AI)

The manager enables the **Converter V4 Graph Compiler** by default and ships with a complete **Character Profiles** library (**68 characters, 103 official skins, 807 parts**, and native `DX12 ↔ DX11` hash mappings), with one-click **Online Update** for future game patches:

![Converter V4 Graph Compiler and Downloads Queue](screenshots/convertv4.png)

> **3-Mode Engine Selector**: Switch engines anytime from the **Downloads & Queue** toolbar (or **Settings & DX12**):
> - **`V4 Graph` (Default & Recommended)**: Typed INI AST, HLSL bytecode reflection + retail-signed SM6 DXIL precompilation, `ShaderRegex` intent lowering, and strict offline validation (including missing replacement IB guard `v3-missing-replacement-ib`), emitting **`(DX12 v4)`** packages and `.conversion-report.json`;
> - **`Auto`**: Runs V3 on standard mods and automatically escalates to V4 when custom HLSL or unmatched meshes are detected;
> - **`V3 Classic`**: Preserves the classic 4-stage converter for comparison.
>
> **Optional Auto Texture Compression (`Off` Default / `Balanced` / `Compact`)**: Configure under **Settings & DX12 → Auto Texture Compression** (or via CLI `--texture-compression off|balanced|compact`). `Balanced` caps oversized 8K / uncompressed textures at 4K; `Compact` uses an asymmetric cap of 4K for face diffuse and 2K for other 3D channels. Tier 1 performs instant pure-C# lossless Mip-0 stripping; Tier 2 runs bundled `texconv.exe` GPU DirectCompute BC7 encoding while exempting 2D UI/menus, `cs-t*` dimension-locked maps, and 16-bit precision textures, and strictly isolating PNG sRGB/Linear color spaces.

1. Open **Downloads & Queue → Pending Queue**. Eligible mods automatically display a **Zero-AI Auto-Convert** badge and the yellow **One-Click Auto-Convert & Import** button (while complex or unsupported mods are clearly triaged):

![Pending queue showing one-click auto-convert and triage](screenshots/16-one-click-convert.jpg)

2. Click **One-Click Auto-Convert & Import**. Within seconds, the V4 compiler resolves cross-file namespaces, precompiles SM6 shaders, upgrades assets, runs zero-error offline diagnostics, imports & enables the mod (seamlessly upgrading legacy `-v3` installs to `-v4` while preserving `.wardrobe.json` presets), and triggers live F10 hot reload if the game is running:

![Astra Yao one-click auto-converted in-game](screenshots/17-ingame-astra-converted.jpg)

3. **Profiling a brand-new character or official skin? (Restart-Free Live Skin Probe)**
   - No need to restart the game or disable v3 gates! Open the target character's Outfit Preview in-game, go to **Character Profiles → Capture / Complete Profile**, and click **Restart-Free Live Probe (`Ctrl+Alt+F9`)** to extract all clean character parts and DX11 bridge hashes in seconds, then click **Overwrite & Save**:

![Character Profiles library](screenshots/15-character-profiles.jpg)

![Restart-Free Live Skin Probe dialog](screenshots/18-live-skin-probe.jpg)

---

### Method 2: AI-Assisted Port (Only for Rare Complex Mods)

When a mod is flagged as **AI Port Needed** or needs deeper manual tuning:

#### Step 1: Copy the AI Port Prompt & Send It to Your AI Assistant
1. In **Downloads & Queue → Pending Queue**, click **Copy AI Port Prompt** and paste it into your AI assistant chat (the prompt includes the archive path, character name, GameBanana URL, and queue ID):

![Pending queue and Copy AI Port Prompt](screenshots/03-pending-queue.jpg)

2. Your AI assistant activates `port-dx12-mods` and inspects the archive (meshes, sub-parts, textures, toggle hotkeys, skinning layout, and custom HLSL shaders).

#### Step 2: Reuse Built-in Profiles (No Game Restart Needed in Most Cases)
- **Built-in profiles first**: Because **68 characters / 103 official skins / 807 parts** are already bundled, AI porting reuses existing DX12/DX11 mappings directly — **no game restart or Capture Mode switch required**.
- **New character / skin**: Use **Restart-Free Live Probe (`Ctrl+Alt+F9`)** in **Character Profiles** to capture live without restarting the game.
- **Optional fallback only**: Only if the AI explicitly asks for a full `FrameAnalysis` dump (e.g. debugging complex multi-pass texture slots) do you need to toggle the legacy cold-start **Capture Mode** under **Settings & DX12** (auto-suspends active mods → relaunch game → `pbmm capture` → exit game & turn off Capture Mode):

![Settings & Diagnostics: Live Skin Probe notice, auto proxy detection, and Launch Vanilla](screenshots/06-settings-diagnostics.jpg)

#### Step 3: Import & Enable the Generated DX12 ZIP
- If your AI terminal has write access to the game folder, the AI runs `pbmm install <DX12.zip> --enable` automatically.
- **If your AI runs in a non-elevated terminal**: Simply locate the generated DX12 `.zip` printed by the AI, click **Install DX12 ZIP** in **Installed Mods** (or drag & drop onto the window), and flip the switch to **Enabled** — F10 hot reload applies it live:

![Imported Ellen DX12 mod enabled](screenshots/14-imported-ellen-mod.jpg)

![Ellen DX12 v3 in-game result](screenshots/10-ingame-dx12-ellen.jpg)

---

## 3. Managing Installed DX12 Mods, Launch Vanilla & Hotkey Cheat Sheet

![Installed DX12 Mods](screenshots/01-installed-mods.jpg)

### 3.1 Launch Vanilla (One-Click Clean Game)
When the game is not running, the bottom-left control panel offers both **Launch Game** and **Launch Vanilla**:
- **Launch Game**: Ensures the v3 `d3d12.dll` loader is active and launches Zenless Zone Zero with `-use-d3d12` and your enabled mods.
- **Launch Vanilla**: Safely **stashes** the proxy `d3d12.dll` so the game launches completely clean and unmodded (great for major game updates or troubleshooting). Clicking **Launch Game** next time automatically restores `d3d12.dll` without reinstalling mods.

### 3.2 Conflict Protection & Path Hygiene
- **Auto Mutual Exclusion**: Enabling a mod automatically detects and disables any other active mod for the same character, directory, or shared `TextureOverride` hash, preventing broken double-mounted models.
- **Backslash Normalization**: Forces Windows backslashes `\` inside `d3dx.ini` `[Include]` entries and auto-fixes legacy forward slashes `/` to prevent `failed to read resource`.
- **F10 Hot Reload**: In normal v3 mode, toggling mods while the game is running triggers an automatic hot reload over the Project Bunny Named Pipe; you can also click **Hot Reload (F10)** anytime.
- **F6 Global Mod Toggle & OSD Toast**: Press **`F6`** in-game to toggle between vanilla and all enabled mods instantly (gating PreSkin buffers simultaneously to prevent mesh corruption), with a lightweight corner OSD status toast.

### 3.3 Mod Details, Original Links & Hotkey Cheat Sheet
Click a mod card's **cover thumbnail** or the **Hotkeys / Info** button to open the details dialog:

![Mod details and hotkey cheat sheet dialog](screenshots/11-mod-hotkeys-dialog.jpg)

- **Automatic Hotkey Parser**: Parses every `[Key*]` section in the entry INI, formats keys cleanly (e.g. `↑`, `CTRL + ↓`, `→`), and lets you click **Copy Hotkeys** in one click.
- **Cover Art & Metadata**: Mods imported from **Downloads & Queue** automatically inherit their GameBanana cover image and original URL; you can replace the cover, rename, change character group, or add notes anytime.
- **Safe Uninstall**: Uninstalls managed mods cleanly, and safely deletes legacy root `port.ini` files as single files without touching other game files.

---

## 4. Using the Downloads & Conversion Library (`PendingMods`)

| Pending Queue | Imported Archive |
| --- | --- |
| ![Pending Queue](screenshots/03-pending-queue.jpg) | ![Imported Archive](screenshots/04-imported-archive.jpg) |

- **Two-Tab Workflow**:
  - **Pending Queue**: Shows only mods that have not been imported into the game yet.
  - **Imported Archive**: Imported mods move here automatically so you can re-import later or click **Clear Archived Packages** to free disk space (installed DX12 mods in your game folder are never touched).
- **Auto-Delete Option**: Enable **Auto-delete PendingMods package after import** in **Settings & DX12** if you prefer not to keep original DX11 archives after importing.

---

## 5. `pbmm.exe` CLI & `--profile` Isolation Mode

### 5.1 `--profile` Isolated Profiles (Demos & Clean Testing)
Both the GUI and `pbmm.exe` support isolated profiles without touching your daily `settings.json` or `PendingMods`:

```powershell
# Launch an isolated demo profile (separate settings.json & PendingMods-demo)
ProjectBunnyModManager.exe --profile demo

# Reset the demo profile before startup for a fresh first-run state
ProjectBunnyModManager.exe --profile demo --reset-profile

# Also isolate the AI Skills directory for clean skill-install demos
ProjectBunnyModManager.exe --profile demo --reset-profile --isolated-skills

# Use the same profile from the CLI
pbmm --profile demo --isolated-skills status --json
```

### 5.2 `pbmm.exe` Command Cheat Sheet
All commands support `--json` output and standard exit codes:

| Task | Command Example |
| --- | --- |
| Health check & status | `pbmm status --json` |
| V4 preflight & one-click convert | `pbmm convert check <dx11.7z> --converter v4 --json`<br>`pbmm convert run <dx11.7z> --converter v4 --texture-compression off --install --enable --json` |
| stdio MCP Server | `pbmm mcp [--profile <name>]` (direct AI Agent integration without opening the GUI) |
| Mod diagnostics & corpus audit | `pbmm diagnose <modId> --json`<br>`pbmm corpus-audit <modsDir> --compare-v3-v4 --json` |
| Runtime `d3d12.dll` management | `pbmm runtime status\|install --online\|install --bundled\|uninstall --json` |
| Safe capture mode toggle | `pbmm capture-mode status\|on\|off --json` (add `--keep-mods` for advanced debugging) |
| Trigger native frame capture | `pbmm capture --json` / `pbmm capture --metadata --json` |
| Mod install / toggle / uninstall | `pbmm list --json`<br>`pbmm install <DX12.zip> --enable --source-url <url> --preview <jpg> --json`<br>`pbmm enable\|disable\|toggle\|uninstall <modId> --json` |
| Launch game & hot reload | `pbmm launch --json` (uses `-use-d3d12` by default; pass `--no-d3d12` to omit)<br>`pbmm reload --json` |
| GameBanana & Pending queue | `pbmm gb categories\|list\|search <query>\|detail <id>\|download <id> --json`<br>`pbmm pending list --status pending --json`<br>`pbmm pending mark <id> --status installed --output-zip <zip> --json` |
| AI Skill management | `pbmm skill list\|install-bundled\|install <zip/dir>\|export <name> <zip>\|uninstall <name> --json` |
| Config, Language & PATH | `pbmm config get\|set --game <dir> --pending-dir <dir> --texture-compression off\|balanced\|compact --lang System\|zh-CN\|en-US --proxy <url> --json`<br>`pbmm install-path --json` |

---

## 6. Troubleshooting & FAQ

### 6.1 Downloading `d3d12.dll`, updating profiles, or browsing GameBanana fails or is slow
- **Auto-detect System Proxy (Recommended)** is enabled by default under **Settings & DX12 → Proxy Mode** and hot-switches live when you toggle your system proxy/VPN. If you need a specific proxy port, switch to manual proxy (e.g. `http://127.0.0.1:7890`) and click **Save Settings**. For offline setups, use the bundled `runtime\d3d12.dll` inside the release package.

### 6.2 AI porting finishes, but auto-install fails with Access Denied
- This happens when your game is inside `Program Files` and the AI terminal runs without Administrator privileges. Grab the final DX12 `.zip` path from the AI's reply, then install and enable it directly inside the elevated Mod Manager (**Install DX12 ZIP** or drag & drop).

### 6.3 Game crashes (`0x887a002b`) when loading a map in Capture Mode
- Make sure you use **Safe Capture Mode** (`v1.1.0+`): all v3 mods must be suspended and `reserve_direct_draw_slots = 0` must be set before capturing. If the top banner warns that mods are still mounted in Capture Mode, click **Suspend Mods (Safe)** and restart the game. Remember to turn Capture Mode off when done.

### 6.4 Game still launches in DX11 or mods don't take effect
- Verify **Force DX12 (`-use-d3d12`)** is enabled in **Settings & DX12** and that the preview shows `ZenlessZoneZero.exe -use-d3d12` (single hyphen `-use-d3d12`, **not** `--use-d3d12`).

### 6.5 Toggling mods doesn't apply / when is a game restart needed?
- For normal mod toggles, check that the bottom-left status bar shows **Hot Reload Ready**, or press **`F10`** in-game.
- Profiling with **Restart-Free Live Probe (`Ctrl+Alt+F9`)** requires **no game restart**. Only the legacy cold-start **Capture Mode (`descriptor_native_palette_views = 0`)** requires restarting *Zenless Zone Zero* after toggling on or off.

### 6.6 Infinite "New version detected, please return to login screen" loop
- This is a *Zenless Zone Zero* client hotfix/CDN mismatch unrelated to the Mod Manager. Temporarily disable your system proxy/VPN or run the official HoYoPlay / miHoYo Launcher once to verify game updates.
