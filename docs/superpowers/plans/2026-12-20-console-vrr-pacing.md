# Cadence v1.3 Phase 1 — Console Motion & VRR Pacing Engine Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (selected by user for cost-efficient inline execution) to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make 30 FPS and 40 FPS feel console-smooth and responsive on PC (especially Controller + VRR) via adaptive GPU-fence completion pacing, DX12+DX11 swapchain queue/tearing unlock, LFC-clean VRR ceilings, real hardware scanout telemetry, shader-spike filtering, and OptiScaler Frame Gen coordination.

**Architecture:** Extend the 256-byte binary IPC block (`ipc_protocol.h` / `NativeIpcProtocol.cs`) using 20 bytes from `reserved[72]` at offset 184, upgrade `ConsoleModePro.Hook` (C++20) with adaptive DX12/DX11 GPU-completion sync + `GetFrameStatistics` scanout tracking + `ComputeEffectiveSyncInterval`, and wire LFC-clean Hz ceilings, VRR-Safe Cap, manifest-only FG detection, shader-spike filtering, and `ScanoutCadenceDrift` into the `.NET 10` WPF app.

**Tech Stack:** C++20 (MSVC x64 / CMake + CTest), DXGI 1.5 / D3D11 / D3D12, `.NET 10` (`net10.0-windows`, WPF x64, xUnit).

**Spec:** `docs/superpowers/specs/2026-12-20-console-vrr-pacing-design.md`

## Global Constraints

