# Cadence — Technical Specification

## 1. Overview
**Cadence** *(formerly ConsoleMode Pro)* is a standalone, all-in-one x64 Windows desktop & native-hook engine that delivers console-grade **60 FPS (Performance)**, **40 FPS (Balanced)**, **30 FPS (Cinematic)**, and **Custom FPS** frame pacing with automatic display refresh-rate, VRR, HDR, and audio switching — **with zero external dependencies** (no RTSS, no Lossless Scaling required).

Built on the clean dark-mode UX and crash-safe display orchestration of **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)**, Cadence uses its own native **C++20 graphics hook DLL** (`Cadence.Hook.x64.dll`), hardware VRR driver helper (`Cadence.Drivers.x64.dll`), shared-memory IPC (`Local\Cadence_IPC_v1`), and high-precision frame pacer.

> **Product Principle:** Cadence manages frame delivery, display synchronization, and performance diagnostics. Users independently choose and manage third-party upscalers (OptiScaler, FSR, DLSS, XeSS).

> **Display Scope:** Cadence supports **per-game target display selection** with an optional temporary Windows primary-display switch, **per-game Windows HDR Auto-Toggle** (via Win32 DisplayConfig Advanced Color, skipped safely on SDR displays), and **per-game default audio endpoint targeting**. All environment switches are applied in staged order before launch and restored in reverse order on exit, failure, or recovery. *(Simultaneous independent refresh-rate control across multiple monitors at the same time is not supported.)*

