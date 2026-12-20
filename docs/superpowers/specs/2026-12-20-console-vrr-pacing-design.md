# Cadence v1.3 Phase 1 — Console Motion & VRR Pacing Engine Design Spec

**Date:** 2026-12-20  
**Execution Strategy:** Inline (single-session) for cost efficiency  
**Status:** Approved by user

---

## Intent & Why

When playing on PC with a **controller + VRR**, Cadence currently reports a flat `30.0 FPS` or `40.0 FPS` on its in-game overlay while gameplay still feels noticeably choppier and more sluggish than a PS5/Xbox.

Codebase inspection verified four root causes:

1. **Pre-`Present()` CPU pacing instead of GPU-completion pacing:** In `hook_runtime.cpp` and `frame_pacer.cpp`, `FramePacer::Pace()` sleeps on the CPU clock *before* GPU rendering completes and records frame times before calling `Present()`. Because VRR displays refresh when the GPU finishes—not when the CPU calls `Present()`—frame-to-frame GPU render-time variance (e.g., 6 ms vs. 16 ms) swings real physical refresh intervals (e.g., 35 ms / 15 ms) while the overlay draws a flat line.
2. **DX12 swapchain bypass & missing VRR/low-latency overrides:** `HookedCreateSwapChain` and `HookedCreateSwapChainForHwnd` in `dxgi_hook.cpp` bail out when `!IsDirectX11Device(pDevice)`, leaving DX12 titles with the default 3-frame present queue (~75–100 ms controller lag at 30/40 FPS) and without `DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING` or `SetMaximumFrameLatency(1)`. Meanwhile, `ComputePresentFlagsForSync` leaves in-game `SyncInterval = 1` intact in VRR mode instead of switching to tearing-enabled `SyncInterval = 0`.
3. **Sub-48 Hz VRR floor & non-multiple refresh ceilings:** Both `30 FPS` and `40 FPS` sit below the typical `48 Hz` VRR hardware floor and depend on LFC frame doubling/tripling. On non-multiple desktop refresh rates (e.g., 144 Hz or 165 Hz), LFC cadence cannot align evenly.
4. **Stability Guard & Section 2 gaps:** `AutoTierController` lacks shader-compilation/traversal spike filtering, `DisplayCapabilities` lacks a VRR-Safe Ceiling Cap for high-FPS profiles, and Cadence does not yet coordinate pacing with OptiScaler Frame Generation DLLs.

---

## Goals, Non-Goals & Anti-Goals

### Goals
- **GPU-Completion Fence Pacing (DX12 & DX11):** Synchronize pacing to real GPU work completion (`ID3D12Fence` via `Dx12QueueRegistry` on DX12; `ID3D11Query` `D3D11_QUERY_EVENT` on DX11) so `Present()` fires right at the target deadline with finished GPU work, producing uniform `25.00 ms` / `33.33 ms` physical VRR refreshes and fresh controller input sampling immediately after `Present()`.
- **DX12 + DX11 Swapchain Queue & VRR Unlock:** Extend swapchain flag injection (`ALLOW_TEARING`, `FRAME_LATENCY_WAITABLE_OBJECT`, and `SetMaximumFrameLatency(1)`) to DX12 as well as DX11. In `SyncStrategy.Vrr`, enforce `SyncInterval = 0` + `DXGI_PRESENT_ALLOW_TEARING` on tearing-capable windowed/borderless flip swapchains. In `SyncStrategy.FixedIntegerRefresh`, enforce hardware VBlank integer division (`SyncInterval = 2` for 30@60, `3` for 40@120, `4` for 30@120).
- **LFC-Clean VRR Ceiling & VRR-Safe Cap:** For VRR sessions targeting `< 48 FPS` (`Cinematic30` / `Balanced40`) when the active monitor Hz is not a clean integer multiple of the target FPS (e.g., 144/165 Hz), automatically step the VRR ceiling to `240 Hz` or `120 Hz` (when supported, recorded atomically in `RecoveryState` and restored on exit) for clean LFC multiples (`30×4`, `40×3`). Add a per-profile **VRR-Safe Cap** toggle (`Hz - ceil(Hz² / 4096)`, e.g., `116 FPS @ 120 Hz`, `138 FPS @ 144 Hz`, `158 FPS @ 165 Hz`, `225 FPS @ 240 Hz`) for high-FPS / Custom VRR profiles.
- **Real Hardware Scanout Telemetry & Stability Guard:** Sample `IDXGISwapChain::GetFrameStatistics` (`PresentRefreshCount` & `SyncQPCTime` deltas, falling back to post-`Present` GPU-completion intervals in exclusive fullscreen where `GetFrameStatistics` is unavailable) to report real physical scanout jitter and cadence drift (`StabilityVerdict.ScanoutCadenceDrift = 7`) in both Stability Guard and the in-game overlay.
- **Shader-Stutter Filtering & Frame Gen Awareness:** Filter isolated 1–2 frame shader/traversal spikes in `BottleneckAnalyzer` / `AutoTierController` when rolling median GPU work stays within budget. Add OptiScaler Frame Gen coordination (`EnableFrameGenCoordination`) so Cadence detects deployed FG DLLs (`dlssg_to_fsr3_amd_is_better.dll` / `nvngx_dlssg.dll`) and avoids double-sleeping interpolated `Present()` submissions.

