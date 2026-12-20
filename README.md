<div align="center">

<img src="./src/ConsoleModePro/Assets/Cadence.png" alt="Cadence Icon" width="84" />

# Cadence

*(formerly ConsoleMode Pro)*

**Give your Windows PC games smooth, console-like frame pacing — no extra apps or complicated setup required.**

[![Platform](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![Engine](https://img.shields.io/badge/Works%20With-DX11%20%7C%20DX12%20%7C%20Vulkan%20%7C%20OpenGL-00599C?style=flat-square)](./native/ConsoleModePro.Hook)
[![Overlay](https://img.shields.io/badge/In--Game%20Menu-Controller%20%2B%20Keyboard-4CC9D8?style=flat-square)](./native/ConsoleModePro.Hook)
[![VRR](https://img.shields.io/badge/VRR-G--Sync%20%2B%20FreeSync-22C58B?style=flat-square)](./native/ConsoleModePro.Drivers)
[![License](https://img.shields.io/badge/License-MIT-22C58B?style=flat-square)](./LICENSE)

</div>

---

## What Does Cadence Do?

On a console, games lock smoothly to **30, 40, or 60 FPS** without jitter or micro-stutters. On PC, built-in frame limiters often stutter or feel uneven, and setting up third-party tools like RTSS takes work.

**Cadence** handles everything in one standalone, retro-minimalist dark utility:
- Picks the best refresh rate (or turns on **FreeSync / G-Sync**) on your main monitor while you play, then puts it back when you quit.
- Locks your game to **60 FPS**, **40 FPS** (the sweet spot on 120Hz+ screens), **30 FPS**, or a **Custom FPS** with even, steady frame delivery.
- Gives you a clean **in-game quick menu** (`Alt + Insert` or `Guide + A` / `LB + RB + View`) so you can change FPS targets from your couch.
- Keeps an eye on performance with **Stability Guard**, checks GitHub for **built-in 1-click updates**, and can optionally manage **AMD FSR 4 & OptiScaler** with automatic backups and file checks.

> **Important Note for Online Games:** Cadence is built for **single-player and offline games**. Because it attaches directly to a game to pace frames, **do not use it with online multiplayer games that use anti-cheat** (like Vanguard, Easy Anti-Cheat, BattlEye, or Ricochet). For multiplayer/anti-cheat games, use [**ConsoleMode Lite**](https://github.com/SLVRHND-CMD/ConsoleMode) instead.

---

## Quick Start (3 Easy Steps)

You don't need to install any coding tools or extra frame-limiter apps:

1. **Download:** Grab **`Cadence-v1.2.0-win-x64.zip`** from [**GitHub Releases**](https://github.com/SLVRHND-CMD/ConsoleModePro/releases/latest) *(see what's new in [CHANGELOG.md](./CHANGELOG.md), and you can also download `SHA256SUMS.txt` if you want to verify the download)*.
2. **Unzip:** Extract the `.zip` into any folder on your PC and keep these three files together in the same folder:
   - `Cadence.exe`
   - `ConsoleModePro.Hook.x64.dll`
   - `ConsoleModePro.Drivers.x64.dll`
3. **Play:** Open `Cadence.exe`, click **+ Add Game** (it automatically finds your installed Steam games!), pick **60**, **40**, **30**, or **Custom FPS**, and hit **▶ Launch Game** (or **Apply Now** if the game is already running).

*Upgrading from ConsoleMode Pro v1.1.0? Just run `Cadence.exe` — all your saved game profiles, settings, and downloaded OptiScaler / FSR 4 files carry over automatically from `%AppData%\ConsoleModePro`, and future updates install right inside the app!*

*Want early test builds before a release? Check the latest green run in [**GitHub Actions CI**](https://github.com/SLVRHND-CMD/ConsoleModePro/actions) and download the **`Cadence-win-x64`** artifact.*

---

## Key Features

### Smooth Frame Rates & Automatic Monitor Switching
- **Simple Presets:** Choose **60 FPS**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, or **Custom (15–360 FPS)**.
- **Works Across Modern Games:** Supports **DirectX 11, DirectX 12, Vulkan, and OpenGL** games out of the box.
- **Auto-Apply & Auto-Restore:** Optionally turns on automatically whenever you launch a game, and switches your primary monitor's refresh rate and FreeSync/G-Sync back to normal when the game closes.
- **Steam Library Auto-Discovery:** Scans your Steam games automatically and launches them cleanly via `steam://rungameid/`.

### Simple In-Game Menu & FPS Bar
- **Open Quick Menu:** Press **`Alt + Insert`** on your keyboard, or **`Guide + A`** / **`LB + RB + View`** on your controller, to change FPS targets or timing modes without leaving your game *(if the Guide button opens Xbox Game Bar on your PC, use **`LB + RB + View`** instead)*.
- **Hide or Show Anytime:** Press **`Alt + O`** to toggle the FPS bar on or off in-game.
- **Choose Your Style:** Pick **Compact Bar**, **Live Frame-Time Graph**, or **Hidden** per game under **Advanced Settings → Display & Sync**, or turn off the overlay globally under **Advanced Settings → App Settings**.

### Stability Guard (New in v1.0.1)
If a game stutters or can't hold your chosen FPS, **Stability Guard** tells you *why* in plain language:
- **Finds the Bottleneck:** Shows whether your GPU is overloaded, a single CPU core is maxed out, Windows Power Saver or a background app is interfering, or memory is spilling over.
- **Boost Game CPU Priority:** Optional toggle that keeps your game on fast performance CPU cores (P-cores) and stops Windows from power-throttling it.
- **Auto-Adjust FPS Target:** Optional toggle on 120Hz+ or FreeSync/G-Sync displays that smoothly steps down (`60 → 40 → 30 FPS`) if your GPU can't keep up, or lets you apply the recommended FPS in one click (in-app or from the in-game menu).
- **Export Report:** Save a clean summary file of your session to share when troubleshooting.

### Optional AMD FSR 4 & OptiScaler Boost (with Verify Files — New in v1.0.1)
Automatically shown on AMD graphics cards (or toggleable for any GPU under **Advanced Settings → App Settings**):
- **One-Click Download:** Pick your AMD GPU tier (**RX 6000**, **RX 7000**, **RDNA 2 iGPU**, or **RDNA 3 iGPU**) and click **Download OptiScaler & FSR 4 Files**. ConsoleMode Pro downloads the official GitHub releases, verifies checksums, and sets them up in `%AppData%\ConsoleModePro\Upscalers\`.
- **Safe Backups & Anti-Cheat Guard:** Backs up original game files (`.cmpro.orig`) and blocks installation automatically if anti-cheat files are found in the game folder.
- **Verify Files & Pre-Launch Check:** Click **Verify Files** anytime to check every installed file (`dxgi.dll`, `OptiScaler.ini`, `amd_fidelityfx_upscaler_dx12.dll`) against its saved fingerprint. If a game update or Steam file check overwrote or removed a file — or if a newer version is in your library — ConsoleMode Pro flags it and offers a one-click **Repair / Re-apply Files** fix (including a quick check before launching the game), while preserving your own `OptiScaler.ini` tweaks.
- **One-Click Restore:** Put the game folder back to its exact original state anytime with **Restore Original Files**.

---

## ConsoleMode Pro vs. ConsoleMode Lite

| Feature | **ConsoleMode Pro** *(this app)* | **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** |
| :--- | :--- | :--- |
| **Extra Software Needed** | **None** — everything is built in | Needs RTSS (+ optional Lossless Scaling) |
| **Best For** | **Single-player / offline games** | **Multiplayer / anti-cheat games** (no injection) |
| **In-Game Menu** | Built-in menu (`Alt + Insert` / controller) | Uses RTSS overlay |
| **FPS Targets** | 60 / 40 / 30 / Custom FPS | 60 / 40 / 30 / LSFG 3x |
| **Extras** | Stability Guard, FreeSync/G-Sync control, Steam picker, optional FSR 4 manager | Lightweight tray profile switcher |

---

## Common Questions (FAQ)

- **Do I have to reinstall OptiScaler when I update ConsoleMode Pro?**
  **No.** Updating `ConsoleModePro.exe` never deletes or touches files inside your game folders, and your settings and downloaded libraries are stored separately in `%AppData%\ConsoleModePro`. If you ever notice OptiScaler stopped loading after playing again, it's usually because a **game update** or **Steam "Verify integrity of game files"** overwrote `dxgi.dll` or `amd_fidelityfx_upscaler_dx12.dll`. Click **Verify Files** in the **AMD FSR 4 & Upscaler Boost** section (or launch the game from ConsoleMode Pro) to check and repair them in one click.
- **Do I need to run ConsoleMode Pro as Administrator?**
  Usually **no**. Only right-click and choose *Run as administrator* if a specific game itself runs as Administrator.
- **Does it switch refresh rates on a second monitor?**
  Automatic refresh-rate switching currently targets your **Windows primary monitor**.
- **Why did Windows SmartScreen or Defender show a warning?**
  Because ConsoleMode Pro is an independent free tool without a paid software-signing certificate, Windows can show an *"Unrecognized app"* pop-up on a brand-new release. As long as you downloaded the `.zip` from official [**GitHub Releases**](https://github.com/SLVRHND-CMD/ConsoleModePro/releases/latest) (and optionally verified it against `SHA256SUMS.txt`), click **More info → Run anyway** — and keep all extracted files together in a normal folder.

---

## Credits & Third-Party Ecosystem

External upscalers and shader overrides are **not included** inside `ConsoleModePro` releases — when you click download, the app fetches them directly from their official GitHub releases and verifies SHA-256 checksums:

- [**OptiScaler**](https://github.com/optiscaler/OptiScaler) & [**OptiScaler-BC250**](https://github.com/tuncer-scout24/OptiScaler-BC250) (GPL-3.0)
- [**zgauthier2000/fsr4-shader-performance-overrides**](https://github.com/zgauthier2000/fsr4-shader-performance-overrides) (`r2` / `4.1.2l` `amd_fidelityfx_upscaler_dx12.dll` overrides)
- [**Rayekkk/FSR4Injector**](https://github.com/Rayekkk/FSR4Injector) (deployment & rollback workflow reference)

See [NOTICE.md](./NOTICE.md) for full third-party license details (including Dear ImGui and MinHook).

---

## For Developers: Building from Source (Windows x64)

### Prerequisites
- **Windows 10 / 11 (x64)**
- **Visual Studio 2022** (Desktop development with C++ + CMake)
- **.NET 10 SDK (x64)**

### 1. Build & Test the Native C++20 Hook & Driver DLLs
```powershell
cmake -B build-native -A x64
cmake --build build-native --config Release
ctest --test-dir build-native -C Release --output-on-failure
```

### 2. Build, Test, or Publish a Self-Contained Bundle
```powershell
dotnet build ConsoleModePro.sln -c Release
dotnet test ConsoleModePro.sln -c Release

# Optional: publish self-contained ConsoleModePro.exe + DLLs into .\releases\
.\publish-release.ps1
```

See [spec.md](./spec.md) for technical architecture details and the project roadmap.

---

## License

Licensed under the [MIT License](./LICENSE).