- Target `.NET 10` (`net10.0-windows`, x64) for WPF and **C++20** (MSVC x64) for `ConsoleModePro.Hook.x64.dll`.
- Keep `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h` and `src/ConsoleModePro/Services/NativeIpcProtocol.cs` strictly binary-compatible: `sizeof == 256`, `Pack = 8`, `kIpcMagic = 0x434D5031`, `kIpcVersion = 1`, existing offsets `0..183` unchanged.
- Never change live monitor refresh rates (`ChangeDisplaySettingsExW`) or inject DLLs into live processes during builds or automated tests; mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore` in `src/ConsoleModePro.Tests`.
- Enforce the protected executable blocklist (`""`, `Global`, `ConsoleModePro.exe`, `ConsoleMode.exe`, `Cadence.exe`, `explorer.exe`, `dwm.exe`, `csrss.exe`, `lsass.exe`, `winlogon.exe`, `services.exe`, `LosslessScaling.exe`, case-insensitive and path-normalized) across injection, `ProcessWatcher`, and UI dialogs.
- Keep WinForms (`System.Windows.Forms` / `System.Drawing`) isolated to `src/ConsoleModePro/UI/TrayManager.cs` and keep explicit WPF aliases (`Application`, `MessageBox`, `Brush`, `OpenFileDialog`) in `.xaml.cs` files.
- **Linux devbox verification note:** Native C++20 unit tests compile and execute natively via `cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure`. C# projects compile cleanly on Linux via `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`; running the xUnit runner requires a Windows host with `Microsoft.WindowsDesktop.App 10.0.0`.

## Review Focus

1. **Late-attached swapchain lacking `ALLOW_TEARING` in VRR mode:** `ComputeEffectiveSyncInterval` must NOT force `SyncInterval = 0` with `DXGI_PRESENT_ALLOW_TEARING` when `has_allow_tearing == false` (pinned in Task 2).
2. **Serial GPU fence wait pushing `CPU + GPU` over frame budget:** When `CPU + GPU > 105%` of budget for 8 consecutive frames (e.g., 12 ms CPU + 18 ms GPU at 40 FPS / 25 ms), `FramePacer` must switch to 1-frame pipelined sync and return to serial below `90%` for 16 consecutive frames (pinned in Task 3).
3. **Native game-folder `nvngx_dlssg.dll` without OptiScaler deployment:** `UpscalerManager.InspectGame()` must NOT set `HasManagedFrameGenDll = true` unless `.consolemode-upscaler-manifest.json` has `OptiScalerDeployed == true` and tracks `dlssg_to_fsr3_amd_is_better.dll` or `nvngx_dlssg.dll` (pinned in Task 5).
4. **240 Hz VRR monitor currently running at 120 Hz desktop mode with `EnableVrrSafeCap` + `Custom 120`:** `SessionOrchestrator` must trigger and clamp against active `CurrentRefreshRateHz` (`116 FPS`), not `MaxRefreshRateHz` (`225 FPS`) (pinned in Task 6).
5. **Background CPU hog or VRAM saturation coinciding with scanout jitter while CPU frame work is within budget:** `BottleneckAnalyzer` must still emit `BackgroundInterference` or `MemoryOrPagingHitch` ahead of `ScanoutCadenceDrift`, and isolated shader spikes (`<= 2` hitches, rolling median work `<= 85%`) must freeze `_overloadStreak` without stepping down (pinned in Task 7).

---

### Task 1: Binary-Compatible 256-Byte IPC Contract & Core Models

**Files:**
- Modify: `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h`
- Modify: `src/ConsoleModePro/Services/NativeIpcProtocol.cs`
- Modify: `src/ConsoleModePro/Models/GameProfile.cs`
- Modify: `src/ConsoleModePro/Models/StabilityModels.cs`
- Modify: `src/ConsoleModePro/Models/UpscalerModels.cs`
- Test: `native/tests/frame_pacer_tests.cpp`
- Test: `src/ConsoleModePro.Tests/NativeIpcProtocolTests.cs`

**Interfaces:**
- Produces (C++ `consolemode::ipc`):
  - `FlagGpuFencePacing = 1u << 3`, `FlagVrrMode = 1u << 4`, `FlagFrameGenAware = 1u << 7`
  - `StabilityVerdictCode::ScanoutCadenceDrift = 7`
  - `IpcBlock` fields: `uint32_t target_sync_interval` (184), `uint32_t scanout_judder_count` (188), `uint32_t scanout_jitter_us` (192), `uint32_t gpu_wait_time_us` (196), `uint32_t active_sync_interval` (200), `uint8_t reserved[52]` (204)
- Produces (C#):
  - `NativeFeatureFlags.FlagGpuFencePacing` (`1u << 3`), `FlagVrrMode` (`1u << 4`), `FlagFrameGenAware` (`1u << 7`)
  - `StabilityVerdict.ScanoutCadenceDrift = 7`
  - `NativeIpcBlock.TargetSyncInterval` (184), `ScanoutJudderCount` (188), `ScanoutJitterUs` (192), `GpuWaitTimeUs` (196), `ActiveSyncInterval` (200), `Reserved[52]` (204)
  - `NativeIpcBlock.TargetSyncIntervalOffset = 184`
  - `GameProfile.EnableGpuFencePacing` (default `true`), `EnableVrrSafeCap` (default `false`), `EnableFrameGenCoordination` (default `false`) (included in `Clone()`)
  - `FrameStabilitySnapshot` optional trailing defaults: `uint ScanoutJudderCount = 0, double ScanoutJitterMs = 0.0, double GpuWaitTimeMs = 0.0, uint ActiveSyncInterval = 0`
  - `GameUpscalerInspection` optional trailing default: `bool HasManagedFrameGenDll = false`

- [ ] **Step 1: Write failing layout and enum assertions in `native/tests/frame_pacer_tests.cpp` and `src/ConsoleModePro.Tests/NativeIpcProtocolTests.cs`**

```cpp
// In frame_pacer_tests.cpp (new TestIpcVrrExtensions)
static_assert(offsetof(consolemode::ipc::IpcBlock, target_sync_interval) == 184);
static_assert(offsetof(consolemode::ipc::IpcBlock, scanout_judder_count) == 188);
static_assert(offsetof(consolemode::ipc::IpcBlock, scanout_jitter_us) == 192);
static_assert(offsetof(consolemode::ipc::IpcBlock, gpu_wait_time_us) == 196);
static_assert(offsetof(consolemode::ipc::IpcBlock, active_sync_interval) == 200);
static_assert(offsetof(consolemode::ipc::IpcBlock, reserved) == 204);
Expect(consolemode::ipc::FlagGpuFencePacing == (1u << 3), "FlagGpuFencePacing bit 3");
Expect(consolemode::ipc::FlagVrrMode == (1u << 4), "FlagVrrMode bit 4");
Expect(consolemode::ipc::FlagFrameGenAware == (1u << 7), "FlagFrameGenAware bit 7");
Expect(static_cast<uint32_t>(consolemode::ipc::StabilityVerdictCode::ScanoutCadenceDrift) == 7u, "ScanoutCadenceDrift == 7");
```

```csharp
// In NativeIpcProtocolTests.cs (update offset assertions & flag/enum tests)
Assert.Equal(184, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.TargetSyncInterval)).ToInt32());
Assert.Equal(188, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ScanoutJudderCount)).ToInt32());
Assert.Equal(192, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ScanoutJitterUs)).ToInt32());
Assert.Equal(196, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.GpuWaitTimeUs)).ToInt32());
Assert.Equal(200, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ActiveSyncInterval)).ToInt32());
Assert.Equal(204, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.Reserved)).ToInt32());
Assert.Equal(1u << 3, (uint)NativeFeatureFlags.FlagGpuFencePacing);
Assert.Equal(1u << 4, (uint)NativeFeatureFlags.FlagVrrMode);
Assert.Equal(1u << 7, (uint)NativeFeatureFlags.FlagFrameGenAware);
Assert.Equal(7u, (uint)StabilityVerdict.ScanoutCadenceDrift);
```

- [ ] **Step 2: Run native build to confirm failure**

Run: `cmake --build build-native-tests --target frame_pacer_tests`
Expected: FAIL (missing `target_sync_interval` / new flags / `ScanoutCadenceDrift`).

- [ ] **Step 3: Update `ipc_protocol.h`, `NativeIpcProtocol.cs`, `GameProfile.cs`, `StabilityModels.cs`, and `UpscalerModels.cs`**

Add the exact IPC fields, `static_assert` offset checks (`184..204`), `FeatureFlags`, `StabilityVerdictCode`, `GameProfile` properties + `Clone()` copies, `FrameStabilitySnapshot` trailing defaults, and `GameUpscalerInspection.HasManagedFrameGenDll = false`. Keep `sizeof(IpcBlock) == 256` and `Marshal.SizeOf<NativeIpcBlock>() == 256`.

- [ ] **Step 4: Build & run native tests, and build C# test project**

Run: `cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure && dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
Expected: `frame_pacer_tests` PASS (`100% tests passed`), C# build `0 Warning(s) 0 Error(s)`.

- [ ] **Step 5: Commit**

```bash
git add native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h native/tests/frame_pacer_tests.cpp src/ConsoleModePro/Services/NativeIpcProtocol.cs src/ConsoleModePro/Models/GameProfile.cs src/ConsoleModePro/Models/StabilityModels.cs src/ConsoleModePro/Models/UpscalerModels.cs src/ConsoleModePro.Tests/NativeIpcProtocolTests.cs
git commit -m "feat: extend 256-byte IPC contract and models for VRR GPU pacing"
```

---

### Task 2: Native Swapchain Policy — DX12 Upgrade & `ComputeEffectiveSyncInterval`

**Files:**
- Modify: `native/ConsoleModePro.Hook/include/consolemode/swapchain_policy.h`
- Modify: `native/ConsoleModePro.Hook/src/swapchain_policy.cpp`
- Test: `native/tests/frame_pacer_tests.cpp`