### Non-Goals
- No SignPath code signing, WinGet/Scoop packaging, or internal `ConsoleModePro` → `Cadence` namespace/DLL rename.
- No DLL-injected dynamic resolution scaling (ruled out because games already hold stable 30/40 FPS and generic DXGI hooks cannot safely resize internal 3D render targets).
- No Multi-Monitor/TV targeting, per-game Windows HDR auto-toggle, or non-Steam storefront discovery (deferred to Phases 2 & 3).
- No synthetic post-`Present` motion-blur shaders.

### Anti-Goals
- Never break DXGI swapchain creation if a game rejects upgraded flags (always retry with the unmodified descriptor).
- Never block indefinitely on a GPU fence, query, or waitable handle (use a bounded 50 ms timeout so device-removed, alt-tab, or loading screens never deadlock).
- Never break the 256-byte binary IPC layout (`IpcBlock` / `NativeIpcBlock`).
- Never change live monitor refresh rates (`ChangeDisplaySettingsExW`) or inject DLLs into live processes during builds or automated tests.

---

## Constraints
- Target `.NET 10` (`net10.0-windows`, x64) for WPF and **C++20** (MSVC x64) for `ConsoleModePro.Hook.x64.dll`.
- Keep `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h` and `src/ConsoleModePro/Services/NativeIpcProtocol.cs` strictly binary-compatible (256-byte packed struct, 8-byte alignment, matching offsets, magic `0x434D5031`, version `1`).
- Keep WinForms isolated to `src/ConsoleModePro/UI/TrayManager.cs` and keep explicit WPF aliases (`Application`, `MessageBox`, `Brush`, `OpenFileDialog`) in `.xaml.cs` files.
- Enforce the protected executable blocklist everywhere.
- Automated tests in `src/ConsoleModePro.Tests` must mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.

---

## Approaches Considered

| Approach | Description | Trade-offs | Decision |
| --- | --- | --- | --- |
| **Approach A (Selected)** | GPU-fence-paced VRR + DX12/DX11 VRR & 1-frame queue unlock + LFC-clean Hz ceiling + hardware `SyncInterval` for Fixed-Hz + real scanout Stability Guard + shader-spike filtering & FG awareness. | Requires per-swapchain DX11/DX12 GPU completion sync and a small IPC carve-out from `reserved[72]`, but directly eliminates both VRR GPU-variance judder and DX12 queue lag while keeping Fixed-Hz `SyncInterval = 2/3/4` available as a fallback. | **Selected** |
| **Approach B** | Bypass VRR below 48 FPS and always force Fixed 120/60 Hz `SyncInterval = 2/3/4`. | Avoids monitor LFC quirks entirely, but causes mode-switch blanking and harsher drops on single-frame misses. Its `SyncInterval = 2/3/4` lock is already included inside Approach A under `FixedIntegerRefresh`. | Rejected as primary |
| **Approach C** | Lightweight post-`Present` CPU pacing + DX12 queue clamp without GPU fences. | Smallest change and cuts controller queue lag, but leaves per-frame GPU render-time swings causing uneven VRR refreshes. | Rejected |

---

## Technical Design

### 1. Binary-Compatible 256-Byte IPC Extensions
Files:
- `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h`
- `src/ConsoleModePro/Services/NativeIpcProtocol.cs`

Keep `kIpcMagic = 0x434D5031`, `kIpcVersion = 1`, `sizeof(IpcBlock) == 256`, `Pack = 8`, and all existing field offsets `0..183` unchanged.

