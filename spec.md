# Cadence — Technical Specification

## 1. Overview
**Cadence** *(formerly ConsoleMode Pro)* is a standalone, all-in-one x64 Windows desktop & native-hook engine that delivers console-grade **60 FPS (Performance)**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, and **Custom FPS** frame pacing with automatic display refresh-rate, VRR, HDR, and audio switching — **with zero external dependencies** (no RTSS, no Lossless Scaling required).

Built on the clean dark-mode UX and crash-safe display orchestration of **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)**, Cadence replaces external RTSS orchestration with its own native **C++20 graphics hook DLL** (`ConsoleModePro.Hook.x64.dll`), hardware VRR driver helper (`ConsoleModePro.Drivers.x64.dll`), shared-memory IPC, and high-precision frame pacer.

> **Display Scope:** Cadence supports **per-game target display selection** with an optional temporary Windows primary-display switch, **per-game Windows HDR Auto-Toggle** (via Win32 DisplayConfig Advanced Color, skipped safely on SDR displays), and **per-game default audio endpoint targeting**. All environment switches are applied in staged order before launch and restored in reverse order on exit, failure, or recovery. *(Simultaneous independent refresh-rate control across multiple monitors at the same time is not supported.)*

> **Anti-Cheat Notice:** Because Cadence injects a native graphics hook DLL into target game processes, it is designed for **single-player, offline, and non-anti-cheat PC games**. Heuristic anti-cheat folder scans are advisory only and never guarantee safety. For multiplayer games protected by kernel anti-cheat (Vanguard, EAC, BattlEye, Ricochet), use **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** instead.

> **Compatibility Surfaces:** Internal project namespaces, `%AppData%\ConsoleModePro`, native DLL filenames (`ConsoleModePro.Hook.x64.dll`, `ConsoleModePro.Drivers.x64.dll`), and the IPC mapping name (`Local\ConsoleModePro_IPC_v1`) are intentionally preserved across the Cadence rebrand so upgrades remain seamless.

---

## 2. Roadmap & Milestones

### Milestone 1 — Foundation & Native DX11/DX12 Frame Pacer *(Implemented)*
- Port Lite's clean WPF dark UI, system tray, crash-safe display recovery, and session state machine.
- Build **C++20 `ConsoleModePro.Hook.x64.dll`** with **DX11 + DX12** swapchain hooking via MinHook (`IDXGISwapChain::Present`, `Present1`, `ResizeBuffers`, `CreateSwapChain*`).
- Sub-millisecond **Hybrid Sleep + Spin-Wait Frame Pacer** with exact rational NTSC pacing (`5994/100`, `3996/100`, `2997/100`) and hitch-safe deadline recovery.
- Optional **DX11 Flip Model upgrade** (`DXGI_SWAP_EFFECT_FLIP_DISCARD` + `ALLOW_TEARING`) and waitable swapchain latency control.
- Lock-free **Shared-Memory IPC** (`Local\ConsoleModePro_IPC_v1`) between the WPF UI and injected hook DLL with live telemetry (detected graphics API, live FPS, frame time ms).
- Native x64 DLL injector service (`NativeEngineService`) + automated Windows CI (MSVC + .NET 10).

### Milestone 2 — In-Game Console UX, Hardware VRR & Multi-API Hooks *(Implemented — M2A / M2B / M2C)*
- **M2A (In-Game Overlay):** In-game **Dear ImGui Quick Access Overlay** rendered directly onto the game's swapchain across DX11, DX12, Vulkan, and OpenGL (controller chord + `Alt+C` menu, `Alt+O` bar toggle, global master off switch, and live frametime graph).
- **M2B (Hardware VRR Control):** Direct GPU driver integration (**NVIDIA NVAPI** for G-Sync and **AMD ADLX** for FreeSync) via `ConsoleModePro.Drivers.x64.dll` implementing `IVrrProvider` for automatic per-game VRR toggling and crash-safe restoration. *(Intel IGCL VRR is not yet implemented; per-game Windows HDR Auto-Toggle was added in v1.3.0.)*
- **M2C (Vulkan & OpenGL):** Expanded graphics API support to **Vulkan** (`vkQueuePresentKHR` + direct ICD entrypoints) and **OpenGL** (`wglSwapBuffers` / `wglDeleteContext`), with `PresentArbiter` protection against DXGI-interop double-pacing.

