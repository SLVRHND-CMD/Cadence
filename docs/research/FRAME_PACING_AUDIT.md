# Cadence — Frame-Pacing Pipeline Audit (PR C1)

**Date:** 2026-12-28  
**Branch:** `feat/phase-c1-frame-pacing-audit`  
**Baseline commit:** `c07c523e9a689e78445253f88b0f7c72bb9cdbd8` (PR #46 merge)  
**Scope:** Audit the DXGI, Vulkan, and OpenGL frame-pacing pipeline, verify telemetry/metric definitions and UI labels, fix the confirmed mixed-source scanout window bug, and add deterministic fake-clock tests.

---

## 1. Baseline Verification & Guardrails

- Verified `main` matches `c07c523` (PR #46 merge) with a clean working tree and no source drift since the Phase C handoff.
- Baseline native CTest suite passed 8/8 targets on Linux GCC 13.3.0.
- Preserved the 256-byte IPC contract (`native/Cadence.Hook/include/cadence/ipc_protocol.h` and `src/Cadence/Services/NativeIpcProtocol.cs`) unchanged.
- Preserved all pacing constants (`kSpinMarginNs = 1'500'000LL`, hitch/overrun thresholds, adaptive GPU-sync hysteresis counts), SyncInterval policy, GPU-fence defaults, and waitable-object behavior unchanged.
- No AMD Anti-Lag dependency or driver toggle was added; Anti-Lag state remains an external variable for future A/B hardware tests.
- The only production code change in PR C1 is the isolated scanout rolling-window reset on source change in `FramePacer::RecordScanoutSample` (`native/Cadence.Hook/src/frame_pacer.cpp:278-287`).

---

## 2. Per-API Timing Sequences (Hook Entry → Real Present → Post-Present)

### 2.1 DXGI (DirectX 11 & DirectX 12)

Entry points: `HookedPresent` (`dxgi_hook.cpp:1570`) and `HookedPresent1` (`dxgi_hook.cpp:1582`), both entering `ScopedPresentScope` and delegating to `ExecuteDxgiPresentPipeline` (`dxgi_hook.cpp:1285-1507`).

| Stage | Source | Exact Action | Timing / Latency Impact |
|---|---|---|---|
| 1. Skip guard | `dxgi_hook.cpp:1292-1295` | Bypass if `DXGI_PRESENT_TEST` is set or `depth_before > 0` (e.g., `Present1` → `Present` recursion). | Pass-through to original `Present`. |
| 2. API & FG-skip check | `dxgi_hook.cpp:1297-1321` | Detect DX11 vs. DX12 API; read `WantGpuFencePacing()`; evaluate `ShouldSkipPresentForFrameGen()` (true if FG-aware and `< 35%` of base interval since `last_any_present_ns_`); lazily track swapchain via `EnsureTrackedSwapChain` (may apply `IDXGIDevice1::SetMaximumFrameLatency(1)` on DX11 non-waitable swapchains when `want_gpu_fence` is enabled). | One mutex lookup; negligible on steady state. |
| 3. Bounded GPU completion wait | `dxgi_hook.cpp:1343-1347`, `1094-1256` | If `dxgi_can_process && want_gpu_fence && !is_fg_interpolated`, run `RunBoundedGpuCompletionWait`: DX12 signals `ID3D12Fence` and waits (`WaitForSingleObjectEx`, 50 ms cap) on current signal (serial) or previous signal (1-frame pipelined); DX11 issues `D3D11_QUERY_EVENT` + `Flush()` and polls `GetData` (64 `YieldProcessor()` spins, then `Sleep(1)`, 50 ms cap). Returns elapsed wait time as `gpu_wait_us`. | Gated behind `PresentArbiter::CanProcessPresent` (PR #54) and runs **before** `Pace()`. Wait duration is inside `last_work_time_us` and `last_frametime_us`. |
| 4. GPU execution timestamp close & poll | `dxgi_hook.cpp:1350-1363`, `239-301`, `470-571` | If `dxgi_can_process && want_gpu_timestamps && !is_fg_interpolated`, close active timestamp slot and non-blockingly poll the oldest pending slot in a 3-slot ring (`D3D11_ASYNC_GETDATA_DONOTFLUSH` for DX11; `GetCompletedValue()` + readback `Map` for DX12). Writes `gpu_exec_time_us` / `gpu_exec_status`. | Gated behind `PresentArbiter::CanProcessPresent` (PR #54). Non-blocking on DX11/DX12 polling, though DX12 submits a small `EndQuery`+`ResolveQueryData` command list on the direct queue. |
| 5. `ProcessPresentBoundary` | `dxgi_hook.cpp:1364-1374`, `hook_runtime.cpp:359-451` | (a) `PresentArbiter::ShouldProcessPresent(api, GetTickCount64(), depth_before)` (2000 ms non-DXGI interop suppression window). (b) Read IPC config snapshot. (c) Under `g_pacer_mutex`: `SyncConfigLocked`, **`FramePacer::Pace(gpu_wait_us, is_fg_interpolated)`**, push `last_frametime_us` to `OverlayState`, refresh stability snapshot every 16th frame, run **`DxgiOverlayCallback`** (ImGui overlay rendering), apply any in-game override config change. (d) Write IPC overlay override (if changed) and write IPC telemetry on frame 1 and every 8th frame. | **Critical boundary:** `last_present_ns_` is stamped at `FramePacer::Pace()` exit (`frame_pacer.cpp:267`), **before** overlay rendering and **before** original `Present()`. |
| 6. Optional D3D11 RRI notification | `dxgi_hook.cpp:1377-1386` | If DX11 and `IsResourceInspectorEnabled()`, invoke `d3d11_rri::OnD3D11Present`. | Zero-cost when disabled; runs after `Pace()` and before original `Present()`. |
| 7. SyncInterval & Present flags | `dxgi_hook.cpp:1389-1406`, `swapchain_policy.cpp:84-119` | Query `GetFullscreenState`, compute `effective_sync_interval` (`0` in windowed VRR+tearing; `target_sync_interval` in Fixed-Hz 1–4; else `raw_sync_interval`), inject or strip `DXGI_PRESENT_ALLOW_TEARING`. | Minor driver/DXGI state query. |
| 8. Original `Present()` / `Present1()` | `dxgi_hook.cpp:1408-1444` | Call real DXGI `Present`/`Present1`. For DX11 flip-upgraded swapchains, save/restore OM render target views and depth-stencil view around the call. | Actual presentation submission to DXGI/DWM. |
| 9. Post-Present timestamp open, diagnostics, scanout, waitable wait | `dxgi_hook.cpp:1446-1506` | On device removed/reset, release timestamp resources and notify RRI. Else if `want_gpu_timestamps && !is_fg_interpolated`, open next frame's timestamp slot (`OpenDx11/12TimestampAfterPresent`). Record `active_sync_interval`, `present_diag_flags`, and `raw_sync_interval`. Sample `GetFrameStatistics` (`SyncQPCTime`, `PresentRefreshCount`, `is_hardware_stats = true`); on failure or zero timestamp, fall back to `QueryNowQpcNs()` (`is_hardware_stats = false`). Finally, if Cadence owns a waitable swapchain handle (`SetMaximumFrameLatency(1)`), call `WaitForSingleObjectEx(owned_waitable, 50, FALSE)` followed by `MarkFrameWorkStart()`. | Post-Present waitable wait blocks up to 50 ms after `Present()`, and `MarkFrameWorkStart()` excludes that wait from next frame's `last_work_time_us` and `budget_overrun_count`. |

### 2.2 Vulkan

Entry point: `HandleVkQueuePresent` (`vulkan_hook.cpp:278-356`), invoked via loader export hook, ICD hook, or `vkGetDeviceProcAddr` dispatch table.

1. Skip guard (`vulkan_hook.cpp:285-290`): bypass if `depth_before > 0`, `pPresentInfo == nullptr`, or internal Vulkan creation is active.
2. Swapchain lookup (`vulkan_hook.cpp:296-340`): for single-swapchain presents on a tracked graphics queue with `VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT`, snapshot swapchain images and build `VulkanOverlayFrameContext`.
3. `ProcessPresentBoundary(GraphicsApi::Vulkan, depth_before, overlay_cb, &cb_args)` (`vulkan_hook.cpp:342-346`):
   - `PresentArbiter` records Vulkan as `last_non_dxgi_api_` (suppressing DXGI interop pacing for 2000 ms).
   - `FramePacer::Pace(0, false)` runs with `gpu_wait_us = 0` and `is_fg_interpolated = false`.
   - `VulkanOverlayCallback` records and submits overlay commands, returning `overlay_signal_semaphore` if rendered.
4. Original `vkQueuePresentKHR` (`vulkan_hook.cpp:348-355`): if an overlay semaphore was signaled, replace `pWaitSemaphores` on a local copy of `VkPresentInfoKHR` with `&cb_args.overlay_signal_semaphore` before calling `orig_fn`.
5. No post-Present wait, scanout sampling, or telemetry calls occur.

### 2.3 OpenGL

Entry point: `HookedWglSwapBuffers` (`opengl_hook.cpp:32-40`).

1. Enter `ScopedPresentScope`.
2. Call `ProcessPresentBoundary(GraphicsApi::OpenGL, scope.DepthBefore(), &OpenGLOverlayCallback, hdc)` (`opengl_hook.cpp:34-38`):
   - `PresentArbiter` records OpenGL as `last_non_dxgi_api_` (suppressing DXGI interop pacing for 2000 ms).
   - `FramePacer::Pace(0, false)` runs with `gpu_wait_us = 0` and `is_fg_interpolated = false`.
   - `OpenGLOverlayCallback` renders overlay onto `hdc`.
3. Return `g_orig_wgl_swap_buffers(hdc)` (`opengl_hook.cpp:39`).
4. No post-Present wait, scanout sampling, or telemetry calls occur.

### 2.4 Per-API Asymmetry Matrix

| Pipeline Capability | DXGI (DX11 / DX12) | Vulkan | OpenGL |
|---|---|---|---|
| `PresentArbiter` interop arbitration | Pre-checked via `CanProcessPresent` before stages 3–4 and committed in `ProcessPresentBoundary` (PR #54) | Checked inside `ProcessPresentBoundary` (sets 2000 ms non-DXGI owner) | Checked inside `ProcessPresentBoundary` (sets 2000 ms non-DXGI owner) |
| Bounded GPU completion wait (`gpu_wait_us`) | Yes (opt-in `FlagGpuFencePacing`, serial/pipelined) | No (always `0`) | No (always `0`) |
| GPU execution timestamps (`gpu_exec_time_us`) | Yes (opt-in `FlagEnableGpuTimestamps`, 3-slot ring) | No | No |
| Frame-Gen skip guard (`ShouldSkipForFrameGen`) | Yes | No (always `is_fg_interpolated = false`) | No (always `is_fg_interpolated = false`) |
| Overlay rendering timing | After `Pace()`, before `Present()` | After `Pace()`, before `vkQueuePresentKHR` (semaphore-chained) | After `Pace()`, before `wglSwapBuffers` |
| Effective SyncInterval / tearing policy | Yes (`swapchain_policy.cpp`) | No | No |
| Post-Present waitable wait + `MarkFrameWorkStart()` | Yes (waitable swapchain mode only) | No | No |
| Scanout sampling (`GetFrameStatistics` / QPC fallback) | Yes | No | No |
| Read-only `present_diag_flags` / `raw_sync_interval` | Yes | No | No |

---

## 3. Timing & Telemetry Metric Definitions

**Key semantic distinction (preserved):** `FramePacer::Pace()` updates `last_present_ns_` (`frame_pacer.cpp:267`) immediately after the pacing wait completes, **before** `ProcessPresentBoundary` runs overlay rendering and **before** the real DXGI/Vulkan/OpenGL present call executes. Therefore, `last_frametime_us`, `frametime_window_ns_`, and `p99_frametime_us` measure **pacing-boundary-to-pacing-boundary** intervals, not completed `Present()` return time, physical scanout delivery time, or controller input-to-photon latency.

| Field (`PacerTelemetry`) | Source & Window | Exact Definition |
|---|---|---|
| `frame_count` | Monotonic counter | Total `Pace()` calls since `Reset()`, including FG-interpolated frames. |
| `last_frametime_us` | Single sample | `(now - last_present_ns_) / 1000` at `Pace()` exit for base frames; `(now - last_any_present_ns_) / 1000` for FG-interpolated frames. |
| `avg_fps_x100` | Rolling 32-frame `frametime_window_ns_` | `round(window_count * 1e9 * 100 / sum(frametime_window_ns_))`. Reflects combined output cadence when `frame_gen_aware_` is enabled. |
| `frametime_jitter_us` | Rolling 32-frame `frametime_window_ns_` | Mean absolute deviation (MAD) around the window mean, rounded to microseconds. |
| `p99_frametime_us` / `one_percent_low_x100` | Rolling 300-frame `p99_window_ns_` | 99th percentile (`ceil(0.99 * count) - 1` via `std::nth_element`) of **base-frame** boundary intervals; 1% low = `round(1e9 * 100 / p99_ns)`. FG-interpolated frames excluded. |
| `last_work_time_us` / `avg_work_time_us` | Rolling 32-frame `work_window_ns_` | Pre-sleep `(entry_now - work_origin_ns) / 1000`, where `work_origin_ns` is `last_work_start_ns_` if `MarkFrameWorkStart()` was called, else `last_present_ns_`. **Includes** pre-Pace `RunBoundedGpuCompletionWait` wall time; excludes post-Present waitable wait when `MarkFrameWorkStart()` is used. |
| `headroom_percent_x10` | Derived from `avg_work_time_us` | `clamp(round((target_ns - avg_work_ns) / target_ns * 1000), 0, 1000)`; `0` when uncapped or over budget. |
| `budget_overrun_count` | Monotonic counter | Base frames where `work_ns > target_interval_ns_ * 1.05` (integer `target + target / 20`). |
| `hitch_count` | Monotonic counter | Capped: base frames with `delta_ns > target * 1.5 && delta_ns >= 25 ms`. Uncapped (`window_count >= 8`): `delta_ns > mean * 2 && delta_ns >= 33.333 ms`. |
| `gpu_wait_time_us` | Rolling 32-frame `gpu_wait_window_us_` | Mean of `gpu_wait_us` passed into base-frame `Pace()` calls (bounded DXGI fence/event-query wait). Decays to 0 after 32 zero-wait frames. |
| `gpu_exec_time_us` / `gpu_exec_status` | Latest non-blocking timestamp poll | GPU execution duration from DX11/DX12 timestamp queries (`SetGpuExecutionSample`). Zeroed unless status is `Available`. Strictly separate from `gpu_wait_time_us`. |
| `avg_scanout_interval_us` / `scanout_jitter_us` | Rolling 32-frame `scanout_window_ns_` | Mean and MAD of consecutive same-source scanout timestamp deltas (`0 < delta <= 500 ms`). Window resets on source change (PR C1 fix). |
| `scanout_judder_count` | Monotonic counter | Fixed-Hz hardware stats (`target_sync_interval` 1–4, `refresh_delta > 0`): `refresh_delta != target_sync_interval`. Otherwise: `abs(delta - target_ns) > target_ns / 5`. Suppressed when FG-aware output FPS `> 1.5x` base target. |
| `active_sync_interval` / `raw_sync_interval` | Latest DXGI present | Effective vs. game-requested `SyncInterval`. |
| `present_diag_flags` | Latest DXGI present + scanout state | Bitmask of swapchain interception, tearing, exclusive fullscreen, waitable active, flip upgrade, and `PresentDiagScanoutHardwareStats` (reflects latest `RecordScanoutSample` source). |

### 3.1 UI & Diagnostic Report Label Audit

Inspected `src/Cadence/Services/StabilityDiagnosticReportBuilder.cs` (lines 107–108, 182–186, 353–357, 497–498, 551–611) and `src/Cadence/UI/MainWindow.TelemetryAndDiagnostics.cs` (lines 107–108):

- `Render Work`, `Frame Consistency`, `GPU Execution` (sub-label `"Timestamp query"`), `GPU Wait` (sub-label `"Fence/query wait"`), and `Scanout Timing` (explicitly printing `source`) are clearly separated and do **not** conflate pacer frametime with display delivery time or GPU wait with GPU execution.
- `MainWindow.TelemetryAndDiagnostics.cs:107-108` displays `Live FPS` alongside `1% Low` / `Work` (or `LastFrameTimeMs`), which accurately reflects the pacing-boundary rate without claiming display-delivery latency.
- No label changes are needed in PR C1.

---

## 4. Audit Findings (Ranked by Severity)

### 4.1 Medium — Mixed-source scanout rolling window pollution *(Fixed in PR C1)*

- **Location:** `native/Cadence.Hook/src/frame_pacer.cpp:278-287`
- **Issue:** Prior to PR C1, when `RecordScanoutSample` transitioned between hardware `GetFrameStatistics` (`is_hardware_stats = true`) and QPC fallback (`is_hardware_stats = false`), it re-anchored `last_scanout_qpc_ns_` and `last_present_refresh_count_` but left `scanout_window_ns_`, `scanout_index_`, and `scanout_count_` intact. `Telemetry()` then averaged intervals from both domains together while setting `PresentDiagScanoutHardwareStats` solely from the latest source.
- **Fix applied:** Clear `scanout_window_ns_`, `scanout_index_`, and `scanout_count_` on initial anchor or source switch. `scanout_judder_count_` remains a monotonic session counter.
- **Verification:** Covered deterministically by `TestTelemetrySemanticsAndScanoutSourceSwitch` in `native/tests/frame_pacer_audit_tests.cpp`.

### 4.2 Low — DXGI GPU-fence wait and timestamp poll run before `PresentArbiter` *(Fixed in PR #54)*

- **Location:** `native/Cadence.Hook/src/dxgi_hook.cpp`, `native/Cadence.Hook/src/hook_runtime.cpp`, `native/Cadence.Hook/src/present_arbiter.cpp`
- **Finding:** Previously, `RunBoundedGpuCompletionWait` and `CloseAndPollDx11/12TimestampBeforePresent` executed before `ProcessPresentBoundary` checked `PresentArbiter::ShouldProcessPresent`. In DXGI interop sessions where Vulkan or OpenGL owns pacing, a secondary DXGI swapchain could still trigger a bounded GPU wait or timestamp readback/submit if those opt-in flags were enabled.
- **Fix applied:** Added read-only `PresentArbiter::CanProcessPresent` (and `hook_runtime::CanProcessPresent`) and gated DXGI swapchain GPU-sync setup (`want_gpu_fence`), `ShouldSkipPresentForFrameGen`, `RunBoundedGpuCompletionWait`, timestamp close/poll, and `ProcessPresentBoundary` behind `dxgi_can_process`. Also gated post-Present `OpenDx11/12TimestampAfterPresent`, `SetActiveSyncInterval`, `SetPresentDiagnostics`, `RecordScanoutSample`, and `DeviceRemoved` sample recording behind `dxgi_processed` (returned by `ProcessPresentBoundary`). Original `Present()`, DX11 flip-upgrade OM RTV save/restore, SyncInterval/tearing policy, and post-Present waitable object wait remain unchanged.
- **Verification:** Read-only `CanProcessPresent` semantics and concurrency safety covered deterministically by `TestCanProcessPresentIsReadOnlyAndMatchesOwnership` and `TestConcurrentSafety` in `native/tests/present_arbiter_tests.cpp`.

### 4.3 Low — Overlay rendering runs between `FramePacer::Pace()` and original `Present()`

- **Location:** `native/Cadence.Hook/src/hook_runtime.cpp:396-412`, `dxgi_hook.cpp:1367-1444`, `vulkan_hook.cpp:342-355`, `opengl_hook.cpp:34-39`
- **Finding:** When the overlay is enabled, `overlay_cb` executes after `Pace()` releases from the deadline wait and before the real `Present()` / `vkQueuePresentKHR` / `wglSwapBuffers` call. Any CPU/GPU overhead from ImGui rendering adds direct post-pace delay before presentation submission and is invisible to `last_frametime_us` of the current frame (appearing only in the next frame's pre-sleep work time).
- **Action in PR C1:** Documented for measurement during hardware validation.

### 4.4 Informational — Sub-interval overruns and exact 2x hitch boundary behavior

- **Location:** `native/Cadence.Hook/src/frame_pacer.cpp:205-225`
- **Finding:**
  - Overruns where `next_deadline_ns_ < now <= next_deadline_ns_ + target_interval_ns_` do not re-anchor `next_deadline_ns_`. On the following fast frame, the pacer sleeps only to the original phase grid (`old_deadline + target_interval_ns_`), producing a shorter follow-up interval to recover average cadence.
  - Because the re-anchor condition is strict (`now > next_deadline_ns_ + target_interval_ns_`), an overrun landing **exactly** at `next_deadline_ns_ + target_interval_ns_` skips re-anchoring and permits one unthrottled follow-up frame before re-establishing normal pacing.
  - Large hitches (`now > next_deadline_ns_ + target_interval_ns_`) re-anchor cleanly to `now` and pace the next frame at a full target interval with zero catch-up burst.
- **Action in PR C1:** Pinned in `TestSmallOverrunVsLargeHitchRecovery`; no behavior change.

### 4.5 Informational — Fixed `1.5 ms` spin margin, `BusyWait` cost, and queue-depth interactions

- **Location:** `native/Cadence.Hook/src/frame_pacer.cpp:35, 210-223`, `dxgi_hook.cpp:849, 1057, 1501-1504`
- **Findings:**
  - `kSpinMarginNs = 1'500'000LL` is fixed across all target intervals (1.5 ms is 4.5% of 30 FPS vs. 9.0% of 60 FPS). On Windows, `DefaultSleepNs` uses a thread-local `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` timer with fallback to standard waitable timer / `sleep_for`. Actual wake overshoot depends on OS timer resolution and CPU power states and cannot be evaluated via fake-clock tests alone.
  - `BusyWait` eliminates `sleep_fn` entirely and loops with `_mm_pause()`, maximizing wake responsiveness at the expense of continuous single-core CPU load, power draw, and thermal headroom.
  - Post-Present waitable object waits (`SetMaximumFrameLatency(1)` + `WaitForSingleObjectEx(owned_waitable, 50, FALSE)`) constrain DXGI flip-queue depth and move fresh input sampling right before the next frame renders; adaptive GPU-fence hysteresis (serial → 1-frame pipelined after 8 consecutive frames `> 105%` budget; recover after 16 frames `< 90%`) trades up to one frame of pipeline overlap to avoid sustained stutter when GPU+CPU work exceeds budget.
- **Action in PR C1:** Preserved unchanged; pending physical 120 Hz AMD/VRR validation.

---

## 5. Deterministic Fake-Clock Tests Added

Added `native/tests/frame_pacer_audit_tests.cpp` (registered as CTest target `frame_pacer_audit_tests` in `CMakeLists.txt`). All tests use injected fake `ClockFn`/`SleepFn` with zero wall-clock or scheduler dependence:

1. `TestLongRunDeadlineStabilityAndZeroDrift`: 5,000 simulated frames each at 30, 40, 45, 60, 59.94 NTSC, 39.96 NTSC, and 72 FPS; verifies exact cumulative integer deadline progression, rounding drift `<= 2500 ns` (`<= 0.5 ns/frame`) vs. exact rational math, `avg_fps_x100` within `±0.01 FPS`, and zero hitches/overruns.
2. `TestHybridWaitSleepAccuracy`: covers sleep undersleep (early wake absorbed by spin), on-time return (1.5 ms spin margin), oversleep `< 1` interval (0 spin iterations, oversleep recorded, next deadline stays on original grid), and remaining `<= 1.5 ms` (`sleep_fn` skipped).
3. `TestBusyWaitBoundedness`: 100 frames in `BusyWait` with fixed 250 µs spin step; confirms zero `sleep_fn` calls, bounded poll counts `<= ceil(remaining / step) + 1`, and accurate `avg_fps_x100`.
4. `TestSmallOverrunVsLargeHitchRecovery`: pins sub-interval catch-up, strict `>` behavior at the exact `2x` boundary, and clean re-anchoring without catch-up burst on `> 2x` hitches.
5. `TestActiveSessionTransitionsAndReconfigure`: covers `60 → 40 → 45 → uncapped → 60` mid-session transitions, no-op `Configure()` preserving `next_deadline_ns_`, and `HybridWait → BusyWait → HybridWait` mode switches.
6. `TestResetAndFirstFrameSemantics`: pins clean first-frame anchor and populated second-frame telemetry immediately after `Reset()`.
7. `TestTelemetrySemanticsAndScanoutSourceSwitch`: verifies pre-Pace GPU wait inclusion, `MarkFrameWorkStart()` exclusion, boundary-to-boundary `last_frametime_us`, strict separation of `gpu_wait_time_us` vs. `gpu_exec_time_us`, and clean scanout rolling-window resets on both `hardware → fallback` and `fallback → hardware` transitions.
8. `TestFrameGenIsolation`: pins `ShouldSkipForFrameGen()` 35% threshold and verifies interleaved interpolated frames never sleep or pollute `avg_work_time_us`, `gpu_wait_time_us`, `p99_frametime_us`, `one_percent_low_x100`, `budget_overrun_count`, or `hitch_count` while `avg_fps_x100` reflects the combined output cadence.

---

## 6. Recommendation for Next Step (PR C2)

Run the controlled physical 120 Hz AMD/VRR validation matrix from the Phase C handoff (§5) on this PR C1 baseline first—keeping scene, settings, display mode, controller, and Anti-Lag state recorded and changing only one variable per run.

- The narrow engineering follow-up identified by finding §4.2 (**gating DXGI pre-Present GPU-fence waits, timestamp close/poll, post-Present timestamp open, and DXGI telemetry writes behind `PresentArbiter` ownership**) is now merged on `main` (PR #54); runtime interop validation on physical Windows hardware remains pending.
- Do not tune `kSpinMarginNs`, GPU-fence hysteresis, SyncInterval policy, or waitable-object behavior until controlled hardware measurements prove a specific defect.