> **Anti-Cheat Notice:** Because Cadence injects a native graphics hook DLL into target game processes, it is designed for **single-player, offline, and non-anti-cheat PC games**. Heuristic anti-cheat folder scans are advisory only and never guarantee safety. For multiplayer games protected by kernel anti-cheat (Vanguard, EAC, BattlEye, Ricochet), use **[ConsoleMode Lite](https://github.com/SLVRHND-CMD/ConsoleMode)** instead.

> **Upgrade Continuity:** The user data directory `%AppData%\ConsoleModePro` is intentionally preserved across upgrades so existing profiles, logs, and recovery state carry over seamlessly.

---

## 2. Roadmap & Milestones

### Milestone 1 — Foundation & Native DX11/DX12 Frame Pacer *(Implemented)*
- Port Lite's clean WPF dark UI, system tray, crash-safe display recovery, and session state machine.
- Build **C++20 `Cadence.Hook.x64.dll`** with **DX11 + DX12** swapchain hooking via MinHook (`IDXGISwapChain::Present`, `Present1`, `ResizeBuffers`, `ResizeBuffers1`, `CreateSwapChain*`, and `ID3D12CommandQueue::ExecuteCommandLists`).
- Sub-millisecond **Hybrid Sleep + Spin-Wait Frame Pacer** with exact rational NTSC pacing (`5994/100`, `3996/100`, `2997/100`) and hitch-safe deadline recovery.
- Optional **DX11 Flip Model upgrade** (`DXGI_SWAP_EFFECT_FLIP_DISCARD` + `ALLOW_TEARING`) and waitable swapchain latency control.
- Shared-memory IPC (`Local\Cadence_IPC_v1`) between the WPF UI and injected hook DLL with live telemetry.
- Native x64 DLL injector service (`NativeEngineService`) + automated Windows/Linux CI (MSVC + GCC + .NET 10).

### Milestone 2 — In-Game Console UX, Hardware VRR & Multi-API Hooks *(Implemented — M2A / M2B / M2C)*
- **M2A (In-Game Overlay):** In-game **Dear ImGui Quick Access Overlay** rendered directly onto the game's swapchain across DX11, DX12, Vulkan, and OpenGL (controller chord + `Alt+C` menu, `Alt+O` bar toggle, global master off switch, and live frametime graph).
- **M2B (Hardware VRR Control):** Direct GPU driver integration (**NVIDIA NVAPI** for G-Sync and **AMD ADLX** for FreeSync) via `Cadence.Drivers.x64.dll` implementing `IVrrProvider` for automatic per-game VRR toggling and crash-safe restoration. *(Intel IGCL VRR is not yet implemented.)*
- **M2C (Vulkan & OpenGL):** Expanded graphics API support to **Vulkan** (`vkQueuePresentKHR` + direct ICD entrypoints) and **OpenGL** (`wglSwapBuffers` / `wglDeleteContext`), with `PresentArbiter` protection against DXGI-interop double-pacing.

### Milestone 3 — Library Auto-Discovery & Console UX *(Implemented — M3A; upscaler manager later retired)*
- Auto-discover installed Steam games (`libraryfolders.vdf` + `appmanifest_*.acf` + Unreal `-Win64-Shipping.exe` resolution + anti-cheat warnings) and launch via `steam://rungameid/<AppId>` *(expanded in v1.3.0 to 5 storefronts)*.
- Console-first WPF workspace with collapsible **Ready Check** pill, **Advanced Settings** drawer, and nested **Recent Activity**. *(The optional FSR 4 / OptiScaler file manager added in M3A was retired in the Pre-Expansion Core Simplification below.)*
- Fast Toolhelp process detection with immediate launch attachment and automatic display/VRR restoration on exit.

### Milestone 4 — Stability Guard & Dynamic Automation *(Implemented — M4A)*
- Pre-sleep render work (`last_work_time_us`, `avg_work_time_us`), pacing headroom %, rolling `p99_frametime_us` / `1% low` FPS, budget overruns, hitches, and frame-time jitter measured directly inside `FramePacer::Pace()` and streamed through the 256-byte `CMP1` IPC block.
- Real-time bottleneck diagnosis (`BottleneckAnalyzer` + `WindowsSystemTelemetryProvider`) identifying **GPU Budget Overrun**, **CPU Thread Bottleneck**, **Background CPU Interference**, **VRAM / RAM Paging Hitches**, **Scanout Cadence Drift**, and **Power Saver / Pacing Jitter**.
- Per-profile **Optimize CPU Scheduling** (`WindowsProcessOptimizer`) and hysteresis-based **Smart Auto-Tiering** (`AutoTierController`).

### Milestone 5 — Rebrand, Console Motion, Couch PC & Multi-Storefront (`v1.2.0` – `v1.3.1`, *Implemented*)
- Rebranded to **Cadence** (`Cadence.exe`) with Win2000 Dark Edition `WindowChrome` theme, custom CRT pulse icon, SHA-256 verified built-in GitHub auto-updater, current-user shared-memory ACLs, and symlink/hash tamper checks.
- Full **Custom FPS**, **GPU-Fence Pacing**, **VRR-Safe Ceiling Cap**, **Frame Gen Coordination** flag, shader/traversal spike filtering, and live **scanout jitter / judder / GPU wait** telemetry.
- Per-game **target display**, optional temporary primary-display switch, **Windows HDR Auto-Toggle**, **audio endpoint targeting**, crash/reboot-safe reverse-order rollback, XInput controller-first navigation, Xbox/PlayStation glyphs, and 5 overlay chord presets.
- Multi-storefront scanning (**Steam**, **Epic Games**, **GOG Galaxy**, **Xbox / PC Game Pass**, **Playnite**) and self-contained offline dark **HTML** session reports.

### Milestone 6 & 7 — Hotkey Presets, Portability, Hardening & Native Test Expansion (`v1.5.0` – `v1.7.0`, *Implemented; hardware matrix in progress*)
- Configurable `OverlayKeyboardHotkey` (`AltC`, `AltEnd`, `AltF8`), validated **Profile Import / Export** (`ProfilePortabilityService`), session report privacy redaction (`RedactBackgroundProcessInReports`), and enriched diagnostic attach states.
- Renamed projects, namespaces, and native DLLs to `Cadence` (`v1.7.0`), hardened `DllMain` attach/init failure handling (`hook_init_policy_tests`), and expanded C++20 CTest coverage to **6 deterministic targets** *(expanded to **8** in Phase B and **9 deterministic targets** in Phase C below)*.
- *(The built-in NVIDIA DLSS swapper and upscaler preview/verify tooling from v1.5.0–v1.6.0 were retired in the Pre-Expansion Core Simplification below.)*
- Physical AMD/NVIDIA/Intel-fallback and DX11/DX12/Vulkan/OpenGL validation rows remain tracked as **Not Yet Validated** in `docs/COMPATIBILITY_MATRIX.md` until dated hardware logs are recorded.

### Pre-Expansion Core Simplification *(Current Baseline — post-`v1.7.0`)*
- Removed built-in third-party upscaler downloading, deployment, swapping, verification, repair, and UI (`UpscalerManager*`, `UpscalerDownloader*`, `UpscalerModels.cs`, `MainWindow.Upscalers.cs`, obsolete `AppConfig`/`GameProfile` fields).
- Extracted the 5 shared security-hardened download/redirect/checksum/ZIP helpers used by `UpdateService` into core [`SecureDownloadHelper.cs`](src/Cadence/Services/SecureDownloadHelper.cs) with dedicated unit tests (`SecureDownloadHelperTests.cs`).
- Decoupled `EnableFrameGenCoordination` → `FlagFrameGenAware` from upscaler manifests so it operates strictly as a manual per-game opt-in.
- Added one-time atomic pre-migration backup ([`LegacyConfigBackupHelper.cs`](src/Cadence/Services/LegacyConfigBackupHelper.cs) → `config.legacy-upscaler-backup.json`) in `ConfigStore` without touching `%AppData%\ConsoleModePro\Upscalers` or existing `.cmpro.orig` / manifest files.
- Added standalone optional CLI utility `tools/Cadence.LegacyUpscalerRestore` (+ xUnit tests) for dry-run inspection and hash-verified restoration of legacy v1.x deployments (excluded from `Cadence.sln` and release bundles).

### Phase B Foundations *(Implemented — CI/Unit-Tested; Hardware Validation Pending)*
- **M1 PR 1–2 (Stability Guard 2.0 Managed Core — PR #31):** Added `InstrumentationStatus`, `MeasurementFreshness`, `MetricMeasurement`, `FrameInstrumentationReport`, strict `GpuExecutionTime` vs. `GpuWaitTime` separation, stale system-telemetry gating (`StaleSystemSampleThreshold = 5 s`), `DiagnosisConfidence`, structured `DiagnosisEvidence`, `StabilityDiagnosisDetails`, and redaction-safe Text/Markdown/HTML report explainability (`StabilityGuardTests`).
- **M1 PR 3–4 (Opt-In GPU Execution Timestamps — PR #39, #43):** Completed `gpu_timestamp_evaluator.h`, 8th deterministic CTest target `gpu_timestamp_tests`, additive `FlagEnableGpuTimestamps = 1u << 10`, IPC telemetry fields (`gpu_exec_time_us`, `gpu_exec_status`), non-blocking 3-slot D3D11 disjoint+timestamp query ring and D3D12 timestamp query heap ring, honest `Unsupported` status for Vulkan/OpenGL (never fabricating `0 ms`), plus opt-in per-profile `EnableGpuExecutionTimestamps` UI/orchestrator toggle and truthful `GPU Exec:` status readout.
- **M2 PR 1–3 (Read-Only Render Resource Inspector — D3D11 Prototype — PR #32, #33, #34):** Added pre-code spike gate (`docs/research/RENDER_RESOURCE_INSPECTOR_SPIKE.md`), platform-independent C++20 `cadence::rri` core (`rri_{model,ring_buffer,graph,classifier}` + 7th CTest target `rri_graph_tests`), optional Windows `tools/RriSandboxD3D11/` (`-DCADENCE_BUILD_RRI_SANDBOX=ON`, OFF by default; compiled in Windows CI with `--debug`, `--export-rri`, `F9` export, and `WM_SIZE` resize handling), and strictly opt-in read-only `d3d11_rri_hook.{h,cpp}` gated by `FlagEnableResourceInspector = 1u << 9` (zero hooks when off), plus exported `cadence_hook_export_rri_inventory_json` validation seam and per-profile `EnableResourceInspector` UI/orchestrator toggle.
- **M3 PR 1–2 (Game Integration Registry, Recovery Persistence & Transactional Rollback — PR #35 + reconciled PR #36):** Added `IGameIntegrationAdapter`, conservative `IntegrationMatcher` (blocks protected executables, rejects generic shipping exe names without identity evidence or user confirmation, and sanitizes `ConfirmedIntegrationAdapterId`), `ConfigBoundaryValidator` (path containment, reparse-point rejection, SHA-256 external edit conflict detection, atomic write), `NoOpGameIntegrationAdapter`, `GameIntegrationRegistry`, `ISettingsRecoveryStore` / `JsonSettingsRecoveryStore` (`integration-recovery.json`), and `GameSettingsTransactionCoordinator` with active-snapshot persistence, `VerifyAsync` exception rollback, and conflict/failure recovery warning persistence (`GameIntegrationTests`).
- **M4 PR 1 (Adaptive Resolution Governor & Arbitration — PR #37):** Added `AdaptiveResolutionGovernor` (conservative hysteresis, valid GPU execution gating, ineffective-step halt, rate cap, manual override pause) and `AdaptiveOptimizationArbitrator` (`AdaptiveResolutionGovernorTests`).
- **M5 PR 1–2 (Console Motion Profiles & Capability-Aware UX — PR #40, #42):** Added `ConsoleMotionProfileModels.cs`, capability-aware preview/status contract (`ConsoleMotionProfileService`), canonical opt-in `GameProfile` fields (`EnableAdaptiveQuality`, `ConsoleMotionPreset`, `MotionBlurPreference`, `AdaptiveMinScalePercent`, `AdaptiveMaxScalePercent`), and Simple/Advanced WPF UI wiring (`MainWindow.xaml` / `MainWindow.ProfilesAndSettings.cs`, `ConsoleMotionProfileTests`).

> **Framework vs. Real Game Adapter Status:** M3–M5 currently ship the complete integration, recovery, governor, and capability-driven UI **frameworks** with `NoOpGameIntegrationAdapter` only. **No real game-engine adapter is implemented yet**, and **physical Windows hardware validation remains pending** (see `docs/HARDWARE_VALIDATION_GUIDE.md` and `docs/COMPATIBILITY_MATRIX.md`).

### Phase C — Frame Pacing Excellence & Hardware Validation *(Current Focus — Active Development)*
- **Presentation & VRR Path Diagnostics (PR #46):** Added read-only reporting of `NativePresentDiagFlags`, raw vs. effective `SyncInterval`, `ALLOW_TEARING` flags, scanout timing source (hardware stats vs. QPC fallback), and average scanout interval.
- **Frame-Pacing Pipeline Audit & Test Expansion (PR #47 / PR C1):** Documented per-API timing sequences, metric definitions, and audit findings in `docs/research/FRAME_PACING_AUDIT.md`, and added the 9th deterministic C++20 CTest target `frame_pacer_audit_tests`.
- **Quick Diagnostic Snapshot & Post-Session Retention (PR #48):** Added the `Ctrl + Shift + F9` global hotkey to silently export full Markdown diagnostic reports to `Reports\` beside `Cadence.exe` (falling back to `%LocalAppData%\Cadence\Reports\`), and preserved presentation diagnostics in post-session summaries/reports.
- **Active-Development Posture, Release Gate & Build Identity (PR #49–#51):** Marked the repository as active development, reset dev version metadata to `0.0.0`, gated `.github/workflows/release.yml` behind `CADENCE_RELEASES_ENABLED=true`, embedded short source commit identity (`AppVersionInfo.BuildCommit` / `DiagnosticVersion`) in diagnostic reports and the app header subtitle, and synced `docs/COMPATIBILITY_MATRIX.md` for repeatable `0.0.0-dev` hardware runs.
- **Control Center UI Refinement & 9-Target Doc Sync (PR #53):** Refined `MainWindow.xaml`, `AddGameDialog.xaml`, and `DarkTheme.xaml` to a calm warm-neutral light-first desktop palette while preserving every `x:Name`, resource key, event handler, and automation property, and updated CTest counts to 9 targets across `COMPATIBILITY_MATRIX.md` and `HARDWARE_VALIDATION_GUIDE.md`.
- **DXGI `PresentArbiter` Interop Gating (PR #54):** Resolved Audit Finding 4.2 by adding read-only `PresentArbiter::CanProcessPresent` and gating DXGI pre-Present GPU-fence waits, timestamp close/poll, post-Present timestamp opening, and DXGI telemetry writes behind `PresentArbiter` ownership.

> **Current Priority:** Physical 120 Hz AMD/VRR and multi-API (DX11/DX12/Vulkan/OpenGL) frame-pacing validation comes **before** new game integrations or UI features. Stability Guard tuning, Render Resource Inspector (RRI), and Adaptive Quality remain experimental / paused until core pacing is validated on real hardware.

### Future / Planned *(Not Yet Implemented)*
- **Phase C Physical Hardware Validation & Pacing Refinements *(Current Priority — Pending Hardware Runs)*:** Run controlled 120 Hz Fixed-Hz vs. VRR comparisons (including `Ctrl + Shift + F9` snapshots and live monitor refresh cross-checks) and refine frame pacing based on recorded hardware evidence.
- **Phase B Physical Hardware Validation *(Pending)*:** Execute `docs/HARDWARE_VALIDATION_GUIDE.md` and `docs/COMPATIBILITY_MATRIX.md` on physical Windows x64 hardware (D3D11 RRI vs. RenderDoc, D3D11/D3D12 GPU timestamp accuracy & overhead, Vulkan/OpenGL `Unsupported` check, M5 desktop UI check) and record dated evidence before claiming any hardware pass.
- **After Phase C Pacing Validation — M4 PR 2+ (First Controlled Unreal Engine DRS Integration):** Build/verify against a self-authored Unreal Engine test project first, then **one** confirmed UE title exposing documented dynamic resolution / screen percentage, wired onto the existing M3–M5 framework. *(Deferred until core pacing validation is complete.)*
- **M2 PR 4+:** D3D12 RRI (descriptor heap + command-list recorders, PIX-validated) and Khronos Vulkan Loader Layer (`VK_LAYER_CADENCE_rri`).
- **Deferred:** **Intel IGCL** hardware VRR control, **ETW (Event Tracing for Windows)** zero-delay process interception before first swapchain creation, and OpenGL RRI.

---

## 3. Architecture

```text
Cadence/
├── Cadence.sln
├── CMakeLists.txt                       # Builds native C++20 hook & driver DLLs + 9 C++ CTest targets
├── TROUBLESHOOTING.md                   # User-facing troubleshooting & legacy recovery guide
├── docs/
│   ├── COMPATIBILITY_MATRIX.md          # Automated CI vs. physical hardware validation matrix & log
│   ├── HARDWARE_VALIDATION_GUIDE.md     # Repeatable Windows x64 Phase B validation runbook
│   ├── media/                           # README visual mockups & architecture diagram
│   ├── research/                        # FRAME_PACING_AUDIT.md, RENDER_RESOURCE_INSPECTOR_SPIKE.md & pre-expansion audit
│   └── release-notes/                   # Historical GitHub release notes (v1.1.0 – v1.7.0)
├── native/
│   ├── Cadence.Hook/
│   │   ├── include/cadence/
│   │   │   ├── ipc_protocol.h           # Packed 256-byte binary shared-memory IPC layout (C++ <-> C#)
│   │   │   ├── ipc_client.h             # Platform-independent IPC client & test seam
│   │   │   ├── dx12_queue_registry.h    # Authoritative DX12 swapchain queue registry
│   │   │   ├── hook_init_policy.h       # Loader-lock-safe attach/init state machine
│   │   │   ├── gpu_timestamp_evaluator.h # Disjoint/overflow-safe GPU execution timestamp evaluator
│   │   │   ├── rri_{model,ring_buffer,graph,classifier}.h # Platform-independent read-only RRI core
│   │   │   └── frame_pacer.h            # Sub-ms rational frame pacer & telemetry tracker
│   │   └── src/
│   │       ├── frame_pacer.cpp          # Platform-independent pacing & hitch recovery
│   │       ├── ipc_client.cpp           # Shared-memory IPC client (Windows MMF + external test seam)
│   │       ├── rri_graph.cpp / rri_classifier.cpp # Generational RRI graph & anti-heuristic classifier
│   │       ├── d3d11_rri_hook.h/.cpp    # Opt-in read-only D3D11 RRI hook (zero cost when off)
│   │       ├── dxgi_hook.h/.cpp         # DX11 & DX12 IDXGISwapChain Present/Create/Execute hooks
│   │       ├── vulkan_hook.h/.cpp       # Vulkan vkQueuePresentKHR hooks
│   │       ├── opengl_hook.h/.cpp       # OpenGL wglSwapBuffers hooks
│   │       ├── overlay_renderer.cpp     # Dear ImGui HUD & Quick Access Menu
│   │       └── dllmain.cpp              # Hook bootstrap, module pinning, timer resolution, diagnostic exports
│   ├── Cadence.Drivers/                 # Native NVAPI (G-Sync) & ADLX (FreeSync) VRR driver DLL
│   └── tests/                           # 9 C++20 CTest targets (frame_pacer, frame_pacer_audit, swapchain_policy, present_arbiter, dx12_queue_registry, ipc_client, hook_init_policy, rri_graph, gpu_timestamp)
├── src/
│   ├── Cadence/                         # .NET 10 WPF x64 App (UI, Tray, Orchestrator, Injector)
│   │   ├── Assets/                      # Cadence.png & Cadence.ico
│   │   ├── Models/                      # AppConfig, GameProfile, CouchPcModels, StabilityModels, GameIntegrationModels, ConsoleMotionProfileModels
│   │   ├── Services/
│   │   │   ├── Interfaces/              # IDisplayService, INativeEngineService, IProcessWatcher, IVrrProvider, IConfigStore, IGameIntegrationAdapter, ISettingsRecoveryStore
│   │   │   ├── GameIntegrations/        # Registry, conservative matcher, boundary validator, No-Op adapter, JsonSettingsRecoveryStore, transaction coordinator
│   │   │   ├── AdaptiveQuality/         # AdaptiveResolutionGovernor, AdaptiveOptimizationArbitrator & ConsoleMotionProfileService
│   │   │   ├── NativeIpcProtocol.cs     # StructLayout-matched C# mirror of ipc_protocol.h
│   │   │   ├── NativeEngineService.cs   # Shared-memory host + x64 DLL injector + telemetry reader
│   │   │   ├── DisplayService.cs        # Win32 EnumDisplaySettingsW + DisplayConfig (refresh, primary, HDR)
│   │   │   ├── ProcessWatcher.cs        # Running process monitor & window enumerator
│   │   │   ├── SessionOrchestrator*.cs  # Crash-safe staged apply / reverse-order restore state machine
│   │   │   ├── StabilityGuardService.cs # Bottleneck diagnosis + HTML/Markdown report export
│   │   │   ├── ConfigStore.cs           # Atomic JSON config & recovery state in %AppData%\ConsoleModePro\
│   │   │   ├── LegacyConfigBackupHelper.cs # One-time backup of legacy v1.x upscaler keys before rewrite
│   │   │   ├── SecureDownloadHelper.cs  # HTTPS/GitHub allowlist, redirect guard, SHA256SUMS, safe ZIP extract
│   │   │   ├── UpdateService.cs         # GitHub release checker & SHA-256 verified updater
│   │   │   ├── StartupService.cs        # Windows HKCU Run startup registration
│   │   │   └── AppLogger.cs             # 7-day rotating diagnostic logger (%AppData%\ConsoleModePro\logs\)
│   │   └── UI/                          # Warm-neutral light-first WPF MainWindow, AddGameDialog, TrayManager, DarkTheme
│   └── Cadence.Tests/                   # xUnit test suite (mocked hardware/injection interfaces)
├── tools/
│   ├── RriSandboxD3D11/                 # Optional self-authored D3D11 RRI sandbox (-DCADENCE_BUILD_RRI_SANDBOX=ON, OFF by default)
│   ├── Cadence.LegacyUpscalerRestore/   # Standalone optional CLI for legacy v1.x manifest restoration
│   └── Cadence.LegacyUpscalerRestore.Tests/ # Cross-platform net10.0 xUnit tests (14 tests)
└── .github/workflows/ci.yml             # Windows (MSVC + .NET 10) & Linux (C++ core + legacy restore tests) CI
```

---

## 4. Shared-Memory IPC Contract (`Local\Cadence_IPC_v1`)
The C# host owns the memory-mapped file (`IpcBlock` / `NativeIpcBlock`, exactly 256 bytes, 8-byte aligned, magic `0x434D5031`, version `1`) and writes configuration updates under an odd/even `config_sequence` seqlock (with a separate `stability_sequence` seqlock at offset `212` for host-written Stability Guard overlay data, with hook-written `gpu_exec_time_us` at offset `216` and `gpu_exec_status` at offset `220`, leaving `reserved[32]` at offset `224`). The injected C++ hook polls `config_sequence` and publishes live telemetry back (`hooked_pid`, `graphics_api`, `frame_count`, `last_frametime_us`, `avg_fps_x100`, `heartbeat_ms`, Stability Guard metrics, and scanout telemetry). `FlagFrameGenAware` (`1u << 7`) is driven solely by the user's per-game `EnableFrameGenCoordination` setting. `FlagEnableResourceInspector` (`1u << 9`) is an additive opt-in flag enabling the read-only D3D11 RRI hook (RRI graphs are exported out-of-band as JSON and never packed into `IpcBlock`). `FlagEnableGpuTimestamps` (`1u << 10`) is an opt-in flag enabling non-blocking 3-slot GPU execution timestamp queries for D3D11 and D3D12 (honestly reporting `Unsupported` for Vulkan/OpenGL).

---

## 5. Safety Guardrails
- **Protected Executable Blocklist:** `""`, `Global`, `Cadence.exe`, `ConsoleModePro.exe`, `ConsoleMode.exe`, `LosslessScaling.exe`, `explorer.exe`, `dwm.exe`, `csrss.exe`, `lsass.exe`, `winlogon.exe`, `services.exe` (case-insensitive and path-normalized) are permanently blocked from injection, `ProcessWatcher`, and UI dialogs.
- **Crash-Safe Environment Restoration:** `%AppData%\ConsoleModePro\recovery.json` is written atomically before any display, primary-monitor, HDR, audio, or VRR switch and verified on startup. Startup recovery validates OS boot session (`BootTimestampUtc`) and display identity (`DisplayDeviceName`): after a reboot, persistent Audio, HDR, and VRR states are restored while transient refresh-rate and primary-display switches are safely skipped.
- **Zero-Touch Tests:** All automated tests in `Cadence.Tests` mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