**Interfaces:**
- Consumes: none (standalone pure policy).
- Produces (`consolemode::policy`):
  - `SwapChainUpgradeRequest::is_dx12` (`bool = false`)
  - `SwapChainUpgradeDecision EvaluateSwapChainUpgrade(const SwapChainUpgradeRequest& req)` (DX12: never sets `use_flip_discard`; injects `kDxgiFlagAllowTearing` when `want_allow_tearing && tearing_supported`; injects `kDxgiFlagFrameLatencyWaitableObject` **only** when `want_waitable_object == true`; ensures `target_buffer_count >= 2` only when upgrading).
  - `uint32_t ComputeEffectiveSyncInterval(uint32_t raw_sync_interval, uint32_t target_sync_interval, bool want_vrr_mode, bool want_allow_tearing, bool has_allow_tearing, bool is_fullscreen, uint32_t present_flags)`

- [ ] **Step 1: Write failing policy tests in `native/tests/frame_pacer_tests.cpp` (including Review Focus #1)**

```cpp
// In TestSwapChainPolicy()
// DX12 windowed tearing + waitable: never flips SwapEffect, injects both flags
SwapChainUpgradeRequest dx12{};
dx12.is_dx12 = true;
dx12.windowed = true;
dx12.buffer_count = 3;
dx12.current_swap_effect_is_flip = true;
dx12.tearing_supported = true;
dx12.want_allow_tearing = true;
dx12.want_waitable_object = false;
auto d = EvaluateSwapChainUpgrade(dx12);
Expect(d.should_upgrade && !d.use_flip_discard, "DX12 upgrade preserves SwapEffect");
Expect((d.injected_flags_mask & kDxgiFlagAllowTearing) != 0u, "DX12 injects ALLOW_TEARING");
Expect((d.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) == 0u, "DX12 skips waitable when not requested");

// DX12 with waitable requested injects WAITABLE_OBJECT
dx12.want_waitable_object = true;
d = EvaluateSwapChainUpgrade(dx12);
Expect((d.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) != 0u, "DX12 injects waitable when requested");

// ComputeEffectiveSyncInterval:
Expect(ComputeEffectiveSyncInterval(1, 0, true, true, true, false, 0) == 0u, "VRR tearing forces SyncInterval 0");
Expect(ComputeEffectiveSyncInterval(1, 0, true, true, false, false, 0) == 1u, "Late-attached without ALLOW_TEARING keeps raw SyncInterval"); // Review Focus #1
Expect(ComputeEffectiveSyncInterval(1, 0, true, true, true, true, 0) == 1u, "Exclusive fullscreen VRR keeps raw SyncInterval");
Expect(ComputeEffectiveSyncInterval(1, 3, false, false, false, false, 0) == 3u, "Fixed-Hz 40@120 forces SyncInterval 3");
Expect(ComputeEffectiveSyncInterval(1, 4, false, false, false, false, 0) == 4u, "Fixed-Hz 30@120 forces SyncInterval 4");
Expect(ComputeEffectiveSyncInterval(1, 2, false, false, false, false, kDxgiPresentTest) == 1u, "DXGI_PRESENT_TEST leaves SyncInterval untouched");
Expect(ComputeEffectiveSyncInterval(1, 5, false, false, false, false, 0) == 1u, "Out-of-range target_sync_interval ignored");
```

- [ ] **Step 2: Run native build to verify failure**

Run: `cmake --build build-native-tests --target frame_pacer_tests`
Expected: FAIL (no `is_dx12`, no `ComputeEffectiveSyncInterval`).

- [ ] **Step 3: Implement DX12 handling in `EvaluateSwapChainUpgrade` and add `ComputeEffectiveSyncInterval` in `swapchain_policy.h/.cpp`**

For `req.is_dx12`, skip the DX11 format/MSAA/flip-model guard (DX12 swapchains are already flip-model and non-MSAA) while still gating `ALLOW_TEARING` on `req.windowed && req.want_allow_tearing && req.tearing_supported` and `FRAME_LATENCY_WAITABLE_OBJECT` strictly on `req.windowed && req.want_waitable_object`. Note: if neither `is_dx11` nor `is_dx12`, return default no-upgrade decision.

- [ ] **Step 4: Build and run native tests**

Run: `cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure`
Expected: PASS (`100% tests passed`).

- [ ] **Step 5: Commit**

```bash
git add native/ConsoleModePro.Hook/include/consolemode/swapchain_policy.h native/ConsoleModePro.Hook/src/swapchain_policy.cpp native/tests/frame_pacer_tests.cpp
git commit -m "feat: add DX12 swapchain policy and ComputeEffectiveSyncInterval"
```

---

### Task 3: Native Frame Pacer — Scanout Telemetry, Adaptive Serial→Pipelined GPU Sync & Frame Gen Skip

**Files:**
- Modify: `native/ConsoleModePro.Hook/include/consolemode/frame_pacer.h`
- Modify: `native/ConsoleModePro.Hook/src/frame_pacer.cpp`
- Test: `native/tests/frame_pacer_tests.cpp`

**Interfaces:**
- Consumes: `consolemode::ipc::PacingMode`
- Produces (`consolemode`):
  - `PacerTelemetry` new fields: `uint32_t scanout_judder_count = 0`, `uint32_t scanout_jitter_us = 0`, `uint32_t gpu_wait_time_us = 0`, `uint32_t active_sync_interval = 0`
  - `void FramePacer::SetFrameGenAware(bool enabled)`
  - `void FramePacer::SetTargetSyncInterval(uint32_t interval)`
  - `void FramePacer::SetActiveSyncInterval(uint32_t interval)`
  - `bool FramePacer::ShouldSkipForFrameGen(int64_t entry_now_ns) const` (true when `frame_gen_aware_`, `target_interval_ns_ > 0`, and `entry_now_ns - last_any_present_ns_ < (target_interval_ns_ * 35) / 100`)
  - `void FramePacer::Pace(uint64_t gpu_wait_us = 0, bool is_fg_interpolated = false)` (keeps default args so existing callers `Pace()` compile unchanged)
  - `void FramePacer::RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats)`
  - `bool FramePacer::UsePipelinedGpuSync() const` (adaptive serial→pipelined state: switches to `true` after 8 consecutive frames with `cpu_work_us + gpu_wait_us > target_interval_us * 1.05`; returns to `false` after 16 consecutive frames `< target_interval_us * 0.90`).

- [ ] **Step 1: Write failing tests in `native/tests/frame_pacer_tests.cpp` (including Review Focus #2)**

```cpp
// 1. Adaptive serial -> 1-frame pipelined switching (Review Focus #2)
// Configure 40 FPS (25,000 us). Feed 8 frames with 12 ms CPU delta + 18 ms gpu_wait_us (30 ms > 26.25 ms).
// Expect UsePipelinedGpuSync() == true after frame 8.
// Feed 16 frames with 8 ms CPU delta + 10 ms gpu_wait_us (18 ms < 22.5 ms).
// Expect UsePipelinedGpuSync() == false after frame 16.

// 2. FG skip guard
// Configure 30 FPS (33.33 ms), SetFrameGenAware(true).
// Pace() base frame at t=1.000s, call ShouldSkipForFrameGen(t+5ms) -> true, Pace(0, true) must NOT sleep and must increment frame_count to 2 without advancing next_deadline_ns_.
// Next base frame at t+33.33ms: ShouldSkipForFrameGen -> false.

// 3. RecordScanoutSample (Fixed-Hz refresh mismatch + VRR 20% drift + FG suppression)
// Fixed-Hz target_sync_interval = 3 (40@120Hz): feed refresh counts 10, 13, 16 -> judder == 0; feed 18, 22 -> judder increments (delta 2 and 4 != 3).
// VRR target_sync_interval = 0 at 30 FPS (33.33 ms): feed QPC deltas 16.7 ms and 50 ms -> judder > 0 and scanout_jitter_us > 10000.
// When FG-aware output FPS > 1.5x base target FPS -> RecordScanoutSample does NOT increment scanout_judder_count.
```

- [ ] **Step 2: Run native build to verify failure**

Run: `cmake --build build-native-tests --target frame_pacer_tests`
Expected: FAIL (missing methods/fields).

- [ ] **Step 3: Implement scanout tracking, GPU wait rolling average, adaptive serial→pipelined state machine, and FG skip in `frame_pacer.h/.cpp`**

Reset all new state in `FramePacer::Reset()`. Ensure `gpu_wait_time_us` uses a rolling window of up to `kWindowSize` (32) samples. For `RecordScanoutSample`, skip duplicate `scanout_qpc_ns` / `present_refresh_count` samples where neither has advanced since the previous call (so polling `GetFrameStatistics` before DWM latches a new flip never produces fake 0 ms deltas).

- [ ] **Step 4: Build and run native tests**

Run: `cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure`
Expected: PASS (`100% tests passed`).

- [ ] **Step 5: Commit**

```bash
git add native/ConsoleModePro.Hook/include/consolemode/frame_pacer.h native/ConsoleModePro.Hook/src/frame_pacer.cpp native/tests/frame_pacer_tests.cpp
git commit -m "feat: add scanout telemetry, adaptive GPU sync, and FG skip to FramePacer"
```

---

### Task 4: Native Hook Runtime, IPC Client, DXGI Adaptive GPU Fence Sync & Overlay

**Files:**
- Modify: `native/ConsoleModePro.Hook/src/ipc_client.h`
- Modify: `native/ConsoleModePro.Hook/src/ipc_client.cpp`
- Modify: `native/ConsoleModePro.Hook/src/hook_runtime.h`
- Modify: `native/ConsoleModePro.Hook/src/hook_runtime.cpp`
- Modify: `native/ConsoleModePro.Hook/src/dxgi_hook.cpp`
- Modify: `native/ConsoleModePro.Hook/include/consolemode/overlay_state.h`
- Modify: `native/ConsoleModePro.Hook/src/overlay_state.cpp`
- Modify: `native/ConsoleModePro.Hook/src/overlay_renderer.cpp`
- Test: `native/tests/frame_pacer_tests.cpp`

**Interfaces:**
- Consumes: Task 1 (`IpcBlock` offsets `184..200`, `FlagGpuFencePacing`, `FlagVrrMode`, `FlagFrameGenAware`, `ScanoutCadenceDrift`), Task 2 (`is_dx12`, `ComputeEffectiveSyncInterval`), Task 3 (`FramePacer::Pace(gpu_wait_us, is_fg_interpolated)`, `RecordScanoutSample`, `ShouldSkipForFrameGen`, `UsePipelinedGpuSync`, `SetFrameGenAware`, `SetTargetSyncInterval`, `SetActiveSyncInterval`).
- Produces:
  - `HookConfigSnapshot::target_sync_interval` (`uint32_t = 0`)
  - `hook_runtime::WantGpuFencePacing()`, `WantVrrMode()`, `WantFrameGenAware()`, `TargetSyncInterval()`, `ShouldSkipPresentForFrameGen()`, `UsePipelinedGpuSync()`, `RecordScanoutSample(...)`, `SetActiveSyncInterval(uint32_t)`
  - `OverlayState::VerdictLabel(ScanoutCadenceDrift)` -> `"Scanout Drift"` (update `frame_pacer_tests.cpp` assertion).

- [ ] **Step 1: Add failing `OverlayState::VerdictLabel(ScanoutCadenceDrift)` test in `native/tests/frame_pacer_tests.cpp`**

```cpp
Expect(std::string(consolemode::OverlayState::VerdictLabel(
           consolemode::ipc::StabilityVerdictCode::ScanoutCadenceDrift)) == "Scanout Drift",
       "ScanoutCadenceDrift overlay label");
```

- [ ] **Step 2: Run native build to verify failure**

Run: `cmake --build build-native-tests --target frame_pacer_tests`
Expected: FAIL (or mismatch until `overlay_state.cpp` handles `ScanoutCadenceDrift`).

- [ ] **Step 3: Wire `ipc_client.h/.cpp` and `hook_runtime.h/.cpp`**

- Read `block_->target_sync_interval` inside `IpcClient::ReadConfig()`'s seqlock loop into `HookConfigSnapshot::target_sync_interval`.
- Write `scanout_judder_count`, `scanout_jitter_us`, `gpu_wait_time_us`, and `active_sync_interval` inside `IpcClient::WriteTelemetry()` (and zero them in `IpcClient::Disconnect()`).
- In `hook_runtime.cpp`, sync `FlagGpuFencePacing`, `FlagVrrMode`, `FlagFrameGenAware`, and `target_sync_interval` atomically in `SyncConfigLocked`, propagate to `g_pacer`, and extend `ProcessPresentBoundary` with optional trailing parameters `uint64_t gpu_wait_us = 0, bool is_fg_interpolated = false` so `opengl_hook.cpp` and `vulkan_hook.cpp` keep compiling untouched.

- [ ] **Step 4: Implement DX12/DX11 swapchain tracking, lazy late-attach init, adaptive GPU fence/query sync, post-`Present()` waitable wait, and `GetFrameStatistics` sampling in `dxgi_hook.cpp`**

Follow the exact 9-step `ExecuteDxgiPresentPipeline` order from the spec:
1. Skip `DXGI_PRESENT_TEST` or `depth_before > 0`.
2. Lazily initialize `SwapChainTrackInfo` + `ComDestructionNotifier` on first `Present()` if swapchain was created before injection (reading `GetDesc(&desc)` for `has_allow_tearing`).
3. If `hook_runtime::WantGpuFencePacing()` and `!is_fg_interpolated`, run bounded (`50 ms`) adaptive GPU completion sync (DX12: hook-owned `ID3D12Fence` + event on `GlobalDx12QueueRegistry()` queue preferring `HasAuthoritativeQueue()`, wrapped in `ScopedInternalDx12ExecuteGuard`; DX11: 2-slot `ID3D11Query` `D3D11_QUERY_EVENT` ring with `_mm_pause()` then brief yield/sleep). Wait on current frame `N` when `!UsePipelinedGpuSync()`, or frame `N-1` when `UsePipelinedGpuSync()`. On DX11 non-waitable swapchains with `WantGpuFencePacing()`, call `IDXGIDevice1::SetMaximumFrameLatency(1)` once.
4. Call `hook_runtime::ProcessPresentBoundary(api, depth_before, &DxgiOverlayCallback, &cb_ctx, gpu_wait_us, is_fg_interpolated)`.
5. Compute `effective_sync_interval` via `policy::ComputeEffectiveSyncInterval(...)` and `final_flags` (set `DXGI_PRESENT_ALLOW_TEARING` when `effective_sync_interval == 0` in VRR tearing mode; clear it when `effective_sync_interval > 0`).
6. Call original `Present` / `Present1` (keeping existing DX11 flip-upgrade OM RTV save/restore).
7. Record `hook_runtime::SetActiveSyncInterval(effective_sync_interval)`.
8. Unless `is_fg_interpolated`, call `self->GetFrameStatistics(&stats)` and pass `SyncQPCTime` (converted to ns via `QueryPerformanceFrequency`) + `PresentRefreshCount` + `is_hardware_stats = true` to `hook_runtime::RecordScanoutSample(...)`; fall back to post-`Present` QPC timestamp with `is_hardware_stats = false` when `GetFrameStatistics` fails or returns `DXGI_ERROR_FRAME_STATISTICS_DISJOINT`.
9. If the swapchain owns a waitable handle, call `WaitForSingleObjectEx(owned_waitable, 50, FALSE)` **after** `Present()` (regardless of pacing mode).

Extend `HookedCreateSwapChain` and `HookedCreateSwapChainForHwnd` to run `EvaluateSwapChainUpgrade` for both DX11 and DX12 (`is_dx11` / `is_dx12`), keeping fallback to unmodified descriptor on DXGI error. Close all fence/event/query/waitable handles in `OnTrackedSwapChainDestroyed` and `Shutdown()`.

- [ ] **Step 5: Update `overlay_state.cpp` and `overlay_renderer.cpp`**

Add `ScanoutCadenceDrift => "Scanout Drift"` in `OverlayState::VerdictLabel` and display scanout jitter (`ms`), active sync mode (`VRR` vs `Sync 2/3/4`), and `GPU` pace marker in the Mini/Graph HUD.

- [ ] **Step 6: Verify native tests**

Run: `cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure`
Expected: PASS (`100% tests passed`). Note: `dxgi_hook.cpp` / `overlay_renderer.cpp` are Windows-only (`if(WIN32)` in `CMakeLists.txt`), so double-check all Windows includes/types carefully (`<dxgi1_5.h>`, `<d3d12.h>`, `<d3d11.h>`, `DXGI_ERROR_FRAME_STATISTICS_DISJOINT`, `DXGI_FRAME_STATISTICS`).

- [ ] **Step 7: Commit**

```bash
git add native/ConsoleModePro.Hook/src/ipc_client.h native/ConsoleModePro.Hook/src/ipc_client.cpp native/ConsoleModePro.Hook/src/hook_runtime.h native/ConsoleModePro.Hook/src/hook_runtime.cpp native/ConsoleModePro.Hook/src/dxgi_hook.cpp native/ConsoleModePro.Hook/include/consolemode/overlay_state.h native/ConsoleModePro.Hook/src/overlay_state.cpp native/ConsoleModePro.Hook/src/overlay_renderer.cpp native/tests/frame_pacer_tests.cpp
git commit -m "feat: add DX12/DX11 adaptive GPU fence sync, scanout stats, and overlay status"
```

---

### Task 5: Managed Display Capabilities & Manifest-Only Frame Gen Detection

**Files:**
- Modify: `src/ConsoleModePro/Models/DisplayCapabilities.cs`
- Modify: `src/ConsoleModePro/Services/UpscalerManager.cs`
- Test: `src/ConsoleModePro.Tests/SessionOrchestratorTests.cs`
- Test: `src/ConsoleModePro.Tests/UpscalerManagerTests.cs`

**Interfaces:**
- Consumes: Task 1 (`GameUpscalerInspection.HasManagedFrameGenDll`)
- Produces:
  - `DisplayCapabilities.ComputeVrrSafeCapFps(int activeHz) -> int`
  - `DisplayCapabilities.GetBestVrrCeilingHz(TargetFpsMode mode) -> int?`
  - `DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode mode, int activeHz) -> uint`
  - `UpscalerManager.InspectGame(GameProfile profile)` sets `HasManagedFrameGenDll = true` **strictly** when `.consolemode-upscaler-manifest.json` has `OptiScalerDeployed == true` and `Files` contains `dlssg_to_fsr3_amd_is_better.dll` or `nvngx_dlssg.dll` (matching filename case-insensitively).

- [ ] **Step 1: Add unit tests in `SessionOrchestratorTests.cs` and `UpscalerManagerTests.cs` (including Review Focus #3)**

```csharp
// DisplayCapabilities assertions:
Assert.Equal(59, DisplayCapabilities.ComputeVrrSafeCapFps(60));
Assert.Equal(116, DisplayCapabilities.ComputeVrrSafeCapFps(120));
Assert.Equal(138, DisplayCapabilities.ComputeVrrSafeCapFps(144));
Assert.Equal(158, DisplayCapabilities.ComputeVrrSafeCapFps(165));
Assert.Equal(225, DisplayCapabilities.ComputeVrrSafeCapFps(240));
Assert.Equal(2u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Cinematic30, 60));
Assert.Equal(4u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Cinematic30, 120));
Assert.Equal(3u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Balanced40, 120));
Assert.Equal(1u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Performance60, 60));
Assert.Equal(2u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Performance60, 120));
Assert.Equal(4u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Performance60, 240));
Assert.Equal(0u, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Balanced40, 144));
// GetBestVrrCeilingHz: 144 Hz with [60, 120, 144] -> 120 for 30/40; [60, 120, 144, 240] -> 240; already 120 Hz -> null.

// UpscalerManagerTests (Review Focus #3):
// 1. Game folder containing native nvngx_dlssg.dll with NO manifest -> HasManagedFrameGenDll == false.
// 2. Game folder with manifest OptiScalerDeployed == false + nvngx_dlssg.dll entry -> HasManagedFrameGenDll == false.
// 3. Game folder with manifest OptiScalerDeployed == true + dlssg_to_fsr3_amd_is_better.dll entry -> HasManagedFrameGenDll == true.
```

- [ ] **Step 2: Implement the 3 helpers in `DisplayCapabilities.cs` and manifest check in `UpscalerManager.cs`**

For `GetBestVrrCeilingHz`: return `null` unless `mode is TargetFpsMode.Cinematic30 or TargetFpsMode.Balanced40`; return `null` if `CurrentRefreshRateHz` is already a clean multiple (`Is30Multiple` / `Is40Multiple`); otherwise return the first supported value in `[240, 239, 120, 119]`, else `null`.

- [ ] **Step 3: Build C# test project**

Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
Expected: `0 Warning(s) 0 Error(s)`.

- [ ] **Step 4: Commit**

```bash
git add src/ConsoleModePro/Models/DisplayCapabilities.cs src/ConsoleModePro/Services/UpscalerManager.cs src/ConsoleModePro.Tests/SessionOrchestratorTests.cs src/ConsoleModePro.Tests/UpscalerManagerTests.cs
git commit -m "feat: add VRR display helpers and manifest-only Frame Gen detection"
```

---

### Task 6: Managed `NativeEngineService` & `SessionOrchestrator` Wiring

**Files:**
- Modify: `src/ConsoleModePro/Services/Interfaces/INativeEngineService.cs`
- Modify: `src/ConsoleModePro/Services/NativeEngineService.cs`
- Modify: `src/ConsoleModePro/Services/SessionOrchestrator.cs`
- Test: `src/ConsoleModePro.Tests/NativeEngineServiceTests.cs`
- Test: `src/ConsoleModePro.Tests/SessionOrchestratorTests.cs`

**Interfaces:**
- Consumes: Tasks 1 & 5 (`NativeIpcBlock.TargetSyncIntervalOffset`, new `NativeFeatureFlags`, `DisplayCapabilities` helpers, `IUpscalerManager.InspectGame`).
- Produces:
  - `INativeIpcStore.WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0)` (writes `TargetSyncInterval` at offset `184` *inside* the odd/even `ConfigSequence` seqlock)
  - `INativeEngineService.AttachAndConfigure(..., string? expectedExePath = null, uint targetSyncInterval = 0)`
  - `INativeEngineService.UpdateActiveConfig(..., uint targetSyncInterval = 0)`
  - `SessionOrchestrator` constructor adds optional `IUpscalerManager? upscalerManager = null`
  - `SessionOrchestrator.BuildFeatureFlags(GameProfile profile, GlobalSettings global, bool managedFrameGenDeployed = false)`

- [ ] **Step 1: Add unit tests in `NativeEngineServiceTests.cs` and `SessionOrchestratorTests.cs` (including Review Focus #4)**

- Verify `NativeEngineService.GetStatus()` maps `ScanoutJudderCount`, `ScanoutJitterUs / 1000.0`, `GpuWaitTimeUs / 1000.0`, and `ActiveSyncInterval` into `FrameStabilitySnapshot`, and preserves `FlagGpuFencePacing | FlagVrrMode | FlagFrameGenAware` in `ActiveFlags`.
- Verify `WriteHostConfig` writes `targetSyncInterval` inside the odd/even seqlock.
- Verify `SessionOrchestrator.ActivateProfile`:
  - VRR + `Cinematic30` on `144 Hz` display supporting `[60, 120, 144]` switches to `120 Hz`, saves `RecoveryState` (`OriginalRefreshRateHz = 144, AppliedRefreshRateHz = 120`), and restores `144 Hz` on `Deactivate()`.
  - **Review Focus #4:** 240 Hz VRR panel currently running at `120 Hz` desktop mode with `EnableVrrSafeCap = true` and `Custom 120` clamps target FPS to **`116`** (not `225`).
  - `FixedIntegerRefresh` + `Balanced40` @ `120 Hz` passes `targetSyncInterval = 3u` and does NOT set `FlagVrrMode`.
  - `Vrr` passes `targetSyncInterval = 0u` and sets `FlagVrrMode`.
  - `managedFrameGenDeployed = true` (from mocked `IUpscalerManager`) or `EnableFrameGenCoordination = true` sets `FlagFrameGenAware`.

- [ ] **Step 2: Update `INativeEngineService.cs`, `NativeEngineService.cs`, and `SessionOrchestrator.cs`**

Update `KnownFeatureFlagsMask`, `WriteHostConfig` (writing offset `184` inside the odd/even seqlock), `AttachAndConfigure`/`UpdateActiveConfig` (`targetSyncInterval = 0`), `GetStatus()` telemetry mapping, and `SessionOrchestrator` (LFC ceiling switch with `RecoveryState`, active-Hz `EnableVrrSafeCap` trigger+clamp, `targetSyncInterval`, `managedFrameGenDeployed` lookup via `_upscalerManager?.InspectGame(profile).HasManagedFrameGenDll == true`, and `BuildFeatureFlags`). Note: update any fake `INativeEngineService` implementations inside `src/ConsoleModePro.Tests/` to match the new optional parameter signature.

- [ ] **Step 3: Build C# test project**

Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
Expected: `0 Warning(s) 0 Error(s)`.

- [ ] **Step 4: Commit**

```bash
git add src/ConsoleModePro/Services/Interfaces/INativeEngineService.cs src/ConsoleModePro/Services/NativeEngineService.cs src/ConsoleModePro/Services/SessionOrchestrator.cs src/ConsoleModePro.Tests/NativeEngineServiceTests.cs src/ConsoleModePro.Tests/SessionOrchestratorTests.cs src/ConsoleModePro.Tests/StabilityGuardTests.cs
git commit -m "feat: wire VRR ceiling, VRR-Safe Cap, FG flag, and sync interval in orchestrator"
```

---

### Task 7: Stability Guard Shader-Spike Filtering & `ScanoutCadenceDrift`

**Files:**
- Modify: `src/ConsoleModePro/Services/BottleneckAnalyzer.cs`
- Modify: `src/ConsoleModePro/Services/AutoTierController.cs`
- Modify: `src/ConsoleModePro/Services/StabilityGuardService.cs`
- Test: `src/ConsoleModePro.Tests/StabilityGuardTests.cs`

**Interfaces:**
- Consumes: Task 1 (`StabilityVerdict.ScanoutCadenceDrift`, `FrameStabilitySnapshot` scanout fields).
- Produces:
  - `BottleneckAnalyzer`: tracks rolling work-time median window (12 samples) and `_lastScanoutJudderCount` / `LastDeltaScanoutJudder`; exposes `public bool LastSampleWasShaderSpike { get; private set; }` and `public uint LastDeltaScanoutJudder { get; private set; }`.
  - `AutoTierController.Evaluate(...)`: adds optional trailing `bool isShaderSpike = false` parameter; when `isShaderSpike` is true, **freeze** `_overloadStreak` (neither increment nor reset) and return `AutoTierDecision.NoChange`.
  - `StabilityGuardService.ProcessTick(...)`: passes `_analyzer.LastSampleWasShaderSpike` to `_autoTier.Evaluate(...)`.
  - `StabilityGuardService.BuildDiagnosticReportMarkdown()`: includes `Scanout Jitter`, `Scanout Judder`, `GPU Wait`, and `Active SyncInterval`.

- [ ] **Step 1: Add failing tests in `StabilityGuardTests.cs` (including Review Focus #5)**

- **Shader-spike freeze (Review Focus #5):** Warm up at 60 FPS (`16.67 ms`) with 12 samples of `10.0 ms` work (median `<= 85%` of budget = `14.17 ms`). Inject 1–2 frame hitch (`deltaHitches <= 2`, `LastWorkTimeMs = 28 ms`). Assert `BottleneckAnalyzer.LastSampleWasShaderSpike == true`, verdict stays `Stable` with detail containing `"Transient shader/traversal spike filtered"`, and `AutoTierController` does NOT increment `_overloadStreak` or step down. Also verify an active streak of 3 stays frozen (not reset to 0) on a single spike.
- **`ScanoutCadenceDrift` detection & precedence (Review Focus #5):**
  - CPU work within budget + `ScanoutJitterMs = 4.5` (or `deltaScanoutJudder >= 2`), no background hog / memory stall -> emits `StabilityVerdict.ScanoutCadenceDrift`.
  - Same scanout jitter WITH `TopBackgroundProcessCpuPercent = 20.0` -> emits `StabilityVerdict.BackgroundInterference` (takes precedence).
  - Same scanout jitter WITH `VramUsagePercent = 96.0` -> emits `StabilityVerdict.MemoryOrPagingHitch` (takes precedence).
- **Markdown report:** contains `"Scanout Jitter"`, `"Scanout Judder"`, `"GPU Wait"`, and `"SyncInterval"`.

- [ ] **Step 2: Implement shader-spike median filter and `ScanoutCadenceDrift` in `BottleneckAnalyzer.cs`, `AutoTierController.cs`, and `StabilityGuardService.cs`**

In `BottleneckAnalyzer.Evaluate(...)`, keep verdict order:
1. Warmup (`Unknown`)
2. `BackgroundInterference`
3. `MemoryOrPagingHitch`
4. `ScanoutCadenceDrift` (when `workWithinBudget && (frame.ScanoutJitterMs >= Math.Max(2.0, budgetMs * 0.10) || deltaScanoutJudder >= 2)`)
5. Shader-spike filtered `Stable` (when `deltaHitches is > 0 and <= 2` and `medianWorkMs <= budgetMs * 0.85` and `overrunRatio < 0.08`)
6. Normal `Stable`
7. `CpuBound` / `GpuBound` / `PacingJitter`.

- [ ] **Step 3: Build C# test project**

Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
Expected: `0 Warning(s) 0 Error(s)`.

- [ ] **Step 4: Commit**

```bash
git add src/ConsoleModePro/Services/BottleneckAnalyzer.cs src/ConsoleModePro/Services/AutoTierController.cs src/ConsoleModePro/Services/StabilityGuardService.cs src/ConsoleModePro.Tests/StabilityGuardTests.cs
git commit -m "feat: add shader-spike filtering and ScanoutCadenceDrift to Stability Guard"
```

---

### Task 8: WPF UI Controls & Final Verification

**Files:**
- Modify: `src/ConsoleModePro/UI/MainWindow.xaml`
- Modify: `src/ConsoleModePro/UI/MainWindow.xaml.cs`
- Test: `src/ConsoleModePro.Tests/ControlCenterTests.cs`

**Interfaces:**
- Consumes: Task 1 (`GameProfile.EnableGpuFencePacing`, `EnableVrrSafeCap`, `EnableFrameGenCoordination`, `FrameStabilitySnapshot` scanout fields).
- Produces: Three profile checkboxes in `MainWindow.xaml` (`GpuFencePacingCheck`, `VrrSafeCapCheck`, `FrameGenCoordCheck`) wired in `LoadSelectedProfileToEditor()` / `SaveEditorToSelectedProfile()`, and scanout jitter + active sync mode text in the Stability Guard status readout.

- [ ] **Step 1: Add the three Win2000 Dark Edition checkboxes in `MainWindow.xaml` (right under `AllowTearingCheck` / `ForceFlipModelCheck`)**

- `GpuFencePacingCheck`: `"GPU-Synced Pacing (VRR Smoothness)"`
- `VrrSafeCapCheck`: `"VRR-Safe Ceiling Cap (stay inside VRR range)"`
- `FrameGenCoordCheck`: `"Frame Gen Coordination (OptiScaler / native FG)"`

- [ ] **Step 2: Wire load/save bindings and Stability Guard scanout readout in `MainWindow.xaml.cs`**

Preserve explicit WPF `CS0104` aliases (`Application`, `MessageBox`, `Brush`, `OpenFileDialog`) and keep WinForms isolated to `TrayManager.cs`. Format scanout jitter and active sync mode (`VRR` when `ActiveSyncInterval == 0`, else `Sync {ActiveSyncInterval}`) in the existing Stability Guard telemetry line.

- [ ] **Step 3: Add formatting helper test (if extracted) in `ControlCenterTests.cs` and run full verification**

Run:
```bash
cmake --build build-native-tests --target frame_pacer_tests && ctest --test-dir build-native-tests --output-on-failure && dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal
```
Expected: `frame_pacer_tests` PASS (`100% tests passed`), full `.NET 10` solution build `0 Warning(s) 0 Error(s)`.

- [ ] **Step 4: Commit**

```bash
git add src/ConsoleModePro/UI/MainWindow.xaml src/ConsoleModePro/UI/MainWindow.xaml.cs src/ConsoleModePro.Tests/ControlCenterTests.cs
git commit -m "feat: add GPU pacing, VRR-Safe Cap, and Frame Gen toggles to MainWindow"
```

---

## Self-Review

1. **Spec coverage:** Every spec item maps to a task — IPC extensions (Task 1), DX12/DX11 swapchain policy + `ComputeEffectiveSyncInterval` (Task 2), `FramePacer` scanout + adaptive serial→pipelined + FG skip (Task 3), `dxgi_hook` late-attach + fences/queries + post-`Present()` waitable wait + `GetFrameStatistics` + overlay (Task 4), `DisplayCapabilities` + manifest-only FG detection (Task 5), `NativeEngineService` + `SessionOrchestrator` LFC ceiling & active-Hz VRR-Safe Cap (Task 6), `BottleneckAnalyzer` + `AutoTierController` shader-spike freeze & `ScanoutCadenceDrift` + report (Task 7), `MainWindow` UI (Task 8).
2. **Step scan:** Every step specifies exact files, signatures, values, and checkable commands; no TBD placeholders or full implementation transcripts.
3. **Type consistency:** Flag names (`FlagGpuFencePacing`, `FlagVrrMode`, `FlagFrameGenAware`), verdict (`ScanoutCadenceDrift = 7`), IPC offsets (`184..204`), helper names (`ComputeVrrSafeCapFps`, `GetBestVrrCeilingHz`, `ComputeFixedSyncInterval`, `ComputeEffectiveSyncInterval`, `ShouldSkipForFrameGen`, `UsePipelinedGpuSync`, `RecordScanoutSample`), and `GameProfile` properties match across all tasks.
4. **Review Focus:** All 5 high-risk edge cases are listed and pinned directly to tests in Tasks 2, 3, 5, 6, and 7.
5. **Proportion:** Concise task list with signatures and assertions only; matches the spec's scope cleanly.
