# Cadence Windows Hardware Validation Guide

This runbook provides repeatable, copy-pasteable steps to validate Cadence's Phase B subsystems on physical Windows x64 hardware and record results in [COMPATIBILITY_MATRIX.md](COMPATIBILITY_MATRIX.md).

> **Safety Rule:** Only run these steps against self-authored test apps (`RriSandboxD3D11.exe`, `SandboxD3D12.exe`, `SandboxOpenGL.exe`, `SandboxVulkan.exe`) or games you intend to test. Never inject into protected system executables or modify live monitor refresh rates outside an explicit test session.

---

## Quick Automated Multi-API Validation (`Cadence-Validation-Kit-win-x64`)

Every green `windows-build-and-test` GitHub Actions run uploads a ready-to-run **`Cadence-Validation-Kit-win-x64`** artifact containing `Cadence.exe`, both native DLLs, all four self-authored API sandboxes (DX11, DX12, OpenGL, Vulkan), and `Run-HardwareValidation.ps1` (no Visual Studio or .NET SDK required on your test PC).

1. **Download & extract** the `Cadence-Validation-Kit-win-x64` artifact zip from a green GitHub Actions run.
2. **Run one command** in PowerShell inside the extracted folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Run-HardwareValidation.ps1
   ```
   Optional flags: `-Frames 240`, `-SkipUiScreenshots`, `-SkipSandboxes`, `-EnableDebugLayer`, `-Apis DX11,DX12,OpenGL,Vulkan`, `-Targets 60,40,30`.
3. **Collect results:** The script captures Control Center screenshots (`880×640`, `980×780`, `1280×860`), runs each sandbox with `Cadence.Hook.x64.dll` attached across target FPS values (plus DX11 RRI export and OpenGL/Vulkan `Unsupported` GPU timestamp honesty checks), writes `VALIDATION_REPORT.md` + `summary.json`, and creates `validation-results-<timestamp>.zip` for review and logging into [COMPATIBILITY_MATRIX.md](COMPATIBILITY_MATRIX.md).

*(Note: `Run-HardwareValidation.ps1` never changes your monitor refresh rate and skips UI screenshot capture if `Cadence.exe` is already running.)*

---

## 1. Prerequisites & Build Commands

### Requirements
- Windows 10/11 x64 with a D3D11/D3D12-capable GPU
- Visual Studio 2022 Build Tools (C++20 / Windows SDK) and CMake 3.24+
- .NET 10 SDK (`net10.0-windows`)
- [RenderDoc](https://renderdoc.org/) (for D3D11 RRI offline capture comparison)
- Optional: D3D11/D3D12 Debug Layer (Graphics Tools optional feature) for ref-count and barrier verification

### Configure, Build & Run Automated Tests

```powershell
# Native hook DLLs, 9 CTest targets, and optional D3D11 RRI sandbox
cmake -S . -B build-win -G "Visual Studio 17 2022" -A x64 -DCADENCE_BUILD_RRI_SANDBOX=ON
cmake --build build-win --config Release
ctest --test-dir build-win -C Release --output-on-failure

# Managed .NET 10 solution & mocked xUnit suite
dotnet test Cadence.sln -c Release