- **New `FeatureFlags` / `NativeFeatureFlags` bits** (leaving bits `0, 1, 2, 5, 6` untouched):
  - `FlagGpuFencePacing = 1u << 3`
  - `FlagVrrMode = 1u << 4`
  - `FlagFrameGenAware = 1u << 7`
- **New `StabilityVerdictCode` / `StabilityVerdict` value:**
  - `ScanoutCadenceDrift = 7`
- **New fields carved from `reserved[72]` at offset `184` (leaving `reserved[52]` at offset `204`):**

| Offset | Type | Field | Writer | Meaning |
| --- | --- | --- | --- | --- |
| `184` | `uint32_t` | `target_sync_interval` | Host (inside odd/even `ConfigSequence` seqlock) | `0` = VRR/tearing passthrough; `1..4` = Fixed-Hz integer VBlank divisor |
| `188` | `uint32_t` | `scanout_judder_count` | Hook | Count of physical scanout cadence mismatches |
| `192` | `uint32_t` | `scanout_jitter_us` | Hook | MAD jitter (µs) of physical scanout intervals |
| `196` | `uint32_t` | `gpu_wait_time_us` | Hook | Rolling average GPU completion wait (µs) |
| `200` | `uint32_t` | `active_sync_interval` | Hook | Active DXGI `SyncInterval` applied at `Present()` |

Add matching `static_assert` checks in `ipc_protocol.h` and update `NativeIpcProtocolTests.cs` plus `KnownFeatureFlagsMask` in `NativeEngineService.cs`.

---

### 2. Native Hook (`ConsoleModePro.Hook` — C++20)

#### Swapchain Policy (`swapchain_policy.h` / `swapchain_policy.cpp`)
- Extend `SwapChainUpgradeRequest` with `bool is_dx12 = false;`.
  - For **DX11**: keep existing scoped Blt→Flip upgrade behavior (`windowed`, non-MSAA, non-sRGB, flip-compatible format).
  - For **DX12**: swapchains are already flip-model; never alter `SwapEffect`. Inject `kDxgiFlagAllowTearing` when `want_allow_tearing && tearing_supported`, and inject `kDxgiFlagFrameLatencyWaitableObject` **only** when `want_waitable_object` is true (so DXGI's automatic `Present()` throttling is never disabled without an active wait on the handle). Upgrade `buffer_count < 2` only if needed, and preserve injected flags across `ResizeBuffers`.
  - For **DX11 non-waitable swapchains** when `FlagGpuFencePacing` is enabled without `WaitableSwapChain` mode, clamp queue depth via `IDXGIDevice1::SetMaximumFrameLatency(1)` rather than injecting an unused waitable object.
- Add pure helper `ComputeEffectiveSyncInterval(...)`:
  - Inputs: `raw_sync_interval`, `target_sync_interval`, `want_vrr_mode`, `want_allow_tearing`, `has_allow_tearing`, `is_fullscreen`, `present_flags`.
  - If `present_flags & kDxgiPresentTest`, return `raw_sync_interval` unchanged.
  - If `want_vrr_mode && want_allow_tearing && has_allow_tearing && !is_fullscreen`, return `0u` (paired with `DXGI_PRESENT_ALLOW_TEARING`).
  - If `!want_vrr_mode && target_sync_interval >= 1u && target_sync_interval <= 4u`, return `target_sync_interval` for exact hardware VBlank division (`2`, `3`, `4`).
  - Otherwise return `raw_sync_interval`.

#### DXGI Hook & GPU Completion Sync (`dxgi_hook.cpp`)
- Extend `HookedCreateSwapChain` and `HookedCreateSwapChainForHwnd` to track DX12 swapchains alongside DX11, keeping `TryRegisterD3D12SwapChainQueue` intact and always falling back to the unmodified descriptor if DXGI rejects the upgrade.
- **Late-attached swapchains:** Because auto-apply and launch inject after process startup, lazily initialize `SwapChainTrackInfo` (including `ComDestructionNotifier`, `has_allow_tearing` read from `GetDesc()`, and per-swapchain GPU completion sync resources) on the first intercepted `Present()` if the swapchain was created prior to injection. Late-attached swapchains that lack `DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING` cannot receive `DXGI_PRESENT_ALLOW_TEARING`; they still receive GPU completion sync and report `active_sync_interval`, allowing Stability Guard to detect `ScanoutCadenceDrift` and suggest launching through Cadence so swapchain creation is intercepted.
- Call `IDXGISwapChain2::SetMaximumFrameLatency(1)` whenever `FRAME_LATENCY_WAITABLE_OBJECT` is injected on either DX11 or DX12, storing the waitable handle in `SwapChainTrackInfo` and closing it on destruction. Always wait on any hook-owned waitable handle **after** `Present()` (bounded 50 ms) whenever the handle is owned (regardless of pacing mode) so DXGI queue throttling stays intact and the game thread blocks before the next input-sampling cycle rather than holding a completed frame before flip.
- **Adaptive per-swapchain GPU completion sync** (cleaned up on swapchain destruction):
  - **DX12:** Hook-owned `ID3D12Fence` + auto-reset event `HANDLE` + monotonic fence value. Resolve the active `ID3D12CommandQueue` via `GlobalDx12QueueRegistry()` (preferring `HasAuthoritativeQueue()`; falling back to the highest-submission-count DIRECT queue for late-attached swapchains, skipping gracefully if unresolved or device-removed). Wrap any internal queue work with `ScopedInternalDx12ExecuteGuard`.
  - **DX11:** Hook-owned `ID3D11Query` (`D3D11_QUERY_EVENT`) ring of 2 queries so both current-frame and previous-frame completion tracking work without reallocations.
  - **Adaptive Serial → 1-Frame Pipelined mode:** Default to waiting on the **current frame's** fence/query (bounded `50 ms`) before `FramePacer::Pace()` and `Present()` so VRR flips align tightly with finished GPU work and lowest controller lag. Track rolling `cpu_time_us + gpu_wait_us`; if the serial sum exceeds `105%` of the frame budget for 8 consecutive frames (e.g., `12 ms` CPU + `18 ms` GPU at `40 FPS / 25 ms`), automatically switch that swapchain to **1-frame pipelined** mode (wait on frame `N-1`'s fence/query before `Present(N)`) so CPU recording of frame `N` overlaps GPU execution of frame `N-1`. Return to serial mode once rolling serial time drops back below `90%` of the budget for 16 consecutive frames.
