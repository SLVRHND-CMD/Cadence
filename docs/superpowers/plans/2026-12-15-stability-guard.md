# ConsoleMode Pro — Stability Guard (Approach A) Implementation Plan

**Goal:** Deliver universal, real-time frame-pacing telemetry, live bottleneck diagnosis (GPU / CPU thread / background process / VRAM-RAM paging / pacing jitter), runtime CPU P-core & priority optimization, and seamless Smart Auto-Tiering across DX11, DX12, Vulkan, and OpenGL without external dependencies.

**Architecture:**
1. **Native C++20 Pre-Sleep Telemetry (`ConsoleModePro.Hook`):** Measure raw pre-sleep CPU+GPU render work (`last_work_time_us`, `avg_work_time_us`, `headroom_percent_x10`, `budget_overrun_count`), rolling `p99_frametime_us` / `one_percent_low_x100`, `hitch_count`, and `frametime_jitter_us` inside `FramePacer::Pace()`. Stream metrics through bytes `96..139` of the existing 256-byte `IpcBlock` (`CMP1`), and read host-written Stability Guard verdict/flags/recommended FPS/culprit from bytes `140..183` into `OverlayState` for the Dear ImGui HUD and Quick Access Menu.
2. **Host Diagnostics & Process Optimization (`.NET 8`):** Sample target process single-thread CPU saturation, page faults, system RAM, top non-game background CPU hog, Windows power scheme, and optional PDH GPU/VRAM counters (`WindowsSystemTelemetryProvider`), diagnose root cause (`BottleneckAnalyzer`), apply hybrid P-core affinity + `ABOVE_NORMAL` priority + EcoQoS disable with clean restoration (`WindowsProcessOptimizer`), and optionally step FPS tier smoothly on current display Hz / VRR (`AutoTierController`).
3. **Control Center & Orchestration:** Wire `IProcessOptimizer` and `ApplyRuntimeAutoTier` into `SessionOrchestrator` and add a collapsible **Stability Guard & Diagnostics** card in `MainWindow.xaml` with live/last-session health summary, toggles, one-click recommended tier apply, and Markdown report export.

## Tasks
1. **Step 1:** Branch (`feat/stability-guard`) and save plan document.
2. **Step 2:** Update `ipc_protocol.h`, `frame_pacer.h/.cpp`, `overlay_state.h/.cpp`, and `native/tests/frame_pacer_tests.cpp`.
3. **Step 3:** Update `ipc_client.h/.cpp`, `hook_runtime.cpp`, and `overlay_renderer.cpp`.
4. **Step 4:** Add `StabilityModels.cs`, extend `GameProfile.cs`, `NativeIpcProtocol.cs`, `INativeEngineService.cs`, `NativeEngineService.cs`, and protocol/service unit tests.
5. **Step 5:** Implement `IProcessOptimizer`, `ISystemTelemetryProvider`, `CpuTopologyAnalyzer`, `WindowsProcessOptimizer`, `WindowsSystemTelemetryProvider`, `BottleneckAnalyzer`, `AutoTierController`, `StabilityGuardService`, and `StabilityGuardTests.cs`.
6. **Step 6:** Integrate into `SessionOrchestrator`, `App.xaml.cs`, `MainWindow.xaml/.cs`, `SessionOrchestratorTests.cs`, `ControlCenterTests.cs`, `spec.md`, and `README.md`.
7. **Step 7:** Verify native C++20 CTest suite, `.NET 8` Windows solution build, `.NET 8` runtime xUnit test harness, MSVC C++20 diff sanity audit, and clean commits on `feat/stability-guard`.
