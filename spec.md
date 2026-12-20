# Cadence — Technical Specification

## 1. Overview
**Cadence** *(formerly ConsoleMode Pro)* is a standalone, all-in-one x64 Windows desktop & native-hook engine that delivers console-grade **60 FPS (Performance)**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, and **Custom FPS** frame pacing with automatic **primary-display** refresh-rate switching — **with zero external dependencies** (no RTSS, no Lossless Scaling required).

Built on the clean dark-mode UX and crash-safe display orchestration of **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)**, Cadence replaces external RTSS orchestration with its own native **C++20 graphics hook DLL** (`ConsoleModePro.Hook.x64.dll`), hardware VRR driver helper (`ConsoleModePro.Drivers.x64.dll`), shared-memory IPC, and high-precision frame pacer.

> **Display Scope:** Automatic display refresh-rate switching currently targets the **Windows primary display** (multi-monitor per-display switching is not currently supported).

> **Anti-Cheat Notice:** Because Cadence injects a native graphics hook DLL into target game processes, it is designed for **single-player, offline, and non-anti-cheat PC games**. For multiplayer games protected by kernel anti-cheat (Vanguard, EAC, BattlEye, Ricochet), use **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** instead.

---

## 2. Roadmap & Milestones

### Milestone 1 — Foundation & Native DX11/DX12 Frame Pacer *(Implemented)*
- Port Lite's clean WPF dark UI, system tray, crash-safe primary-display recovery, and session state machine.
- Build **C++20 `ConsoleModePro.Hook.x64.dll`** with **DX11 + DX12** swapchain hooking via MinHook (`IDXGISwapChain::Present`, `Present1`, `ResizeBuffers`, `CreateSwapChain*`).
- Sub-millisecond **Hybrid Sleep + Spin-Wait Frame Pacer** with exact rational NTSC pacing (`5994/100`, `3996/100`, `2997/100`) and hitch-safe deadline recovery.
- Optional **DX11 Flip Model upgrade** (`DXGI_SWAP_EFFECT_FLIP_DISCARD` + `ALLOW_TEARING`) and waitable swapchain latency control.
- Lock-free **Shared-Memory IPC** (`Local\ConsoleModePro_IPC_v1`) between the WPF UI and injected hook DLL with live telemetry (detected graphics API, live FPS, frame time ms).
- Native x64 DLL injector service (`NativeEngineService`) + automated Windows CI (MSVC + .NET 8).

### Milestone 2 — In-Game Console UX, Hardware VRR & Multi-API Hooks *(Implemented — M2A / M2B / M2C)*
- **M2A (In-Game Overlay):** In-game **Dear ImGui Quick Access Overlay** rendered directly onto the game's swapchain across DX11, DX12, Vulkan, and OpenGL (controller chord + `Alt+Insert` menu, `Alt+O` bar toggle, global master off switch, and live frametime graph).
- **M2B (Hardware VRR Control):** Direct GPU driver integration (**NVIDIA NVAPI** for G-Sync and **AMD ADLX** for FreeSync) via `ConsoleModePro.Drivers.x64.dll` implementing `IVrrProvider` for automatic per-game VRR toggling and crash-safe restoration. *(Intel IGCL and automatic HDR control are not implemented.)*
- **M2C (Vulkan & OpenGL):** Expanded graphics API support to **Vulkan** (`vkQueuePresentKHR` + direct ICD entrypoints) and **OpenGL** (`wglSwapBuffers` / `wglDeleteContext`), with `PresentArbiter` protection against DXGI-interop double-pacing.

### Milestone 3 — Steam Library Auto-Discovery, Console UX & Upscaler Ecosystem *(Implemented — M3A)*
- Auto-discover installed Steam games (`libraryfolders.vdf` + `appmanifest_*.acf` + Unreal `-Win64-Shipping.exe` resolution + anti-cheat warnings) and launch via `steam://rungameid/<AppId>`.
- Console-first WPF workspace with collapsible **Ready Check** pill, **Advanced Settings** drawer, nested **Recent Activity**, and GPU-aware **AMD FSR 4 / OptiScaler** management.
- Fast 350ms Toolhelp process detection with immediate launch attachment and automatic primary-display Hz/VRR restoration on exit.

### Milestone 4 — Stability Guard & Dynamic Automation *(M4A Implemented; M4B Future)*
- **M4A — Stability Guard *(Implemented)*:**
  - Pre-sleep render work (`last_work_time_us`, `avg_work_time_us`), pacing headroom %, rolling `p99_frametime_us` / `1% low` FPS, budget overruns, hitches, and frame-time jitter measured directly inside `FramePacer::Pace()` and streamed through the 256-byte `CMP1` IPC block.
  - Real-time bottleneck diagnosis (`BottleneckAnalyzer` + `WindowsSystemTelemetryProvider`) identifying **GPU Budget Overrun**, **CPU Thread Bottleneck**, **Background CPU Interference** (process name), **VRAM / RAM Paging Hitches**, and **Power Saver / Pacing Jitter**, surfaced in both the WPF Control Center and the in-game Dear ImGui HUD/Quick Access menu.
  - Per-profile **Optimize CPU Scheduling** (`WindowsProcessOptimizer`: P-core affinity pinning on hybrid CPUs with 4-thread floor, `AboveNormal` priority boost, and Windows EcoQoS disable with clean restoration on exit).
  - Seamless **Smart Auto-Tiering** (`AutoTierController`) with hysteresis (`60 -> 40 -> 30` on 120Hz/VRR, `60 -> 30` on 60Hz) without mid-game monitor blanking, plus one-click Markdown diagnostic report export.