### Milestone 3 — Library Auto-Discovery, Console UX & Upscaler Ecosystem *(Implemented — M3A; expanded in v1.3.0)*
- Auto-discover installed Steam games (`libraryfolders.vdf` + `appmanifest_*.acf` + Unreal `-Win64-Shipping.exe` resolution + anti-cheat warnings) and launch via `steam://rungameid/<AppId>` *(expanded in v1.3.0 to 5 storefronts — see Milestone 5)*.
- Console-first WPF workspace with collapsible **Ready Check** pill, **Advanced Settings** drawer, nested **Recent Activity**, and GPU-aware **AMD FSR 4 / OptiScaler** management.
- Fast 350ms Toolhelp process detection with immediate launch attachment and automatic display/VRR restoration on exit.

### Milestone 4 — Stability Guard & Dynamic Automation *(Implemented — M4A)*
- **M4A — Stability Guard *(Implemented)*:**
  - Pre-sleep render work (`last_work_time_us`, `avg_work_time_us`), pacing headroom %, rolling `p99_frametime_us` / `1% low` FPS, budget overruns, hitches, and frame-time jitter measured directly inside `FramePacer::Pace()` and streamed through the 256-byte `CMP1` IPC block.
  - Real-time bottleneck diagnosis (`BottleneckAnalyzer` + `WindowsSystemTelemetryProvider`) identifying **GPU Budget Overrun**, **CPU Thread Bottleneck**, **Background CPU Interference** (process name), **VRAM / RAM Paging Hitches**, and **Power Saver / Pacing Jitter**, surfaced in both the WPF Control Center and the in-game Dear ImGui HUD/Quick Access menu.
  - Per-profile **Optimize CPU Scheduling** (`WindowsProcessOptimizer`: P-core affinity pinning on hybrid CPUs with 4-thread floor, `AboveNormal` priority boost, and Windows EcoQoS disable with clean restoration on exit).
  - Seamless **Smart Auto-Tiering** (`AutoTierController`) with hysteresis (`60 -> 40 -> 30` on 120Hz/VRR, `60 -> 30` on 60Hz) without mid-game monitor blanking, plus one-click Markdown/text diagnostic report export *(expanded with self-contained HTML reports in v1.3.0)*.

### Milestone 5 — Rebrand, Console Motion, Couch PC & Multi-Storefront (`v1.2.0` – `v1.3.1`, *Implemented*)
- **Rebrand, Theme, Auto-Updater & Hardening (`v1.2.0`, `v1.3.1`):**
  - Rebranded to **Cadence** (`Cadence.exe`) with a blended Win2000 Dark Edition `WindowChrome` theme, custom CRT pulse icon, SHA-256 verified built-in GitHub auto-updater (with immediate **Install & Restart** enablement fix in `v1.3.1`), current-user shared-memory ACLs, symlink/hash tamper checks, and fail-closed upscaler verification.
- **Console Motion & VRR Pacing (`v1.3.0`):**
  - Full **Custom FPS** support across VRR LFC ceiling alignment (e.g., 120 Hz / 180 Hz selection for sub-48 FPS targets) and exact Fixed-Hz DXGI `SyncInterval` matching.
  - **GPU-Fence Pacing**, **VRR-Safe Ceiling Cap**, **Frame Gen Coordination** flags, shader/traversal spike filtering, hysteresis step-up cooldowns, and live **scanout jitter / judder / GPU wait** telemetry.
- **Couch PC Experience (`v1.3.0`):**
  - Per-game **target display** selection with optional temporary primary-display switching, per-game **Windows HDR Auto-Toggle** (`Unchanged`, `Force On`, `Force Off`) with DisplayConfig Advanced Color polling readback, and per-game **audio endpoint targeting**.
  - Staged apply with reverse-order rollback on exit, launch failure, cancellation, or hook-attach failure; reboot recovery restores persistent Audio, HDR, and VRR states while skipping transient refresh-rate and primary-display switches.
  - **Controller-first main-window navigation** (XInput while visible, active, and not minimized), live **Xbox / PlayStation (DualSense)** glyph switching, and **5 overlay menu chord presets** (`Default`, `BumperBack`, `BumperStart`, `TriggerBack`, `GuideConfirm`).
- **Multi-Storefront Discovery & HTML Reports (`v1.3.0`):**
  - Automatic installed-game scanning across **Steam**, **Epic Games**, **GOG Galaxy**, **Xbox / PC Game Pass**, and **Playnite** (Steam wins on duplicate titles).
  - Self-contained offline dark **HTML** session reports (`BuildDiagnosticReportHtml`) with inline SVG progress bars, KPI cards, and system telemetry alongside Markdown/text export.

