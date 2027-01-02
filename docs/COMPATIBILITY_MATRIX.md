# Cadence Hardware Compatibility Matrix

This document is the repeatable **manual validation protocol and results template** for testing **Cadence** on physical Windows x64 hardware.

For step-by-step Phase B build, RenderDoc, GPU timestamp, and WPF UI verification commands, see [HARDWARE_VALIDATION_GUIDE.md](HARDWARE_VALIDATION_GUIDE.md).

> **Testing Rule:** Automated unit tests in CI mock hardware and process boundaries (`IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, `IConfigStore`). Never rely solely on green CI builds as proof of smooth frame pacing or driver recovery on a real GPU/monitor combination — record physical observations below before major native changes.

---

## Test Environment Template

Copy this block for each test rig:

| Field | Value |
| :--- | :--- |
| **Date** | `YYYY-MM-DD` |
| **Cadence Build / Commit** | `0.0.0-dev` / `<short-sha>` *(required — commit SHA is the authoritative build identity)* |
| **Windows Version / Build** | e.g., Windows 11 24H2 (`26100.xxxx`) |
| **CPU** | e.g., Ryzen 7 7800X3D / Core i7-13700K |
| **GPU & Driver Version** | e.g., Exact AMD Radeon / NVIDIA GeForce / Intel model + exact driver version |
| **Relevant Driver Options** | e.g., AMD Anti-Lag (On/Off), FreeSync / G-Sync, external frame limiters |
| **Monitor Model & Connection** | e.g., Exact monitor/TV model, HDMI 2.1 / DP 1.4 |
| **Reported VRR Range & Selected Refresh Rate** | e.g., 48–120 Hz VRR reported; 120 Hz selected |
| **Game & Build** | e.g., Game title, store/launcher, patch/build version |
| **Graphics API** | e.g., DX11 / DX12 / Vulkan / OpenGL |
| **FPS Target & Sync Strategy** | e.g., 40 FPS / VRR or Fixed-Hz |
| **Overlay State** | e.g., Hidden / Compact Bar / Frame-Time Graph |
| **Audio Output(s)** | e.g., Desk Headset + TV HDMI eARC |
| **Controller** | e.g., 8BitDo Ultimate Wireless 2.4 GHz / Xbox Wireless / DualSense |

---

## Automated CI vs. Physical Hardware Validation Status

| Area | Automated CI Coverage | Physical Hardware Status | Notes |
| :--- | :--- | :--- | :--- |
| **Native C++20 Core (`frame_pacer`, `frame_pacer_audit_tests`, `swapchain_policy`, `present_arbiter`, `dx12_queue_registry`, `ipc_client`, `hook_init_policy`, `rri_graph_tests`, `gpu_timestamp_tests`)** | 9 deterministic CTest targets (Windows MSVC + Linux GCC) | N/A (logic unit tests) | Does not replace live DXGI/Vulkan/OpenGL driver validation |
| **.NET 10 Control Center, Stability Guard 2.0, Portability & Legacy Restore** | Mocked xUnit suite (`Cadence.Tests` + `Cadence.LegacyUpscalerRestore.Tests`) | N/A (mocked hardware) | Privacy, freshness, confidence/evidence, rollback & schema validation covered |
| **AMD Radeon (ADLX / FreeSync VRR)** | Mocked `IVrrProvider` + `VrrController` tests | **Not Yet Validated** | Record GPU, Adrenalin driver, display & VRR range below |
| **NVIDIA GeForce (NVAPI / G-Sync VRR)** | Mocked `IVrrProvider` + `VrrController` tests | **Not Yet Validated** | Record GPU, Game Ready driver, display & VRR range below |
| **Intel Graphics (Fixed-Hz Fallback)** | Safe no-op fallback verified | **Not Yet Validated** | Intel IGCL hardware VRR is **not implemented** |
| **DirectX 11 (Hook, Resize, Flip Model)** | `swapchain_policy_tests` | **Not Yet Validated** | Test borderless, exclusive fullscreen, Alt-Tab & resize |
| **DirectX 12 (Hook & Queue Registry)** | `dx12_queue_registry_tests` | **Not Yet Validated** | Verify multi-queue games & no device-removed errors |
| **Vulkan (`vkQueuePresentKHR`)** | `present_arbiter_tests` | **Not Yet Validated** | Verify DXGI-interop suppression & Alt-Tab recovery |
| **OpenGL (`wglSwapBuffers`)** | `present_arbiter_tests` | **Not Yet Validated** | Verify pacing stability & overlay coexistence |
| **DirectX 11 Read-Only RRI (`d3d11_rri_hook` + `RriSandboxD3D11`)** | `rri_graph_tests` + MSVC DLL build | **Not Yet Validated** | RenderDoc capture & `< 0.15 ms` CPU / `0.00 ms` GPU budget pending Windows hardware run |
| **DirectX 11 & DirectX 12 GPU Execution Timestamps (`FlagEnableGpuTimestamps`)** | `gpu_timestamp_tests` + `NativeIpcProtocolTests` + MSVC DLL build | **Not Yet Validated** | Non-blocking 3-slot D3D11 & D3D12 timestamp rings; hardware overhead & accuracy validation pending; Vulkan/OpenGL report `Unsupported` |
| **Game Integration Registry, Recovery Persistence, Adaptive Resolution Governor & Console Motion Profiles (M3–M5, Complete in CI)** | `GameIntegrationTests` + `AdaptiveResolutionGovernorTests` + `ConsoleMotionProfileTests` | **Not Yet Validated** | Includes `ISettingsRecoveryStore` / `JsonSettingsRecoveryStore` & `VerifyAsync` rollback; ships with `NoOpGameIntegrationAdapter` only — live UE DRS title & Windows desktop UI validation pending |

---

## Validation Checklist

### 1. GPU Vendors & Hardware VRR
- [ ] **AMD (FreeSync / ADLX):** Detects VRR state accurately; toggles On/Off per profile; restores original state on exit.
- [ ] **NVIDIA (G-Sync / NVAPI):** Detects VRR state accurately; toggles On/Off per profile; restores original state on exit.
- [ ] **Intel:** Confirm Compatibility Check clearly reports VRR control as unavailable (IGCL VRR is not yet implemented) and falls back safely to Fixed-Hz pacing without errors.

### 2. Graphics APIs
- [ ] **DirectX 11:** Swapchain hook attaches, paces smoothly, resizes cleanly, and renders overlay (including optional **DX11 Flip Model** upgrade when launched from Cadence).
- [ ] **DirectX 12:** Swapchain + command queue hook attaches, paces smoothly, and renders overlay without device-removed errors.
- [ ] **Vulkan:** `vkQueuePresentKHR` hook attaches, paces smoothly, handles resize/Alt-Tab, and renders overlay.
- [ ] **OpenGL:** `wglSwapBuffers` hook attaches, paces smoothly, and renders overlay without DXGI-interop double-pacing.

### 3. Frame Pacing & Refresh Rates
Test representative combinations supported by your display:

| Refresh Rate | Targets to Test | Fixed-Hz (`SyncInterval`) | VRR (LFC Ceiling + VRR-Safe Cap) |
| :--- | :--- | :--- | :--- |
| **60 Hz** | 30, 60 FPS | Even 2:1 / 1:1 cadence | Inside VRR range, no tearing spikes |
| **120 Hz** | 30, 40, 45*, 60 FPS | Even 4:1 / 3:1 / 2:1 (*Custom VRR) | 120 Hz ceiling for sub-48 FPS |
| **144 Hz** | 30, 40, 45, 60, Custom | Best integer divisor / fallback | LFC behavior & frametime graph |
| **165 Hz** | 30, 40, 45, 60, Custom | Best integer divisor / fallback | Smoothness & jitter < 1 ms |
| **240 Hz** | 30, 40, 60, Custom | Even 8:1 / 6:1 / 4:1 cadence | Headroom & low-latency feel |

### 4. Display Modes, Overlay & Coexistence
- [ ] **Borderless Fullscreen:** Overlay renders cleanly; smooth pacing; clean Alt-Tab return.
- [ ] **Exclusive Fullscreen:** Clean resize/mode transitions; no flicker loop on focus loss/regain.
- [ ] **`Alt + C` Quick Menu:** Opens and closes reliably without colliding with **OptiScaler's `Insert` menu**.
- [ ] **`Alt + O` HUD Toggle:** Toggles Compact Bar / Frame-Time Graph / Hidden without interrupting input.
- [ ] **Controller Chords:** All 5 chord presets work as configured; Xbox and PlayStation (DualSense) glyphs update live.
- [ ] **Auto-Apply on Launch:** Game launched outside Cadence (Steam/Epic/GOG/Xbox/Playnite) auto-attaches reliably, including games with splash/stub handoffs or OptiScaler `dxgi.dll`.

### 5. Couch PC & Crash-Safe Recovery
- [ ] **Target Display + Primary Switch:** Switches to target TV/monitor on launch and restores original primary display on exit.
- [ ] **HDR Auto-Toggle:** `Force On` / `Force Off` applies on HDR display; safely skipped (with Compatibility Check warning) on SDR display.
- [ ] **Audio Endpoint Switch:** Default Windows output switches on launch and restores original endpoint on exit.
- [ ] **Launch Failure / Cancel / Attach Failure:** Staged display, HDR, audio, and VRR roll back in reverse order (even when *Restore refresh rate on exit* is disabled).
- [ ] **Game Crash / App Crash:** Re-opening Cadence restores all state from `%AppData%\ConsoleModePro\recovery.json`.
- [ ] **Sleep / Resume:** Display refresh rate and session recover cleanly without false reboot skips.
- [ ] **Unexpected Reboot:** Persistent **Audio**, **HDR**, and **VRR** restore; transient refresh-rate and primary-display switches are skipped safely.
- [ ] **Display Disconnect:** Disconnected target display triggers Compatibility Check warning and safe fallback to primary display.

### 6. Third-Party Upscaler Coexistence, Manual Frame Gen & Legacy Migration
- [ ] **DX11 without third-party proxy:** Hook attaches, paces smoothly, resizes cleanly, and renders overlay.
- [ ] **DX11 with user-installed `dxgi.dll` proxy:** Hook coexists cleanly with user-managed proxy DLL (including late-attach via **Apply Now**).
- [ ] **User-managed DLSS / FSR / OptiScaler game:** Cadence leaves all game-folder upscaler DLLs untouched during startup, launch, and session activation.
- [ ] **Manual Frame Gen Coordination (Enabled):** With supported Frame Generation active in-game or via third-party tool, enabling **Frame Gen Coordination** sets `FlagFrameGenAware` and avoids double-pacing interpolated `Present()` calls.
- [ ] **Manual Frame Gen Coordination (Disabled):** Leaving **Frame Gen Coordination** unchecked keeps `FlagFrameGenAware` clear even if third-party upscaler/FG DLLs exist in the game folder.
- [ ] **Upgrade from v1.7.0 `config.json`:** Loading a legacy config with old upscaler properties creates `%AppData%\ConsoleModePro\config.legacy-upscaler-backup.json` once, preserves all non-upscaler settings and `EnableFrameGenCoordination`, and leaves `%AppData%\ConsoleModePro\Upscalers` untouched.
- [ ] **Standalone Legacy Restore Utility:** Running `tools/Cadence.LegacyUpscalerRestore --dry-run` and `--apply` on a test game folder containing a valid `.consolemode-upscaler-manifest.json` and `.cmpro.orig` backup verifies hashes, restores originals cleanly, and leaves modified files/backups intact on partial failure.

### 7. Phase B Subsystems ([HARDWARE_VALIDATION_GUIDE.md](HARDWARE_VALIDATION_GUIDE.md))
- [ ] **Validation 1 — D3D11 Read-Only RRI (`RriSandboxD3D11.exe`):** Exported JSON matches RenderDoc capture, `SwapChainResize` epoch increments cleanly on window resize, overhead stays `< 0.15 ms` CPU / `0.00 ms` GPU, and `ID3D11Debug::ReportLiveDeviceObjects` (`--debug`) reports zero leaked COM refs from Cadence.
- [ ] **Validation 2 — D3D11 & D3D12 GPU Execution Timestamps:** `GPU Exec` reports `Available` with realistic ms distinct from `GpuWaitTimeMs` on D3D11/D3D12, zero D3D12 debug-layer errors, clean drain on resize/Alt-Tab/device-removed, and `GPU Exec: Unsupported` (never `0 ms`) on Vulkan/OpenGL.
- [ ] **Validation 3 — M5 Simple & Advanced WPF UI:** Adaptive Quality toggle auto-disabled without a verified adapter, read-only adapter/coexistence notes truthful (no synthetic post-Present blur, manual FG/external upscaler notes), and legacy config / portability import sanitization verified.

---

## Results Log

| Date | Rig | Game | API | Profile (FPS / Sync) | Result (`PASS`/`WARN`/`FAIL`) | Notes / Report Link |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `YYYY-MM-DD` | *Example* | *Game Name* | DX12 | 40 FPS / VRR + HDR | `PASS` | Flat 25.0 ms graph; clean exit restore |

### Result Entry Template

Copy this block alongside a Results Log row for each hardware run:

```markdown
- **Build / Commit:** `0.0.0-dev` / `<short-sha>`
- **`Ctrl + Shift + F9` Report:** `<filename>` (include reported `Present SyncInterval`, `ALLOW_TEARING`, scanout timing source, and live monitor Hz cross-check)
- **Observed Smoothness / Tearing:** `<judder, micro-stutter, tearing, or LFC observations>`
- **Controller Responsiveness:** `<latency/feel observations, compared against baseline>`
- **Issues / Reproduction Notes:** `<steps, anomalies, or none>`
```
