<div align="center">

<img src="./src/Cadence/Assets/Cadence.png" alt="Cadence Icon" width="84" />

# Cadence

*(formerly ConsoleMode Pro)*

**Give your Windows PC games smooth, console-like frame pacing — no extra apps or complicated setup required.**

[![Platform](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![Portable](https://img.shields.io/badge/Portable-No%20Installer%20Required-4CC9D8?style=flat-square)](https://github.com/SLVRHND-CMD/Cadence/releases/latest)
[![Engine](https://img.shields.io/badge/Works%20With-DX11%20%7C%20DX12%20%7C%20Vulkan%20%7C%20OpenGL-00599C?style=flat-square)](./native/Cadence.Hook)
[![Overlay](https://img.shields.io/badge/In--Game%20Menu-Controller%20%2B%20Keyboard-4CC9D8?style=flat-square)](./native/Cadence.Hook)
[![VRR](https://img.shields.io/badge/VRR-G--Sync%20%2B%20FreeSync-22C58B?style=flat-square)](./native/Cadence.Drivers)
[![License](https://img.shields.io/badge/License-MIT-22C58B?style=flat-square)](./LICENSE)

</div>

---

## What Does Cadence Do?

On a console, games lock smoothly to **30, 40, or 60 FPS** without jitter or micro-stutters. On PC, built-in frame limiters often stutter or feel uneven, and setting up third-party tools like RTSS takes work.

**Cadence** handles everything in one standalone, retro-minimalist dark utility:
- Picks the best refresh rate (or turns on **FreeSync / G-Sync**) on your target monitor or living-room TV while you play, then restores everything in reverse order when you quit.
- Locks your game to **60 FPS**, **40 FPS** (the sweet spot on 120Hz+ screens), **30 FPS**, or a **Custom FPS** with even, steady frame delivery.
- Gives you a clean **in-game quick menu** (`Alt + C` or `Guide + A` / `LB + RB + View`, plus 5 controller chord presets) and **controller-first launcher navigation** with Xbox and PlayStation (DualSense) glyphs.
- Keeps an eye on performance with **Stability Guard** (including dark offline **HTML** session reports), checks GitHub for **built-in 1-click updates**, and can optionally manage **AMD FSR 4 & OptiScaler** with automatic backups and file checks.

> **Important Note for Online Games:** Cadence is built for **single-player and offline games**. Because it injects a native graphics hook directly into a game to pace frames, **do not use it with online multiplayer games that use anti-cheat** (like Vanguard, Easy Anti-Cheat, BattlEye, or Ricochet). While Cadence scans game folders for common anti-cheat files and warns you, **no check can guarantee a game is safe to attach to**. For multiplayer/anti-cheat games, use [**ConsoleMode Lite**](https://github.com/SLVRHND-CMD/ConsoleMode) instead.

---

## See Cadence in Action

> *Visual preview mockups illustrating Cadence's Win2000 Dark Edition Control Center, in-game Dear ImGui overlay, and 3-stage native pacing pipeline.*

### Control Center
![Cadence Control Center Preview](./docs/media/cadence-control-center.png)
*Configure per-game FPS caps, Stability Guard diagnostics, and Couch PC display/HDR/audio targets from a single portable window.*

### In-Game Quick Menu & Frame-Time HUD
![Cadence In-Game Overlay Preview](./docs/media/cadence-ingame-overlay.png)
*Switch between 60 / 40 / 30 / Custom FPS, inspect live frame-time stability, and adjust timing modes from your couch without alt-tabbing.*

### How Cadence Works
![How Cadence Works Architecture Diagram](./docs/media/cadence-how-it-works.png)
*Seqlock-synchronized 256-byte shared-memory IPC feeds the native C++20 graphics hook and VRR driver helper, with crash- and reboot-safe reverse-order restoration on exit.*

---

## Quick Start (3 Easy Steps)

You don't need to install any coding tools, run an installer, or configure extra frame-limiter apps:

1. **Download:** Go to [**GitHub Releases (Latest)**](https://github.com/SLVRHND-CMD/Cadence/releases/latest) and grab the latest **`Cadence-vX.Y.Z-win-x64.zip`** *(for example, `Cadence-v1.7.0-win-x64.zip`)* — see what's new in [CHANGELOG.md](./CHANGELOG.md), and optionally download `SHA256SUMS.txt` to verify the download:
   ```powershell
   Get-FileHash .\Cadence-v1.7.0-win-x64.zip -Algorithm SHA256
   ```
   Compare the lowercase hash against the matching line in `SHA256SUMS.txt`.
2. **Unzip:** Extract the `.zip` into any folder on your PC and keep these three files together in the same folder:
   - `Cadence.exe`
   - `Cadence.Hook.x64.dll`
   - `Cadence.Drivers.x64.dll`
3. **Play:** Open `Cadence.exe`, click **+ Add Game** (it automatically discovers installed games across **Steam, Epic Games, GOG Galaxy, Xbox / PC Game Pass, and Playnite**!), pick **60**, **40**, **30**, or **Custom FPS**, and hit **▶ Launch Game** (or **Apply Now** if the game is already running).

> **Upgrading from v1.6.2 or earlier?** Because `v1.7.0` finishes renaming the companion native DLLs from `ConsoleModePro.*.x64.dll` to `Cadence.*.x64.dll`, please download and extract `Cadence-v1.7.0-win-x64.zip` **manually once**. Your saved game profiles, settings, recovery state, and downloaded OptiScaler / FSR 4 / DLSS files in `%AppData%\ConsoleModePro` (and existing `.cmpro.orig` backups in game folders) carry over automatically. After updating to `v1.7.0`, future in-app updates work normally again.

*Want early test builds before a release? Check the latest green run in [**GitHub Actions CI**](https://github.com/SLVRHND-CMD/Cadence/actions) and download the **`Cadence-win-x64`** artifact.*

---

## Key Features

### Console Motion & VRR Pacing Engine
- **Simple Presets & Custom FPS:** Choose **60 FPS**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, or **Custom (15–360 FPS)** — including smooth support for mid-range targets like **45 FPS**.
- **Works Across Modern Games:** Supports **DirectX 11, DirectX 12, Vulkan, and OpenGL** games out of the box.
- **GPU-Fence & Exact Fixed-Hz Pacing:** Matches DXGI `SyncInterval` on Fixed-Hz screens and aligns VRR LFC refresh-rate ceilings (e.g., selecting 120 Hz or 180 Hz when available for sub-48 FPS targets).
- **VRR-Safe Ceiling Cap & Frame Gen Coordination:** Optional controls keep frame rates safely inside your display's FreeSync/G-Sync range and coordinate pacing with Frame Generation setups (OptiScaler / native FG).
- **Auto-Apply & Reverse-Order Restore:** Optionally turns on automatically whenever you launch a game, and restores refresh rate, VRR, HDR, and audio state cleanly on exit, launch failure, or unexpected reboot.

### Multi-Storefront Game Discovery
- **5 Storefronts Automatically Scanned:** The **Add Game** dialog finds installed titles from **Steam**, **Epic Games**, **GOG Galaxy**, **Xbox / PC Game Pass**, and **Playnite** (with Steam taking priority on duplicates to preserve `steam://rungameid/` launching).
- **Safety Warnings Built In:** Flags common anti-cheat files and permanently blocks protected Windows system executables from injection.

### Couch PC & Living-Room Automation
- **Per-Game Target Display & Optional Primary Switch:** Choose a specific monitor or living-room TV per game, with an optional toggle to temporarily set it as the Windows primary display while the game runs *(all defaults remain safe no-ops on a single-monitor SDR desk setup; simultaneous independent refresh-rate control across multiple monitors is not supported)*.
- **Per-Game Windows HDR Auto-Toggle:** Set **Windows HDR** to **Unchanged (Default)**, **Force On**, or **Force Off** per game via Win32 DisplayConfig Advanced Color (automatically skipped on SDR displays).
- **Per-Game Audio Output Targeting:** Automatically switch the default Windows audio output endpoint (e.g., to your TV's HDMI audio or AVR) on launch and restore it on exit.
- **Controller-First Launcher UI:** Navigate the main Cadence window directly with an XInput controller (D-Pad/stick, confirm, back, pane switching, and quick launch) while the window is visible and active.
- **Xbox & PlayStation (DualSense) Glyphs:** Switch button prompts live between **Xbox** and **PlayStation (DualSense)** styles under **Advanced Settings → App Settings**.

### Simple In-Game Menu & FPS Bar
- **Open Quick Menu:** Press **`Alt + C`** on your keyboard *(customizable in **App Settings** to **`Alt + C`**, **`Alt + End`**, or **`Alt + F8`**)*, or **`Guide + A`** / **`LB + RB + View`** on your controller (with **5 customizable chord presets**), to change FPS targets or timing modes without leaving your game.
- **Hide or Show Anytime:** Press **`Alt + O`** to toggle the FPS bar on or off in-game.
- **Choose Your Style:** Pick **Compact Bar**, **Live Frame-Time Graph**, or **Hidden** per game under **Advanced Settings → Display & Sync**, or turn off the overlay globally under **Advanced Settings → App Settings**.

### Stability Guard & Session Reports
If a game stutters or can't hold your chosen FPS, **Stability Guard** tells you *why* in plain language:
- **Finds the Bottleneck:** Shows whether your GPU is overloaded, a single CPU core is maxed out, Windows Power Saver or a background app is interfering, or memory is spilling over — plus live **scanout jitter**, **judder count**, and **GPU wait** telemetry.
- **Boost Game CPU Priority:** Optional toggle that keeps your game on fast performance CPU cores (P-cores) and stops Windows from power-throttling it.
- **Smart Auto-Adjust FPS Target:** Optional toggle on 120Hz+ or FreeSync/G-Sync displays that filters shader-compilation/traversal spikes, smoothly steps down (`60 → 40 → 30 FPS`) when needed, and steps back up with hysteresis when headroom returns.
- **HTML, Markdown, Text & One-Click Copy Summary:** Click **Copy Summary** for a paste-ready issue summary, or **Export Report…** for a **self-contained dark `.html` report** (with collapsible technical details and inline SVG bars), Markdown (`.md`), or plain text (`.txt`). Reports include Cadence version, attach state, graphics API, FPS/sync settings, target display, and VRR/HDR/audio automation flags — without personal file paths, Windows usernames, or machine names. Enable **Hide top background process name in exported session reports** under **App Settings** to redact process names across every export format (including summary headlines and recommendations).
- **Portable Profile Import / Export:** Export or import game profiles as JSON under **App Settings** (machine-local paths and display/audio IDs are stripped automatically, and protected executables are blocked on import).

### Optional Upscaler Boost (AMD FSR 4, NVIDIA DLSS & OptiScaler)
Automatically shown on AMD and NVIDIA graphics cards (or toggleable for any GPU under **Advanced Settings → App Settings**):
- **One-Click AMD Download:** Pick your AMD GPU tier (**RX 6000**, **RX 7000**, **RDNA 2 iGPU**, or **RDNA 3 iGPU**) and click **Download OptiScaler & FSR 4 Files**. Cadence downloads the official GitHub releases, verifies checksums, and sets them up in `%AppData%\ConsoleModePro\Upscalers\`.
- **NVIDIA DLSS DLL Swapper & Pre-Apply Preview:** Detects installed `nvngx_dlss.dll`, `nvngx_dlssg.dll`, and `nvngx_dlssd.dll` versions inside your game folder, compares them against your local DLSS library folder, warns on downgrades, unknown versions, or incomplete DLL sets, and shows a pre-apply confirmation preview before swapping *(proprietary NVIDIA DLLs are never bundled with Cadence, and matching filenames do not prove game compatibility)*. Note that Intel hardware VRR (IGCL) is **not** implemented — Intel GPUs safely fall back to Fixed-Hz pacing.
- **Safe Backups, Boundary & Anti-Cheat Guards:** Backs up original game files (`.cmpro.orig`), rejects symlinks/junctions/unsafe paths inside the game folder, and blocks installation when common anti-cheat files are detected *(anti-cheat detection is heuristic and cannot guarantee safety)*.
- **Verify Files & Pre-Launch Check:** Click **Verify Files** anytime to check every managed DLL against its saved fingerprint. If a game update or Steam file check overwrote or removed a file — or if a newer version is in your library — Cadence flags it and offers a one-click **Repair / Re-apply Files** fix, while preserving your own `OptiScaler.ini` tweaks.
- **One-Click Restore:** Put the game folder back to its exact original state anytime with **Restore Original Files**.

---

## Cadence vs. ConsoleMode Lite

| Feature | **Cadence** *(this app)* | **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** |
| :--- | :--- | :--- |
| **Extra Software Needed** | **None** — everything is built in | Needs RTSS (+ optional Lossless Scaling) |
| **Best For** | **Single-player / offline games** | **Multiplayer / anti-cheat games** (no injection) |
| **In-Game Menu** | Built-in menu (`Alt + C` / controller) | Uses RTSS overlay |
| **FPS Targets** | 60 / 40 / 30 / Custom FPS | 60 / 40 / 30 / LSFG 3x |
| **Extras** | Stability Guard, HTML reports, FreeSync/G-Sync, HDR/audio/TV targeting, 5-storefront picker, optional FSR 4 manager | Lightweight tray profile switcher |

---

## Common Questions & Troubleshooting

Having an issue with the overlay, SmartScreen, game crashes, or recovery? See **[TROUBLESHOOTING.md](./TROUBLESHOOTING.md)**.

- **Do I have to reinstall OptiScaler when I update Cadence?**
  **No.** Updating `Cadence.exe` never deletes or touches files inside your game folders, and your settings and downloaded libraries are stored separately in `%AppData%\ConsoleModePro`. If OptiScaler stops loading after a game update or Steam *"Verify integrity of game files"*, click **Verify Files** in **AMD FSR 4 & Upscaler Boost** (or launch the game from Cadence) to check and repair them in one click.
- **Do I need to run Cadence as Administrator?**
  Usually **no**. Only right-click and choose *Run as administrator* if a specific game itself runs as Administrator.
- **Does it work with a second monitor or living-room TV?**
  **Yes, per game.** Under **Advanced Settings → Couch PC — Display, HDR & Audio**, you can pick a **Target display**, optionally switch it to the Windows primary display temporarily while the game runs, and restore everything automatically when the game closes. *(Simultaneous independent refresh-rate switching across multiple monitors at the same time is not supported.)*
- **Why did Windows SmartScreen or Defender show a warning?**
  Because Cadence is an independent free tool without a paid software-signing certificate, Windows can show an *"Unrecognized app"* pop-up on a brand-new release. As long as you downloaded the `.zip` from official [**GitHub Releases**](https://github.com/SLVRHND-CMD/Cadence/releases/latest) (and optionally verified it against `SHA256SUMS.txt`), click **More info → Run anyway** — and keep all extracted files together in a normal folder.

---

## Credits & Third-Party Ecosystem

External upscalers and shader overrides are **not included** inside **Cadence** releases — when you click download, the app fetches them directly from their official GitHub releases and verifies SHA-256 checksums:

- [**OptiScaler**](https://github.com/optiscaler/OptiScaler) & [**OptiScaler-BC250**](https://github.com/tuncer-scout24/OptiScaler-BC250) (GPL-3.0)
- [**zgauthier2000/fsr4-shader-performance-overrides**](https://github.com/zgauthier2000/fsr4-shader-performance-overrides) (`r2` / `4.1.2l` `amd_fidelityfx_upscaler_dx12.dll` overrides)
- [**Rayekkk/FSR4Injector**](https://github.com/Rayekkk/FSR4Injector) (deployment & rollback workflow reference)

See [NOTICE.md](./NOTICE.md) for full third-party license details (including Dear ImGui and MinHook).

---

## For Developers: Building from Source (Windows x64)

### Prerequisites
- **Windows 10 / 11 (x64)**
- **Visual Studio 2022** (Desktop development with C++ + CMake)
- **.NET 10 SDK (x64, LTS)**

### 1. Build & Test the Native C++20 Hook & Driver DLLs
```powershell
cmake -B build-native -A x64
cmake --build build-native --config Release
ctest --test-dir build-native -C Release --output-on-failure
```

### 2. Build, Test, or Publish a Self-Contained Bundle
```powershell
dotnet build Cadence.sln -c Release
dotnet test Cadence.sln -c Release

# Optional: publish self-contained Cadence.exe + DLLs into .\releases\
.\publish-release.ps1
```

See [spec.md](./spec.md) for technical architecture details and the project roadmap, and [docs/COMPATIBILITY_MATRIX.md](./docs/COMPATIBILITY_MATRIX.md) for the manual hardware validation checklist.

---

## License

Licensed under the [MIT License](./LICENSE).