- Reorder `ExecuteDxgiPresentPipeline`:
  1. Skip on `DXGI_PRESENT_TEST` or recursive `depth_before > 0`.
  2. Ensure `SwapChainTrackInfo` (and GPU sync objects when `FlagGpuFencePacing` is active) is lazily initialized for late-attached swapchains.
  3. If `FlagGpuFencePacing` is active and this submission is not an FG-interpolated frame, run the bounded (50 ms) adaptive GPU completion wait and record `gpu_wait_us`.
  4. Run `FramePacer::Pace()` (passing `gpu_wait_us` and `frame_gen_aware`) so `Present()` fires immediately at the target deadline with GPU work complete.
  5. Render in-game overlay callback as before.
  6. Compute `effective_sync_interval` and `final_flags` (enforcing `DXGI_PRESENT_ALLOW_TEARING` whenever `effective_sync_interval == 0` in VRR tearing mode and clearing it whenever `effective_sync_interval > 0`).
  7. Call original `Present` / `Present1` (preserving existing DX11 flip-upgrade OM RTV save/restore).
  8. Record `active_sync_interval` and (unless skipped as an FG-interpolated frame or multi-frame FG output) sample `IDXGISwapChain::GetFrameStatistics(&stats)` to feed `FramePacer::RecordScanoutSample(...)` (falling back to post-`Present` QPC timestamp intervals when `GetFrameStatistics` fails or returns `DXGI_ERROR_FRAME_STATISTICS_DISJOINT`).
  9. If the swapchain owns a waitable handle, wait on it **after** `Present()` (bounded 50 ms) before returning to the game thread for the next input sample.
- **Frame Gen Awareness (`FlagFrameGenAware`):** Compare each `Present()` entry timestamp against the **immediately preceding `Present()`**. When `FlagFrameGenAware` is enabled and the delta is `< 35%` of the base target interval, treat it as an interpolated FG submission:
  - Skip the pacer sleep and GPU fence stall for that call.
  - Do **not** advance `next_deadline_ns_`.
  - Still increment `frame_count` and update `avg_fps_x100` so the overlay reports true output FPS, while leaving `hitch_count`, `last_work_time_us`, and `RecordScanoutSample()` cadence-drift checks anchored to base paced frames (and suppressing `ScanoutCadenceDrift` when output FPS exceeds `1.5×` base target FPS).

