<div align="center">

# ConsoleMode Pro

**Standalone, all-in-one console-grade frame pacing, display orchestration, and native graphics hook engine (DX11 / DX12 / Vulkan / OpenGL) for Windows PC gaming — zero RTSS required.**

[![Platform](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![Engine](https://img.shields.io/badge/Engine-C%2B%2B20%20DX11%20%7C%20DX12%20%7C%20Vulkan%20%7C%20OpenGL-00599C?style=flat-square&logo=cplusplus)](./native/ConsoleModePro.Hook)
[![Overlay](https://img.shields.io/badge/Overlay-Dear%20ImGui%20HUD%20%2B%20Menu-8B5CF6?style=flat-square)](./native/ConsoleModePro.Hook)
[![VRR](https://img.shields.io/badge/VRR-NVAPI%20%2B%20ADLX-10B981?style=flat-square)](./native/ConsoleModePro.Drivers)
[![UI](https://img.shields.io/badge/UI-.NET%208.0%20WPF-512BD4?style=flat-square&logo=dotnet)](./src/ConsoleModePro)
[![License](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](./LICENSE)

</div>

---

### ConsoleMode Pro vs. ConsoleMode Lite

| Feature | **ConsoleMode Pro** *(this repo)* | **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** |
| :--- | :--- | :--- |
| **External Dependencies** | **None** — built-in native C++20 hook & driver DLLs | Requires RTSS (+ optional Lossless Scaling) |
| **Frame Pacing** | In-process DX11 / DX12 / Vulkan / OpenGL present hooks + sub-ms pacer | Orchestrates `RTSSHooks64.dll` |
| **Swapchain Upgrades** | DX11 Flip Model (`FLIP_DISCARD` + `ALLOW_TEARING` + waitable object) | None |
| **In-Game Overlay** | Built-in Dear ImGui Quick Access menu + HUD across DX11, DX12, Vulkan & OpenGL (`Alt+Insert` menu, `Alt+O` bar toggle, global off switch) | External RTSS OSD |
| **Hardware VRR** | Direct NVIDIA NVAPI & AMD ADLX G-Sync / FreeSync control | Manual / OS default |
| **Control Center & Launch** | Auto-detected Steam library picker (`steam://rungameid/`), collapsible Ready Check & Advanced drawer, per-game profiles | Profile selector + tray app |
| **Custom FPS Targets** | 60 / 40 / 30 / **Custom FPS** + exact NTSC rational pacing | 60 / 40 / 30 / LSFG 3x |
| **Anti-Cheat / Multiplayer** | **Single-player / offline focused** (uses DLL injection) | **Anti-cheat safe** (zero injection) |

---

## Implemented Capabilities

- **Desktop Control Center (`ConsoleModePro.exe`):** Clean, console-first dark UI (`60 / 40 / 30 / Custom FPS` + Auto-Apply + Overlay toggles upfront, with **Ready Check**, **Display & Sync**, **App Settings**, and **Recent Activity** tucked into collapsible drawers). Includes built-in **Steam Library auto-discovery** (`steam://rungameid/` launch support + smart Unreal `-Win64-Shipping.exe` matching), fast 350ms Toolhelp process detection with automatic primary-display Hz/VRR restore on exit, and real-time FPS/frametime/API telemetry.
- **M1 / M1.5 — Native C++20 DX11 & DX12 Hook (`ConsoleModePro.Hook.x64.dll`):** Hooks `IDXGISwapChain::Present`, `Present1`, `ResizeBuffers`, and swapchain creation via MinHook, with optional DX11 Flip Model upgrade (on early attach; Windows 11 handles windowed DX11 Flip Model natively), sub-millisecond hybrid/waitable/busy-wait pacing, and exact NTSC rational targets (`5994/100`, `3996/100`, `2997/100`).
- **M2A — In-Game Quick Access Overlay:** Dear ImGui overlay rendered directly in DX11, DX12, Vulkan, and OpenGL games (compact bar / live graph / hidden startup options, `Alt+O` show/hide toggle, global master off switch, and live FPS/pacing menu via `Alt+Insert`, `Guide+A`, or `LB+RB+Back`).
- **M2B — Hardware VRR Driver Control (`ConsoleModePro.Drivers.x64.dll`):** Direct NVIDIA G-Sync (NVAPI) and AMD FreeSync (ADLX v2.0) driver interrogation and crash-safe state toggling/restoration.
- **M2C — Vulkan & OpenGL Hook Support:** Non-intrusive late-load hooks for `vulkan-1.dll` (+ direct ICD driver entrypoints) and `opengl32.dll` (`wglSwapBuffers` / `wglDeleteContext`), plus `PresentArbiter` protection against DXGI-interop double-pacing.
- **M3A — FSR 4 & Upscaler Boost Manager (Optional, AMD GPUs):** Auto-shown on AMD GPUs (or via **Advanced Settings → App Settings**), providing anti-cheat-aware deployment, `.cmpro.orig` backup, and SHA-256 one-click restore for **OptiScaler** (`dxgi.dll`) and **RX 6000 FSR 4 shader overrides** (`amd_fidelityfx_upscaler_dx12.dll`).
- **M4A — Stability Guard & Live Bottleneck Diagnostics:** Measures true pre-sleep CPU+GPU render work, headroom %, rolling **1% low FPS**, and hitch/jitter telemetry inside the native hook, correlates spikes against per-thread CPU saturation, GPU/VRAM load, RAM paging, Windows Power Saver, and background CPU hogs, and provides per-game **P-core + AboveNormal + EcoQoS CPU scheduling optimization**, seamless **Smart Auto-Tiering** (`60 → 40 → 30` on 120Hz/VRR), in-game HUD/Quick Menu diagnosis & one-click recommended FPS apply, and Markdown diagnostic report export.

> **Scope & Compatibility Notes:**
> - **Primary Display Switching:** Automatic display refresh-rate switching currently targets your **Windows primary monitor** (multi-monitor per-display switching is not currently supported).
> - **Single-Player / Non-Anti-Cheat Focus:** Because ConsoleMode Pro injects a native graphics hook DLL into target games, it is intended for **single-player, offline, and non-anti-cheat PC games**. For multiplayer games protected by kernel anti-cheat (Vanguard, EAC, BattlEye, Ricochet), use [**ConsoleMode Lite**](https://github.com/SLVRHND-CMD/ConsoleMode).

See [spec.md](./spec.md) for the full roadmap (including M4A Stability Guard and remaining exploratory M4B items).

---

## Download & Run (Windows x64)

Self-contained Windows bundles require no `.NET 8 SDK` or `Visual Studio 2022` to run:

1. Download **`ConsoleModePro-v1.0.1-win-x64.zip`** (and optionally `SHA256SUMS.txt` to verify integrity) from [**GitHub Releases**](https://github.com/SLVRHND-CMD/ConsoleModePro/releases/latest).
2. Extract the `.zip` into any folder and keep these three files together:
   - `ConsoleModePro.exe`
   - `ConsoleModePro.Hook.x64.dll`
   - `ConsoleModePro.Drivers.x64.dll`
3. Run `ConsoleModePro.exe` (use *Run as administrator* only if a specific game itself runs elevated), check **Ready Check**, add your game profile, and click **Launch Game** or **Apply Now**.

*Want unreleased development builds? Open the [**GitHub Actions CI**](https://github.com/SLVRHND-CMD/ConsoleModePro/actions) tab, select the latest green **`CI`** run on `main`, and download the **`ConsoleModePro-win-x64`** artifact.*

---

## In-Game Overlay Controls & Customization

- **Quick Access Menu (`Alt + Insert` or `Guide + A` / `LB + RB + View`)**: Adjust target FPS lock, swap pacing modes, or click **Hide Overlay (Alt+O)** directly inside your game.
- **Instant Show / Hide Hotkey (`Alt + O`)**: Toggles the in-game FPS bar on or off at any time without opening the menu.
- **Starting Bar Style (Per Game)**: Choose **Compact Bar**, **Live Frame-Time Graph**, or **Hidden (Press Alt+O to show)** under **Advanced Settings → Display & Sync**.
- **Global Off Switch**: Uncheck **Enable in-game overlay for all games** under **Advanced Settings → App Settings** to disable the overlay completely across all games.

---

## FSR 4 & Upscaler Boost (Optional — AMD RX 6000 / RX 7000 / RDNA)

Automatically visible on AMD GPUs (and toggleable for any GPU under **Advanced Settings → App Settings**). Choose your AMD GPU tier (**RX 6000**, **RX 7000**, **RDNA 2 iGPU**, or **RDNA 3 iGPU**) and click **Download OptiScaler & FSR 4 Files** — ConsoleMode Pro automatically fetches the official upstream releases from GitHub, verifies SHA-256 checksums, unpacks them into `%AppData%\ConsoleModePro\Upscalers\`, and wires them up for you (or you can still browse manual folders).

- Safely deploys `dxgi.dll` + default `OptiScaler.ini` and `amd_fidelityfx_upscaler_dx12.dll` (`exact`, `lossy`, `4.1.2l-exact`, and `4.1.2l-lossy`) into single-player game folders (while automatically detecting read-only Windows `System32\amdxcffx64.dll` FSR 4 driver readiness).
- Automatically blocks deployment if common online anti-cheat files/folders are detected.
- Saves `.cmpro.orig` backups and a SHA-256 `.consolemode-upscaler-manifest.json` so **Restore Original Files** puts the game directory back cleanly in one click.

---

## Credits & Third-Party Ecosystem

External community upscalers and shader overrides are **not bundled** inside `ConsoleModePro` releases (the app downloads them on demand from upstream GitHub releases with SHA-256 verification, or uses local folders you select):

- [**OptiScaler**](https://github.com/optiscaler/OptiScaler) & [**OptiScaler-BC250**](https://github.com/tuncer-scout24/OptiScaler-BC250) (GPL-3.0)
- [**zgauthier2000/fsr4-shader-performance-overrides**](https://github.com/zgauthier2000/fsr4-shader-performance-overrides) (`r2` / `4.1.2l` `amd_fidelityfx_upscaler_dx12.dll` overrides)
- [**Rayekkk/FSR4Injector**](https://github.com/Rayekkk/FSR4Injector) (deployment & rollback workflow reference)

See [NOTICE.md](./NOTICE.md) for complete third-party license details (including Dear ImGui and MinHook).

---

## Building from Source (Windows x64)

### Prerequisites
- **Windows 10 / 11 (x64)**
- **Visual Studio 2022** (Desktop development with C++ + CMake)
- **.NET 8 SDK (x64)**

### 1. Build the Native C++20 Hook & Driver DLLs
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

The build copies `ConsoleModePro.Hook.x64.dll` and `ConsoleModePro.Drivers.x64.dll` alongside `ConsoleModePro.exe` so the app can inject and pace DX11/DX12/Vulkan/OpenGL games and toggle hardware VRR out of the box.

---

## License

Licensed under the [MIT License](./LICENSE).