### Milestone 6 — NVIDIA DLSS Swapper, Hotkey Presets & Portability (`v1.5.0` — *Implemented*)
- **Overlay Keyboard Hotkey Presets:** Configurable `OverlayKeyboardHotkey` (`AltC = 0`, `AltEnd = 1`, `AltF8 = 2`) synced via the 256-byte IPC block at offset `208` inside the host config seqlock (`reserved` shrunk to 44 bytes at offset `212`).
- **NVIDIA DLSS DLL Swapper & GPU-Aware Upscaler UI:** Detects `nvngx_dlss.dll`, `nvngx_dlssg.dll`, and `nvngx_dlssd.dll` versions, auto-shows the upscaler drawer on AMD and NVIDIA GPUs, and swaps matching DLLs from a user-selected local library with `.cmpro.orig` backup, SHA-256 verification, anti-cheat blocking, and one-click restore (no proprietary NVIDIA DLLs bundled).
- **Plain-English OptiScaler Compatibility Verdict:** 3-tier banner (`LikelySupported`, `Unlikely`, `Blocked`) with guidance and a one-click link to OptiScaler's official wiki.
- **Profile Import / Export (`ProfilePortabilityService`):** Validated portable JSON import/export that strips machine-local paths/device IDs, clamps/sanitizes enums, preserves local paths on update, and rejects protected executables.
- **Session Report Privacy Toggle:** `RedactBackgroundProcessInReports` replaces `TopBackgroundProcessName` with `[Redacted]` in both HTML and Markdown exports.

### Milestone 7 — Reliability, Native Test Expansion, DLSS Preview & Diagnostics (`v1.5.1` – `v1.6.0`, *Code/Tests Implemented; Hardware Matrix In Progress*)
- **v1.5.1 Hardening:** Game-folder reparse-point/symlink/traversal boundary enforcement in `UpscalerManager`, dynamic overlay hotkey labels, and atomic schema-checked `ProfilePortabilityService` imports.
- **Native C++20 Test Expansion:** Platform-independent `IpcClient` (`include/consolemode/ipc_client.h`) with `AttachExternalBlock` test seam and enum/flag sanitization; 5 deterministic CTest targets (`frame_pacer_tests`, `swapchain_policy_tests`, `present_arbiter_tests`, `dx12_queue_registry_tests`, `ipc_client_tests`) wired into Windows & Linux CI.
- **NVIDIA DLSS Swapper UX:** Pre-apply change preview (`PreviewDlssSwap`) displaying installed vs. replacement DLL versions, backup actions, downgrade/unknown-version/incomplete-set warnings, compatibility disclaimers, and confirmation prompt before swapping.
- **Diagnostic Completeness & Privacy:** Enriched HTML (collapsible Technical Details), Markdown, plain-text, and one-click **Copy Summary** exports with Cadence version, distinct attach/session states (`BlockedExecutable`, `AttachFailed`, `HookLoadedNoTelemetry`, `GraphicsApiUnrecognized`, `ActiveTelemetry`, `SessionEnded`), FPS/sync settings, target display, and VRR/HDR/audio flags; redaction and path/host scrubbing tested across all 4 formats.
- **Hardware Validation Tracking:** Physical AMD/NVIDIA/Intel-fallback and DX11/DX12/Vulkan/OpenGL validation rows explicitly separated from CI coverage and tracked as **Not Yet Validated** in `docs/COMPATIBILITY_MATRIX.md` until dated hardware logs are recorded.

### Future / Exploratory *(Not Implemented)*
- **Intel IGCL** hardware VRR control.
- **ETW (Event Tracing for Windows)** zero-delay process interception before first swapchain creation.
- **Custom EDID / display timing synthesis.**

---

## 3. Architecture