#### Frame Pacer & Telemetry (`frame_pacer.h` / `frame_pacer.cpp`)
- Extend `PacerTelemetry` with:
  - `uint32_t scanout_judder_count`
  - `uint32_t scanout_jitter_us`
  - `uint32_t gpu_wait_time_us`
  - `uint32_t active_sync_interval`
- Add `RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats)` to track real scanout-to-scanout deltas in a rolling window, compute MAD `scanout_jitter_us`, and increment `scanout_judder_count` when consecutive hardware `PresentRefreshCount` deltas diverge from the expected integer multiple (in Fixed-Hz mode) or when real scanout interval deviates by more than `20%` from the target interval while capped (in VRR mode).
- Track rolling `gpu_wait_time_us` and adaptive serial-vs-pipelined state.
- Keep all pure pacing, FG-skip, adaptive-sync switching, and scanout calculations deterministic and unit-testable with injectable clock/sleep callbacks in `native/tests/frame_pacer_tests.cpp`.

#### IPC & Overlay (`ipc_client.h` / `ipc_client.cpp` / `hook_runtime.cpp` / `overlay_state.cpp` / `overlay_renderer.cpp`)
- Read `target_sync_interval` inside `IpcClient::ReadConfig()`'s seqlock and propagate `FlagGpuFencePacing`, `FlagVrrMode`, `FlagFrameGenAware`, and `target_sync_interval` in `HookConfigSnapshot` / `hook_runtime`.
- Write `scanout_judder_count`, `scanout_jitter_us`, `gpu_wait_time_us`, and `active_sync_interval` inside `IpcClient::WriteTelemetry()`.
- Update overlay Mini/Graph HUD to display scanout jitter, active `SyncInterval` (`VRR` vs `Sync 2/3/4`), GPU-pace indicator, and `ScanoutCadenceDrift` verdict label.

---

### 3. Managed App (`ConsoleModePro` — .NET 10)

#### Models (`GameProfile.cs`, `StabilityModels.cs`, `UpscalerModels.cs`)
- `GameProfile`: Add:
  - `public bool EnableGpuFencePacing { get; set; } = true;`
  - `public bool EnableVrrSafeCap { get; set; } = false;`
  - `public bool EnableFrameGenCoordination { get; set; } = false;`
  Update `Clone()`.
- `StabilityModels.cs`:
  - Add `ScanoutCadenceDrift = 7` to `StabilityVerdict`.
  - Extend `FrameStabilitySnapshot` with optional default-valued properties (`uint ScanoutJudderCount = 0`, `double ScanoutJitterMs = 0.0`, `double GpuWaitTimeMs = 0.0`, `uint ActiveSyncInterval = 0`) so existing tests stay concise and readable.
- `UpscalerModels.cs` & `UpscalerManager.cs`:
  - Extend `GameUpscalerInspection` with `bool HasManagedFrameGenDll = false` (defaulted for backwards compatibility), populated **strictly** from `.consolemode-upscaler-manifest.json` when `OptiScalerDeployed == true` and the manifest tracks `dlssg_to_fsr3_amd_is_better.dll` or `nvngx_dlssg.dll` (never from arbitrary native game-folder `nvngx_dlssg.dll` files, avoiding false positives when Frame Gen is disabled).

#### Display Capabilities (`DisplayCapabilities.cs`)
- `public static int ComputeVrrSafeCapFps(int activeHz)`:
  - Formula: `activeHz - (int)Math.Ceiling((activeHz * activeHz) / 4096.0)`, clamped to `[15, 360]`.
  - Key results: `60 → 59`, `120 → 116`, `144 → 138`, `165 → 158`, `240 → 225`.
- `public int? GetBestVrrCeilingHz(TargetFpsMode mode)`:
  - Applies only to `Cinematic30` and `Balanced40` (targets `< 48 FPS`).
  - If `CurrentRefreshRateHz` is already a clean multiple (`Is30Multiple` for 30 FPS, `Is40Multiple` for 40 FPS), return `null` (no mode switch needed).
  - Otherwise prefer `240` (or `239`), then `120` (or `119`) if present in `SupportedRefreshRatesHz`; else `null`.