- **M4B — Remaining Future / Exploratory:**
  - ETW (Event Tracing for Windows) zero-delay process interception before first swapchain creation.
  - Custom EDID / display timing synthesis.

---

## 3. Architecture

```text
Cadence/
├── ConsoleModePro.sln
├── CMakeLists.txt                       # Builds native C++20 hook & driver DLLs + C++ unit tests
├── native/
│   ├── ConsoleModePro.Hook/
│   │   ├── include/consolemode/
│   │   │   ├── ipc_protocol.h           # Packed binary shared-memory IPC layout (C++ <-> C#)
│   │   │   └── frame_pacer.h            # Sub-ms rational frame pacer & telemetry tracker
│   │   └── src/
│   │       ├── frame_pacer.cpp          # Platform-independent pacing & hitch recovery
│   │       ├── ipc_client.h/.cpp        # Windows Memory-Mapped File IPC client
│   │       ├── dxgi_hook.h/.cpp         # DX11 & DX12 IDXGISwapChain Present/Create hooks
│   │       └── dllmain.cpp              # Hook bootstrap, timer resolution, clean unload
│   ├── ConsoleModePro.Drivers/          # Native NVAPI (G-Sync) & ADLX (FreeSync) VRR driver DLL
│   └── tests/
│       └── frame_pacer_tests.cpp        # C++20 unit tests (CTest, runs on Windows & Linux)
├── src/
│   ├── ConsoleModePro/                  # .NET 10 WPF x64 App (UI, Tray, Orchestrator, Injector)
│   │   ├── Models/                      # AppConfig, GameProfile, DisplayCapabilities, RecoveryState
│   │   ├── Services/
│   │   │   ├── Interfaces/              # IDisplayService, INativeEngineService, IProcessWatcher, IVrrProvider, IConfigStore
│   │   │   ├── NativeIpcProtocol.cs     # StructLayout-matched C# mirror of ipc_protocol.h
│   │   │   ├── NativeEngineService.cs   # Shared-memory host + x64 DLL injector + telemetry reader
│   │   │   ├── DisplayService.cs        # Win32 EnumDisplaySettingsW + QueryDisplayConfig (primary display)
│   │   │   ├── ProcessWatcher.cs        # Running process monitor & window enumerator
│   │   │   ├── SessionOrchestrator.cs   # Crash-safe Idle / ActiveAuto / ActiveManual state machine
│   │   │   ├── ConfigStore.cs           # Atomic JSON config & recovery state in %AppData%\ConsoleModePro\
│   │   │   ├── StartupService.cs        # Windows HKCU Run startup registration
│   │   │   └── AppLogger.cs             # 7-day rotating diagnostic logger
│   │   └── UI/                          # Dark-mode WPF MainWindow, AddGameDialog, TrayManager, DarkTheme
│   └── ConsoleModePro.Tests/            # xUnit test suite (mocked hardware/injection interfaces)
└── .github/workflows/ci.yml             # Windows (MSVC + .NET 10) & Linux (C++ core tests) CI
```

---

## 4. Shared-Memory IPC Contract (`Local\ConsoleModePro_IPC_v1`)
The C# host owns the memory-mapped file (`ConsoleModeProIpcBlock`, 256 bytes, 8-byte aligned) and writes configuration updates with an incrementing `ConfigSequence` counter. The injected C++ hook polls `ConfigSequence` on every `Present` call (zero locks, single atomic read) and publishes telemetry back (`HookedPid`, `GraphicsApi`, `LastFrameTimeUs`, `AvgFpsX100`, `HeartbeatMs`).

---

## 5. Safety Guardrails
- **Protected Executable Blocklist:** `""`, `Global`, `Cadence.exe`, `ConsoleModePro.exe`, `ConsoleMode.exe`, `LosslessScaling.exe`, `explorer.exe`, `dwm.exe`, `csrss.exe`, `lsass.exe`, `winlogon.exe`, `services.exe` (case-insensitive and path-normalized) are permanently blocked from injection, `ProcessWatcher`, and UI dialogs.
- **Crash-Safe Primary-Display Restoration:** `%AppData%\ConsoleModePro\recovery.json` is written atomically before any primary-display refresh-rate or VRR switch and verified on startup. Startup recovery validates both the OS boot session (`BootTimestampUtc`) and the primary display device identity (`DisplayDeviceName`) so stale state from a previous boot or a changed primary monitor is safely skipped and cleared rather than applying a mismatched refresh rate.
- **Zero-Touch Tests:** All automated tests in `ConsoleModePro.Tests` mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