# Launch the WPF control center
dotnet run --project src/Cadence/Cadence.csproj -c Release
```

---

## 2. Validation 1 — D3D11 Read-Only RRI (`d3d11_rri_hook` + `RriSandboxD3D11`)

Validates the opt-in D3D11 Render Resource Inspector enabled by `FlagEnableResourceInspector` (`1u << 9`).

1. **Baseline (Inspector OFF):**
   - In Cadence under **Advanced Settings → Display & Sync**, ensure **Read-Only Render Resource Inspector (opt-in — D3D11 diagnostics)** is unchecked (default).
   - Run `build-win\Release\RriSandboxD3D11.exe --frames 400 --debug` and attach Cadence.
   - Record the printed `median_frame_ms` CPU/present interval and GPU frame time (over 300+ frames).
2. **Inspector ON:**
   - Enable **Read-Only Render Resource Inspector (opt-in — D3D11 diagnostics)** (`FlagEnableResourceInspector = 1u << 9`).
   - Run `build-win\Release\RriSandboxD3D11.exe --frames 400 --debug --export-rri rri-inventory.json` and attach Cadence (or press **`F9`** while running to export on demand via the DLL's `cadence_hook_export_rri_inventory_json` export).
   - Confirm exported JSON inventory (`rri-inventory.json`) captures:
     - Scene color render target
     - Depth buffer (paired strictly within the active device context)
     - Deferred velocity-like target (distinct context; **not** falsely paired with main depth)
     - Temporal history texture
3. **RenderDoc Comparison:**
   - Capture one frame of `RriSandboxD3D11.exe` in RenderDoc.
   - Verify resource formats, dimensions, and pass pairings match the exported JSON inventory with no fabricated roles or missing resize epochs.
4. **Overhead, Resize & Lifetime Checks:**
   - Confirm delta overhead stays within target budgets: **`< 0.15 ms` CPU** and **`0.00 ms` GPU**.
   - Resize the sandbox window several times (`WM_SIZE` triggers `ResizeBuffers` and resource recreation) and confirm the `SwapChainResize` epoch increments cleanly without stale handles or crashes.
   - Exit cleanly with `--debug` enabled and confirm `ID3D11Debug::ReportLiveDeviceObjects` reports **zero** leaked strong COM references from Cadence.

---

## 3. Validation 2 — D3D11 & D3D12 GPU Execution Timestamps (`FlagEnableGpuTimestamps`)

Validates the opt-in non-blocking 3-slot timestamp query rings enabled by `FlagEnableGpuTimestamps` (`1u << 10`).

1. **DirectX 11:**
   - Enable **GPU Execution Timestamps (opt-in — D3D11/D3D12 timing)** under **Advanced Settings → Display & Sync** on the profile.
   - Attach to `RriSandboxD3D11.exe` (or a controlled D3D11 title).
   - Confirm engine status shows `GPU Timestamps` and Stability Guard metrics display `GPU Exec: <value> ms` (`GpuExecutionStatus == Available`, with occasional `Disjoint` ignored cleanly and never emitted as `0 ms`).
   - Verify `GpuExecutionTimeMs` tracks actual GPU load and remains strictly distinct from `GpuWaitTimeMs`.
2. **DirectX 12:**
   - Enable **GPU Execution Timestamps (opt-in — D3D11/D3D12 timing)** and attach to a controlled D3D12 app (with a registered direct command queue).
   - Verify `GPU Exec` reports `Available` with realistic values and **zero** D3D12 debug-layer errors (allocator resets, resource states, or missing command list closes).
3. **State Transitions & Recovery:**
   - Trigger `ResizeBuffers`, Alt-Tab focus loss/regain, and (if testing fault paths) simulated device removal/reset (`DXGI_ERROR_DEVICE_REMOVED` / `DXGI_ERROR_DEVICE_RESET`).
   - Confirm timestamp resources drain and release cleanly with no hangs, crashes, or stale reads (`DeviceRemoved` status reported cleanly).
4. **Vulkan & OpenGL Honesty Check:**
   - Enable **GPU Execution Timestamps** and attach to a Vulkan and/or OpenGL app.
   - Confirm Stability Guard reports `GPU Exec: Unsupported` and never fabricates `0 ms`.

---

## 4. Validation 3 — M5 Simple & Advanced WPF UI Verification

Validates the capability-driven Console Motion Profiles & Adaptive Quality UI on Windows desktop.

1. **Simple Mode (Hero Card):**
   - Select any game profile without a verified integration adapter.
   - Confirm the **Adaptive Quality (opt-in — requires verified game adapter)** toggle is **auto-disabled**.
   - Confirm the status strip shows the **Unsupported** badge and plain-language message (`Unsupported for this game`, or `GPU-bound — no compatible quality adapter` when a live GPU-bound diagnosis is active).
2. **Advanced Mode (`AdvancedExpander`):**
   - Expand **Advanced** and verify **Console Motion Profile & Adaptive Quality** displays:
     - `ConsoleMotionPresetCombo` (`Performance`, `Balanced`, `Cinematic`, `Adaptive`)
     - `MotionBlurPreferenceCombo` (disabled when `NativeMotionBlur` is unsupported)
     - Render scale min/max inputs (disabled when live `DynamicInternalResolution` is unsupported)
   - Confirm the read-only adapter/preview box clearly displays:
     - `No-Op Adapter` (`noop v1.0.0`, match `None`)
     - Skipped unsupported items (including the explicit statement that Cadence does **not** apply synthetic post-Present motion blur)
     - Truthful coexistence notes for manual `EnableFrameGenCoordination` (pacing-only; does not infer FG from DLL filenames) and externally managed upscalers (`DLSS`, `FSR`, `XeSS`, `OptiScaler`).
3. **Legacy Config & Portability Check:**
   - Load a `config.json` missing the new M5 fields and confirm all defaults are safe (`EnableAdaptiveQuality = false`, `Balanced`, `GameDefault`, `67%–100%`).
   - Export/import a profile JSON containing `"EnableAdaptiveQuality": true` and out-of-range scale bounds; confirm import forces `EnableAdaptiveQuality = false` and clamps bounds into `[50, 100]`.

---

## 5. Recording Results

1. Append one row per test run to the **Results Log** table in [COMPATIBILITY_MATRIX.md](COMPATIBILITY_MATRIX.md) with:
   - `Date` (`YYYY-MM-DD`)
   - `Rig` (CPU, GPU, driver, Windows build, display)
   - `Game` (e.g., `RriSandboxD3D11.exe` or title/build)
   - `API` (`DX11`, `DX12`, `Vulkan`, `OpenGL`)
   - `Profile (FPS / Sync)`
   - `Result` (`PASS`, `WARN`, or `FAIL`)
   - `Notes / Report Link` (measured CPU/GPU overhead, RenderDoc match result, or exported Stability Guard report summary)
2. Only flip a subsystem row in **Automated CI vs. Physical Hardware Validation Status** from **Not Yet Validated** to **Validated** after recording passing hardware evidence.