- `public static uint ComputeFixedSyncInterval(TargetFpsMode mode, int activeHz)`:
  - Returns exact integer divisor in `1..4` when `activeHz` is a valid multiple of the mode's FPS (`30@60 → 2`, `30@120 → 4`, `40@120 → 3`, `60@60 → 1`, `60@120 → 2`, `60@240 → 4`), or `0` otherwise.

#### Orchestrator & Native Engine Service (`SessionOrchestrator.cs`, `NativeEngineService.cs`, `INativeEngineService.cs`)
- Extend `NativeEngineService.KnownFeatureFlagsMask` to include `FlagGpuFencePacing`, `FlagVrrMode`, and `FlagFrameGenAware`.
- Extend `INativeEngineService.AttachAndConfigure` and `UpdateActiveConfig` with `uint targetSyncInterval = 0` (propagated into `NativeHostConfigPayload` / `NativeIpcBlock.TargetSyncInterval` inside the existing seqlock).
- Add optional `IUpscalerManager? upscalerManager = null` parameter to `SessionOrchestrator`'s constructor (defaulting to `null` so existing mocked tests remain unchanged) and add `bool managedFrameGenDeployed = false` optional parameter to `BuildFeatureFlags`.
- In `SessionOrchestrator`:
  - For `SyncStrategy.Vrr` + `Cinematic30`/`Balanced40`, query `caps.GetBestVrrCeilingHz(profile.TargetFpsMode)` and switch Hz with the existing atomic `RecoveryState` save/restore if non-null.
  - When `profile.EnableVrrSafeCap && profile.SyncStrategy == SyncStrategy.Vrr`, use the **active** refresh rate (`postSwitchCaps.CurrentRefreshRateHz > 0 ? postSwitchCaps.CurrentRefreshRateHz : caps.MaxRefreshRateHz`) for **both** the trigger threshold and the clamp: if target FPS `>= ComputeVrrSafeCapFps(activeHz)`, clamp target FPS to `ComputeVrrSafeCapFps(activeHz)`.
  - Compute `targetSyncInterval = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh ? DisplayCapabilities.ComputeFixedSyncInterval(effectiveMode, effectiveHz) : 0u`.
  - In `BuildFeatureFlags`, set:
    - `FlagGpuFencePacing` when `profile.EnableGpuFencePacing`.
    - `FlagVrrMode` when `profile.SyncStrategy == SyncStrategy.Vrr`.
    - `FlagFrameGenAware` when `profile.EnableFrameGenCoordination || managedFrameGenDeployed`.
  - Surface the new scanout telemetry fields in `NativeEngineService.GetStatus()` -> `FrameStabilitySnapshot`.

#### Stability Guard (`BottleneckAnalyzer.cs`, `AutoTierController.cs`, `StabilityGuardService.cs`)
- **Shader-stutter / traversal spike filtering:** Track a small rolling window of work-time samples inside `BottleneckAnalyzer` / `AutoTierController`. When isolated hitches occur (`deltaHitches <= 2`) while rolling median work time stays `<= 85%` of frame budget, flag the sample as transient shader/traversal stutter:
  - In `AutoTierController`, **freeze** `_overloadStreak` (leave unchanged rather than incrementing or wiping out a genuine sustained streak), so isolated shader spikes starting from `0` never trigger a step-down.
  - In `BottleneckAnalyzer`, emit `StabilityVerdict.Stable` (or keep `PacingJitter` if sustained jitter remains elevated) with detail noting `"Transient shader/traversal spike filtered"`.
- **`StabilityVerdict.ScanoutCadenceDrift` precedence:** Evaluate **after** `BackgroundInterference` and `MemoryOrPagingHitch` (which can explain the hitch first) and **before** `Stable` / `PacingJitter` whenever `workWithinBudget` is true and either `frame.ScanoutJitterMs >= max(2.0, budgetMs * 0.10)` or `deltaScanoutJudder >= 2`. Recommend enabling GPU-Synced Pacing, disabling in-game V-Sync in VRR mode, launching via Cadence if a late-attached swapchain lacks `ALLOW_TEARING`, or trying Fixed 120 Hz integer lock.
- Add scanout jitter, judder count, GPU wait time, and active `SyncInterval` to `StabilityGuardService.BuildDiagnosticReportMarkdown()`.