```text
Cadence/
├── ConsoleModePro.sln
├── CMakeLists.txt                       # Builds native C++20 hook & driver DLLs + 5 C++ CTest targets
├── TROUBLESHOOTING.md                   # User-facing troubleshooting & recovery guide
├── docs/
│   ├── COMPATIBILITY_MATRIX.md          # Automated CI vs. physical hardware validation matrix & log
│   ├── media/                           # README visual mockups & architecture diagram
│   └── release-notes/                   # Detailed GitHub release notes (v1.1.0 – v1.6.0)
├── native/
│   ├── ConsoleModePro.Hook/
│   │   ├── include/consolemode/
│   │   │   ├── ipc_protocol.h           # Packed binary shared-memory IPC layout (C++ <-> C#)
│   │   │   ├── ipc_client.h             # Platform-independent IPC client & test seam
│   │   │   └── frame_pacer.h            # Sub-ms rational frame pacer & telemetry tracker
│   │   └── src/
│   │       ├── frame_pacer.cpp          # Platform-independent pacing & hitch recovery
│   │       ├── ipc_client.cpp           # Shared-memory IPC client (Windows MMF + external test seam)
│   │       ├── dxgi_hook.h/.cpp         # DX11 & DX12 IDXGISwapChain Present/Create hooks
│   │       ├── vulkan_hook.h/.cpp       # Vulkan vkQueuePresentKHR hooks
│   │       ├── opengl_hook.h/.cpp       # OpenGL wglSwapBuffers hooks
│   │       ├── overlay_renderer.cpp     # Dear ImGui HUD & Quick Access Menu
│   │       └── dllmain.cpp              # Hook bootstrap, timer resolution, clean unload
│   ├── ConsoleModePro.Drivers/          # Native NVAPI (G-Sync) & ADLX (FreeSync) VRR driver DLL
│   └── tests/                           # 5 C++20 CTest targets (frame_pacer, swapchain_policy, present_arbiter, dx12_queue_registry, ipc_client)
├── src/
│   ├── ConsoleModePro/                  # .NET 10 WPF x64 App (UI, Tray, Orchestrator, Injector)
│   │   ├── Assets/                      # Cadence.png & Cadence.ico
│   │   ├── Models/                      # AppConfig, GameProfile, CouchPcModels, RecoveryState
│   │   ├── Services/
│   │   │   ├── Interfaces/              # IDisplayService, INativeEngineService, IProcessWatcher, IVrrProvider, IConfigStore
│   │   │   ├── NativeIpcProtocol.cs     # StructLayout-matched C# mirror of ipc_protocol.h
│   │   │   ├── NativeEngineService.cs   # Shared-memory host + x64 DLL injector + telemetry reader
│   │   │   ├── DisplayService.cs        # Win32 EnumDisplaySettingsW + DisplayConfig (refresh, primary, HDR)
│   │   │   ├── ProcessWatcher.cs        # Running process monitor & window enumerator
│   │   │   ├── SessionOrchestrator.cs   # Crash-safe staged apply / reverse-order restore state machine
│   │   │   ├── StabilityGuardService.cs # Bottleneck diagnosis + HTML/Markdown report export
│   │   │   ├── ConfigStore.cs           # Atomic JSON config & recovery state in %AppData%\ConsoleModePro\
│   │   │   ├── UpdateService.cs         # GitHub release checker & SHA-256 verified updater
│   │   │   ├── StartupService.cs        # Windows HKCU Run startup registration
│   │   │   └── AppLogger.cs             # 7-day rotating diagnostic logger (%AppData%\ConsoleModePro\logs\)
│   │   └── UI/                          # Dark-mode WPF MainWindow, AddGameDialog, TrayManager, DarkTheme
│   └── ConsoleModePro.Tests/            # xUnit test suite (mocked hardware/injection interfaces)
└── .github/workflows/ci.yml             # Windows (MSVC + .NET 10) & Linux (C++ core tests) CI
```

---

## 4. Shared-Memory IPC Contract (`Local\ConsoleModePro_IPC_v1`)
The C# host owns the memory-mapped file (`ConsoleModeProIpcBlock`, 256 bytes, 8-byte aligned, magic `0x434D5031`) and writes configuration updates with an incrementing `ConfigSequence` counter. The injected C++ hook polls `ConfigSequence` on every `Present` call (zero locks, single atomic read) and publishes telemetry back (`HookedPid`, `GraphicsApi`, `LastFrameTimeUs`, `AvgFpsX100`, `HeartbeatMs`, Stability Guard metrics, and scanout telemetry).

---

## 5. Safety Guardrails
- **Protected Executable Blocklist:** `""`, `Global`, `Cadence.exe`, `ConsoleModePro.exe`, `ConsoleMode.exe`, `LosslessScaling.exe`, `explorer.exe`, `dwm.exe`, `csrss.exe`, `lsass.exe`, `winlogon.exe`, `services.exe` (case-insensitive and path-normalized) are permanently blocked from injection, `ProcessWatcher`, and UI dialogs.
- **Crash-Safe Environment Restoration:** `%AppData%\ConsoleModePro\recovery.json` is written atomically before any display, primary-monitor, HDR, audio, or VRR switch and verified on startup. Startup recovery validates OS boot session (`BootTimestampUtc`) and display identity (`DisplayDeviceName`): after a reboot, persistent Audio, HDR, and VRR states are restored while transient refresh-rate and primary-display switches are safely skipped.
- **Zero-Touch Tests:** All automated tests in `ConsoleModePro.Tests` mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
