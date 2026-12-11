# Project Bunny DX12 Mod Manager — User Guide

[简体中文](USER_GUIDE.md) | **English** · [← Back to README](../README.en.md)

This guide is written for **Zenless Zone Zero** DX12 players and mod porters. It walks through the complete workflow from **first-run `d3d12.dll` installation, deploying the AI Skill, downloading an original DX11 mod from GameBanana, safe frame capture + AI porting, to in-game verification and hotkey lookup**.

## Table of Contents

- [1. Prerequisites & First-Time Setup](#1-prerequisites--first-time-setup)
- [2. End-to-End Walkthrough: Download & AI-Port Your First DX12 Mod (Ellen Joe)](#2-end-to-end-walkthrough-download--ai-port-your-first-dx12-mod-ellen-joe)
- [3. Managing Installed DX12 Mods & Hotkey Cheat Sheet](#3-managing-installed-dx12-mods--hotkey-cheat-sheet)
- [4. Using the Downloads & Conversion Library (`PendingMods`)](#4-using-the-downloads--conversion-library-pendingmods)
- [5. `pbmm.exe` CLI & `--profile` Isolation Mode](#5-pbmmexe-cli--profile-isolation-mode)
- [6. Troubleshooting & FAQ](#6-troubleshooting--faq)

---

## 1. Prerequisites & First-Time Setup

### 1.1 System Requirements
- **OS**: Windows 10 / Windows 11 (64-bit)
- **Runtime**: [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- **Game**: Installed PC client of *Zenless Zone Zero* (containing `ZenlessZoneZero.exe`)
- **AI Coding Assistant (for automated DX11 → DX12 porting)**: Any agent supporting the `~/.agents/skills` specification (e.g. Antigravity, Codex, Claude Code)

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
   - > **Network Tip**: Online download fetches `d3d12.dll` from GitHub Releases. If your network needs a proxy, configure **Settings & DX12 → HTTP Proxy**, or install the offline `runtime\d3d12.dll` bundled inside the release ZIP.

### 1.3 Deploy the Built-in AI Skill (Required for AI Porting)
1. Open **AI Skills** from the left navigation rail.
2. Locate **`port-dx12-mods`** under Bundled Skills and click **Install to ~/.agents** to deploy the porting skill and DX12 PreSkin shaders to `%USERPROFILE%\.agents\skills\port-dx12-mods`.

![AI Skill Manager](screenshots/05-ai-skills.jpg)

3. In **Settings & DX12**, scroll to the bottom and click **Add to User PATH** so your AI agent can call `pbmm` from any terminal.

---

## 2. End-to-End Walkthrough: Download & AI-Port Your First DX12 Mod (Ellen Joe)

Below is a full real-world walkthrough porting an original GameBanana DX11 skin (`Ellen_Operation_Yum "With toggles!"`) into a DX12 v3 mod.

### Step 1: Browse & Download an Original Mod on GameBanana
1. Open **GameBanana** in the left rail. Use the character dropdown to filter by character (e.g. `Ellen Joe`), sort by Newest / Recently Updated / Most Liked / Most Downloaded / Most Viewed, or search by keyword.
2. Click any mod card to open the detail drawer, preview screenshots and notes, then click **Download to Queue** on the file you want (MD5 checksum and cover image are handled automatically):

![GameBanana detail drawer and download](screenshots/09-gb-detail-download.jpg)

> **NSFW Filter**: Cards tagged with content ratings are blurred by default. Click the cover inside the drawer to unblur temporarily, or toggle between `Blur / Hide / Show` using the top-right button or Settings.

### Step 2: Copy the AI Port Prompt & Send It to Your AI Assistant
1. Once the download completes, open **Downloads & Queue → Pending Queue**.
2. Click **Copy AI Port Prompt** and paste it directly into your AI assistant chat (the prompt includes the downloaded archive path, character name, GameBanana URL, and queue ID):

![Pending queue and Copy AI Port Prompt](screenshots/03-pending-queue.jpg)

3. Your AI assistant activates the `port-dx12-mods` skill and inspects the source archive (meshes, sub-parts, textures, toggle hotkeys, and 1-bone/4-bone skinning layout).

### Step 3: First Time Porting This Character → Enable Safe Capture Mode & Show the Character In-Game
If this is your **first time porting a skin for this character** (no local DX12 frame capture exists yet for the current game version), the AI will ask you to enter Capture Mode:

1. Open **Settings & DX12** and turn on the **Capture Mode** toggle (`v1.1.0+` automatically suspends all currently enabled mods and writes `descriptor_native_palette_views = 0`, `reserve_direct_draw_slots = 0`, and `hunting = 2` so v3 mods cannot crash the game or contaminate the capture).
2. Click **Launch Game** in the bottom-left panel (launches Zenless Zone Zero with `-use-d3d12` automatically):

![Enable Safe Capture Mode and launch game](screenshots/12-capture-mode-on.jpg)

3. Inside the game, open the **Agent Roster / Outfit Preview** screen and switch to your target character (e.g. Ellen Joe) so their **3D model is clearly visible on screen** (no need to press F8 manually):

![Character displayed in-game ready for capture](screenshots/13-ingame-capture-ellen.jpg)

4. Switch back to your AI assistant and tell it the character is on screen. The AI runs `pbmm capture` over the Named Pipe, matches geometry/buffers, ports skinning/materials/hotkeys, and builds the final DX12 v3 `.zip` package.

> **Tip**: You only need to capture each character **once per game version**. Future skins for the same character reuse the existing mapping profile with no recapture needed.

### Step 4: Import & Enable the Generated DX12 ZIP
- If your AI terminal has write access to the game folder, the AI runs `pbmm install <DX12.zip> --enable` automatically.
- **If your AI runs in a non-elevated terminal (cannot write to `Program Files`)**: No need to re-run porting — the AI has already built the final DX12 `.zip` and printed its path. Simply:
  1. Locate the generated DX12 `.zip`;
  2. Go to **Installed Mods** and click **Install DX12 ZIP** (or drag & drop the `.zip` onto the manager window), or click **Import DX12 ZIP** on the item in **Downloads & Queue**;
  3. Flip the mod's switch on the right to **Enabled**:

![Imported Ellen DX12 mod enabled](screenshots/14-imported-ellen-mod.jpg)

### Step 5: Exit Game → Turn Off Capture Mode → Relaunch & Verify
> **Recommended order**: Because `descriptor_native_palette_views` is a cold-start gate, **exit the game first**, turn off Capture Mode, then relaunch.

1. Close *Zenless Zone Zero*.
2. In **Settings & DX12** (or the top banner on **Installed Mods**), click **Exit Capture & Restore**:
   - Restores `descriptor_native_palette_views = 1`, `reserve_direct_draw_slots = 1`, and removes `[Hunting]`.
   - Smart-restores previously suspended mods for other characters (if a newly installed mod conflicts with an older mod for the same character, the new mod takes priority).
3. Click **Launch Game** in the bottom-left panel, switch to Ellen Joe, and enjoy the DX12 v3 skin plus live keyboard toggle hotkeys:

![Ellen DX12 v3 in-game result](screenshots/10-ingame-dx12-ellen.jpg)

---

## 3. Managing Installed DX12 Mods & Hotkey Cheat Sheet

![Installed DX12 Mods](screenshots/01-installed-mods.jpg)

### 3.1 Conflict Protection & Path Hygiene
- **Auto Mutual Exclusion**: Enabling a mod automatically detects and disables any other active mod for the same character, directory, or shared `TextureOverride` hash, preventing broken double-mounted models.
- **Backslash Normalization**: Forces Windows backslashes `\` inside `d3dx.ini` `[Include]` entries and auto-fixes legacy forward slashes `/` to prevent `failed to read resource`.
- **F10 Hot Reload**: In normal v3 mode, toggling mods while the game is running triggers an automatic hot reload over the Project Bunny Named Pipe; you can also click **Hot Reload (F10)** anytime.

### 3.2 Mod Details, Original Links & Hotkey Cheat Sheet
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
| Runtime `d3d12.dll` management | `pbmm runtime status\|install --online\|install --bundled\|uninstall --json` |
| Safe capture mode toggle | `pbmm capture-mode status\|on\|off --json` (add `--keep-mods` for advanced debugging) |
| Trigger native frame capture | `pbmm capture --json` / `pbmm capture --metadata --json` |
| Mod install / toggle / uninstall | `pbmm list --json`<br>`pbmm install <DX12.zip> --enable --source-url <url> --preview <jpg> --json`<br>`pbmm enable\|disable\|toggle\|uninstall <modId> --json` |
| Launch game & hot reload | `pbmm launch --json` (uses `-use-d3d12` by default; pass `--no-d3d12` to omit)<br>`pbmm reload --json` |
| GameBanana & Pending queue | `pbmm gb categories\|list\|search <query>\|detail <id>\|download <id> --json`<br>`pbmm pending list --status pending --json`<br>`pbmm pending mark <id> --status installed --output-zip <zip> --json` |
| AI Skill management | `pbmm skill list\|install-bundled\|install <zip/dir>\|export <name> <zip>\|uninstall <name> --json` |
| Config, Language & PATH | `pbmm config get\|set --game <dir> --pending-dir <dir> --lang System\|zh-CN\|en-US --proxy <url> --json`<br>`pbmm install-path --json` |

---

## 6. Troubleshooting & FAQ

### 6.1 Downloading `d3d12.dll` or browsing GameBanana fails or is slow
- `d3d12.dll` downloads from GitHub Releases and the mod browser queries GameBanana API v11. Set your local proxy in **Settings & DX12 → HTTP Proxy** (e.g. `http://127.0.0.1:7890`) and click **Save Settings**. For offline setups, use the bundled `runtime\d3d12.dll` inside the release package.

### 6.2 AI porting finishes, but auto-install fails with Access Denied
- This happens when your game is inside `Program Files` and the AI terminal runs without Administrator privileges. Grab the final DX12 `.zip` path from the AI's reply, then install and enable it directly inside the elevated Mod Manager (**Install DX12 ZIP** or drag & drop).

### 6.3 Game crashes (`0x887a002b`) when loading a map in Capture Mode
- Make sure you use **Safe Capture Mode** (`v1.1.0+`): all v3 mods must be suspended and `reserve_direct_draw_slots = 0` must be set before capturing. If the top banner warns that mods are still mounted in Capture Mode, click **Suspend Mods (Safe)** and restart the game. Remember to turn Capture Mode off when done.

### 6.4 Game still launches in DX11 or mods don't take effect
- Verify **Force DX12 (`-use-d3d12`)** is enabled in **Settings & DX12** and that the preview shows `ZenlessZoneZero.exe -use-d3d12` (single hyphen `-use-d3d12`, **not** `--use-d3d12`).

### 6.5 Toggling mods or Capture Mode doesn't apply in-game
- For normal mod toggles, check that the bottom-left status bar shows **Hot Reload Ready**, or press **`F10`** in-game.
- **Capture Mode (`descriptor_native_palette_views`) is a cold-start gate and cannot be switched via F10** — you must restart *Zenless Zone Zero* after turning it on or off.

### 6.6 Infinite "New version detected, please return to login screen" loop
- This is a *Zenless Zone Zero* client hotfix/CDN mismatch unrelated to the Mod Manager. Temporarily disable your system proxy/VPN or run the official HoYoPlay / miHoYo Launcher once to verify game updates.