#### UI (`MainWindow.xaml`, `MainWindow.xaml.cs`)
- Add three concise Win2000 Dark Edition checkboxes in the profile pacing section:
  - `GPU-Synced Pacing (VRR Smoothness)` → `EnableGpuFencePacing`
  - `VRR-Safe Ceiling Cap` → `EnableVrrSafeCap`
  - `Frame Gen Coordination (OptiScaler)` → `EnableFrameGenCoordination`
- Display physical scanout jitter / active sync mode in the Stability Guard status readout.
- Maintain all existing WPF `CS0104` aliases and WinForms isolation in `TrayManager.cs`.

---

## Builder-Check Calls Made
All 7 items surfaced by the builder-check review were technical correctness decisions resolved directly above (flag any of these if you want a different behavior):
1. **Adaptive Serial → 1-Frame Pipelined GPU sync** instead of unconditional per-frame serialization (prevents dropping below target when `CPU + GPU > budget` while preserving tight VRR flip alignment when within budget).
2. **`FRAME_LATENCY_WAITABLE_OBJECT` injected only when actively waited on** (with guaranteed post-`Present()` wait whenever owned), and `IDXGIDevice1::SetMaximumFrameLatency(1)` used on non-waitable DX11 swapchains.
3. **Lazy init for late-attached swapchains** with `HasAuthoritativeQueue()` preferred and highest-count DIRECT queue fallback on DX12; late-attached swapchains lacking `ALLOW_TEARING` surface cleanly via `ScanoutCadenceDrift`.
4. **FG skip heuristic compares against the immediately preceding `Present()`**, keeps `frame_count`/`avg_fps_x100` counting output FPS, anchors `next_deadline_ns_`/hitches to base frames, and suppresses `ScanoutCadenceDrift` above `1.5×` base target FPS.
5. **Automatic FG detection checks `.consolemode-upscaler-manifest.json` only** (never arbitrary native `nvngx_dlssg.dll` files on disk); manual `EnableFrameGenCoordination` covers native in-game Frame Gen.
6. **Shader-spike filtering freezes `_overloadStreak`**, keeps verdict `Stable` on isolated spikes, and checks `ScanoutCadenceDrift` after `BackgroundInterference`/`MemoryOrPagingHitch` and before `Stable`/`PacingJitter`.
7. **VRR-Safe Ceiling Cap uses the active refresh rate** (`CurrentRefreshRateHz`, falling back to `MaxRefreshRateHz`) for both trigger threshold and clamp.

---

## Verification Strategy
- **C# Unit Tests (`dotnet test src/ConsoleModePro.Tests`):** Mock all hardware/engine interfaces (`IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, `IConfigStore`). Add coverage for:
  - `NativeIpcProtocolTests`: 256-byte size, exact field offsets `184..204`, new feature flag bits, and `ScanoutCadenceDrift = 7`.
  - `DisplayCapabilities` & `SessionOrchestratorTests`: `ComputeVrrSafeCapFps` (including 240 Hz panel running at 120 Hz), `GetBestVrrCeilingHz`, `ComputeFixedSyncInterval`, LFC ceiling `RecoveryState` restore, manifest-only FG detection & flag wiring, and `target_sync_interval` forwarding.
  - `StabilityGuardTests`: shader-spike filtering (`_overloadStreak` freeze, no premature step-down), `ScanoutCadenceDrift` precedence and detection when CPU looks flat but scanout jitters, and Markdown report fields.
- **Native C++ Tests (`native/tests/frame_pacer_tests.cpp` + swapchain policy checks):** Pure logic tests compiled and run via CMake/CTest (or host `g++` for platform-independent policy/pacer tests on Linux) verifying:
  - `ComputeEffectiveSyncInterval` across VRR tearing, VRR non-tearing fallback, Fixed-Hz `2/3/4`, and `DXGI_PRESENT_TEST`.
  - DX12 `EvaluateSwapChainUpgrade` (`ALLOW_TEARING`, `WAITABLE_OBJECT` gating, never mutating `SwapEffect`).
  - `FramePacer::RecordScanoutSample` jitter & judder detection, adaptive serial→pipelined hysteresis, and `FlagFrameGenAware` back-to-back skip guard.

---

## What's Left to the Builder
- Exact ImGui overlay text spacing/colors for the new scanout line and verdict badge.
- Exact rolling ring-buffer capacity for the median work-time calculation used by shader-stutter filtering (e.g., 8–16 samples).
- Helper decomposition for `dxgi_hook.cpp` per-swapchain GPU sync resources and unit test fixtures.
