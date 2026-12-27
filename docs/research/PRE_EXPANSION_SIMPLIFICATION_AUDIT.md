# Cadence — Pre-Expansion Core Simplification Audit & Baseline (PR 0)

**Base branch / commit:** `main` @ `f57173724d9043e1f7539dd7320cf43756adb28a` (`v1.7.0` tag; annotated tag object `58a241150c6b68f1e7c9b16f045ad76b389cae75`)  
**Working branch:** `chore/core-simplification-pr0-pr1`  
**Date:** 2026-12-27  
**Scope:** PR 0 baseline test snapshot, exhaustive repository-wide upscaler dependency audit, and PR 1 → PR 4 cleanup plan. No runtime behavior changes in PR 0.  
**Legacy restoration choice:** Standalone optional CLI utility (`tools/Cadence.LegacyUpscalerRestore`, excluded from main Cadence app and release bundle).

> **Sequencing rule:** Stability Guard 2.0, Render Resource Inspector (RRI), and Adaptive Quality work remain paused until Phase A (PR 0 → PR 4) acceptance criteria are met.

---

## 1. Baseline Test Snapshot

| Suite / Environment | Status | Evidence / Notes |
| :--- | :--- | :--- |
| **Linux Native C++20 CTest (`ubuntu 24.04`, GCC 13.3.0, CMake 3.28.3)** | **PASS (6/6)** | Ran `cmake -B build-native -DCMAKE_BUILD_TYPE=Release && cmake --build build-native && ctest --test-dir build-native --output-on-failure`: `frame_pacer_tests` (0.01s), `swapchain_policy_tests` (0.00s), `present_arbiter_tests` (0.01s), `dx12_queue_registry_tests` (0.01s), `ipc_client_tests` (0.01s), `hook_init_policy_tests` (0.00s). Total: `0.05 sec`. |
| **Windows Native C++20 Hook & Driver DLLs (`MSVC x64`)** | **Requires Windows CI / host** | Not buildable on Linux host. Runs on `windows-latest` via `.github/workflows/ci.yml`. |
| **`.NET 10` WPF App & Test Suite (`Cadence.sln`, `net10.0-windows`)** | **Requires Windows CI / host** | SDK `10.0.115` is installed on Linux, but `src/Cadence/Cadence.csproj` targets `net10.0-windows` with WPF (`<UseWPF>true</UseWPF>`). Project files were not modified to force Linux compilation. `dotnet build src/Cadence.Tests/Cadence.Tests.csproj -c Release --no-restore` fails on missing `obj/project.assets.json` (and WPF requires Windows targeting/runtime). |
| **Physical Hardware Matrix (AMD / NVIDIA / Intel / DX11 / DX12 / Vulkan / OpenGL)** | **Not Yet Validated** | As recorded in `docs/COMPATIBILITY_MATRIX.md`, green CI does not substitute for physical hardware smoke tests. |

---

## 2. Exhaustive Upscaler Dependency Map

Repository-wide `rg` scan executed across `src/`, `native/`, `docs/`, `README.md`, `spec.md`, `TROUBLESHOOTING.md`, `NOTICE.md`, `CHANGELOG.md`, `publish-release.ps1`, and `.github/` for:
`upscaler|optiscaler|fsr4|fsr 4|dlss|xess|cmpro\.orig|HasManagedFrameGenDll|EnableOptiScaler|EnableDlssSwap|Fsr4OverrideVariant|CustomFsr4DllPath|ShowAmdUpscalerTools|OptiScalerLibraryDirectory|Fsr4OverrideLibraryDirectory|DlssLibraryDirectory|PreferredFsr4GpuTier|IUpscalerManager|IUpscalerDownloader|consolemode-upscaler-manifest`.

*(No matches in `publish-release.ps1` or `.github/`.)*

### 2.1 Delete in PR 3 (Upscaler-only files)

| Path | Ref Count | Notes |
| :--- | :---: | :--- |
| `src/Cadence/Models/UpscalerModels.cs` | 35 | Enums/records used solely by upscaler management (`Fsr4OverrideVariant`, `OptiScalerCompatibility`, `DlssDllInfo`, `GameUpscalerInspection`, `UpscalerActionResult`, `Fsr4GpuTier`, `UpscalerDeploymentManifest`, `UpscalerVerificationReport`, `DlssSwapPreview`, etc.). |
| `src/Cadence/Services/Interfaces/IUpscalerManager.cs` | 6 | Remove after PR 2 decouples `SessionOrchestrator` and PR 3 removes `MainWindow` consumers. |
| `src/Cadence/Services/Interfaces/IUpscalerDownloader.cs` | 8 | Remove after PR 3 removes `MainWindow` and `App` consumers. |
| `src/Cadence/Services/UpscalerManager.cs` | 100 | Core manager entry point, manifest/backup constants, game inspection. |
| `src/Cadence/Services/UpscalerManager.DeployAndRestore.cs` | 101 | Apply/restore/rollback logic (superseded for legacy files by standalone `tools/Cadence.LegacyUpscalerRestore` in PR 1). |
| `src/Cadence/Services/UpscalerManager.DlssAndVerify.cs` | 154 | DLSS preview/swap and manifest verification. |
| `src/Cadence/Services/UpscalerManager.FileSystem.cs` | 3 | Path containment, symlink check, atomic manifest write, SHA-256 helpers (mirrored in standalone PR 1 utility). |
| `src/Cadence/Services/UpscalerDownloader.cs` | 10 | **Wait for PR 2 extraction** of 5 shared helpers used by `UpdateService.cs`. |
| `src/Cadence/Services/UpscalerDownloader.Archives.cs` | 1 | Contains `ExtractZipSafely` — **extract to core helper in PR 2** before deleting. |
| `src/Cadence/Services/UpscalerDownloader.Checksums.cs` | 1 | Contains `ParseChecksumForFile` — **extract to core helper in PR 2** before deleting. |
| `src/Cadence/Services/UpscalerDownloader.Fsr4AndDlss.cs` | 102 | FSR 4 override / DLSS downloader implementation. |
| `src/Cadence/Services/UpscalerDownloader.OptiScaler.cs` | 73 | OptiScaler downloader implementation. |
| `src/Cadence/UI/MainWindow.Upscalers.cs` | 239 | Upscaler expander UI logic, downloads, folder pickers, preview, verify/repair/restore handlers. |
| `src/Cadence.Tests/UpscalerManagerTests.cs` | 395 | Manager tests; migrate any shared path/security assertions only if applicable to new core code. |
| `src/Cadence.Tests/UpscalerDownloaderTests.cs` | 202 | **Keep/move tests for the 5 extracted `UpdateService` helpers** in PR 2 before deleting upscaler-only downloader tests. |

### 2.2 Extract to Core in PR 2 (Shared utility coupling)

`src/Cadence/Services/UpdateService.cs` directly depends on 5 static helpers on `UpscalerDownloader`:

| Caller Line | Method Called | Extraction Target (PR 2) |
| :--- | :--- | :--- |
| `UpdateService.cs:34` | `UpscalerDownloader.CreateDefaultHttpClient(TimeSpan)` | Core helper (e.g., `SecureDownloadHelper.cs`) |
| `UpdateService.cs:307` | `UpscalerDownloader.ParseChecksumForFile(string, string)` | Core helper |
| `UpdateService.cs:321` | `UpscalerDownloader.ExtractZipSafely(string, string)` | Core helper |
| `UpdateService.cs:643`, `666` | `UpscalerDownloader.IsAllowedDownloadUri(Uri)` | Core helper |
| `UpdateService.cs:648`, `671` | `UpscalerDownloader.SendWithValidatedRedirectsAsync(...)` | Core helper |

### 2.3 Modify / Decouple (PR 1 → PR 4)

| Path | Exact Lines / Symbols | Target PR | Planned Change |
| :--- | :--- | :---: | :--- |
| `src/Cadence/Services/ConfigStore.cs` | Lines 62–65 (`PreferredFsr4GpuTier`), 98–101 (`Fsr4OverrideVariant`) | PR 1 / PR 3 | **PR 1:** Add one-time pre-migration backup (`config.legacy-upscaler-backup.json`) before any rewrite when legacy keys exist. **PR 3:** Remove obsolete enum validations after properties are deleted. |
| `src/Cadence/Services/SessionOrchestrator.cs` | Lines 23, 64, 77 (`IUpscalerManager`), 243 (`HasManagedFrameGenDll`) | PR 2 | Remove `IUpscalerManager` dependency; drive `FlagFrameGenAware` exclusively from `GameProfile.EnableFrameGenCoordination`. |
| `src/Cadence/Services/SessionOrchestrator.RuntimeUpdates.cs` | Lines 96, 268, 324 (`HasManagedFrameGenDll`), 378–380 (`FlagFrameGenAware`) | PR 2 | Drop `managedFrameGenDeployed` parameter/probing; use `profile.EnableFrameGenCoordination` directly. |
| `src/Cadence/Services/SessionOrchestrator.ProcessWatcher.cs` | Line 228 (`HasManagedFrameGenDll`) | PR 2 | Remove `_upscalerManager?.InspectGame(...)` probe; rely solely on `_activeProfile.EnableFrameGenCoordination`. |
| `src/Cadence.Tests/SessionOrchestratorTests.cs` | Lines 1062–1072 (`FakeUpscalerManager`), 1161, 1196 | PR 2 | Remove `FakeUpscalerManager`; verify manual `EnableFrameGenCoordination` on/off & runtime update behavior. |
| `src/Cadence/App.xaml.cs` | Lines 47, 120, 164–165, 335 | PR 3 | Remove `_upscalerDownloader` and `new UpscalerManager(_logger)` construction/injection/disposal. |
| `src/Cadence/UI/MainWindow.xaml.cs` | Lines 76–77, 110–111, 134–135, 293, 361, 502–530 | PR 3 | Remove `IUpscalerManager`/`IUpscalerDownloader` DI fields/params, `_upscalerVerifyCts`, `RefreshUpscalerInspection()`, and pre-launch verify/repair prompt. |
| `src/Cadence/UI/MainWindow.ProfilesAndSettings.cs` | Lines 32, 35, 262–263, 297–301, 310, 312, 474–481, 511, 516 | PR 3 | Remove upscaler checkbox/combo/textbox load/save and visibility calls; **keep** `FrameGenCoordCheck` (`EnableFrameGenCoordination`, lines 287, 468). |
| `src/Cadence/UI/MainWindow.xaml` | Lines 581–758 (`UpscalerExpander` block), line 901 (`ShowAmdUpscalerToolsCheck`) | PR 3 / PR 4 | Remove upscaler expander and global toggle; rebalance layout spacing. Update line 831 (`Frame Gen Coordination`) tooltip/text to clarify manual opt-in; keep line 918 (`Alt + C` OptiScaler-safe note) as compatibility guidance. |
| `src/Cadence/Models/GameProfile.cs` | Lines 52–55, 84–87 (`EnableOptiScaler`, `EnableDlssSwap`, `Fsr4OverrideVariant`, `CustomFsr4DllPath`) | PR 3 | Remove obsolete properties; **preserve** `EnableFrameGenCoordination` (lines 60, 92). |
| `src/Cadence/Models/AppConfig.cs` | Lines 10–14 (`ShowAmdUpscalerTools`, `OptiScalerLibraryDirectory`, `Fsr4OverrideLibraryDirectory`, `DlssLibraryDirectory`, `PreferredFsr4GpuTier`) | PR 3 | Remove obsolete properties; preserve all other settings and `%AppData%\ConsoleModePro` path. |
| `src/Cadence/Services/ProfilePortabilityService.cs` | Lines 142, 158, 168–171, 192–194 | PR 3 | Remove obsolete property copies/sanitization; **preserve** `EnableFrameGenCoordination` (line 199) and ensure unknown legacy JSON properties remain ignored on import. |
| `src/Cadence.Tests/ConfigStoreTests.cs` | Lines 102, 120, 130, 141, 152, 156, 165, 196, 203–204, 233–234 | PR 1 / PR 3 | **PR 1:** Add pre-migration backup and unknown-legacy-key tolerance tests. **PR 3:** Update assertions once obsolete properties are removed. |
| `src/Cadence/Services/GpuVendorDetector.cs` | Lines 7, 10, 53, 109 (`amdFsr4DriverProbe`) | PR 3 | Decide between removing `amdFsr4DriverProbe` (keeping vendor classifier tested by `ControlCenterTests.cs:304`) or removing if unused. |
| `src/Cadence/Services/BottleneckAnalyzer.cs` | Line 270 | PR 4 | Rephrase advice so it clearly refers to user-managed in-game upscaling rather than Cadence-managed tools. |
| `src/Cadence/Cadence.csproj` | Line 19 (`<Description>`) | PR 4 | Remove `"and upscaler manager"` from assembly description. |
| `README.md`, `spec.md`, `TROUBLESHOOTING.md`, `docs/COMPATIBILITY_MATRIX.md` | Current product docs (15, 9, 14, 9 hits) | PR 4 | Update to reflect simplified core, manual `EnableFrameGenCoordination`, standalone legacy restore tool, and user-managed third-party upscaler compatibility. |
| `NOTICE.md` | Lines 7–19 (8 hits) | PR 4 | Update inaccurate feature description ("includes an optional FSR 4 & Upscaler Boost file manager") while preserving required third-party license/attribution notices. |

### 2.4 Keep Intact (Compatibility & Historical Records)

| Path | Ref Count | Reason |
| :--- | :---: | :--- |
| `native/Cadence.Hook/src/overlay_renderer.cpp` | 1 | Line 494 comment noting third-party overlay WndProc coexistence (Steam/Discord/ReShade/OptiScaler). Keep intact. |
| `native/Cadence.Hook/include/cadence/ipc_protocol.h` & `src/Cadence/Services/NativeIpcProtocol.cs` | 0 | `FlagFrameGenAware = 1u << 7` retained; 256-byte binary IPC layout unchanged. |
| `CHANGELOG.md` | 22 | Historical release record — do not rewrite history. |
| `docs/release-notes/v1.1.0.md` – `v1.7.0.md` | 46 | Historical release notes — keep intact. |
| `docs/superpowers/specs/*`, `docs/superpowers/plans/*` | 33 | Historical design/plan docs — keep intact. |

---

## 3. Staged Execution Sequence (Phase A)

1. **PR 0 (This commit):** Baseline CTest snapshot, exhaustive dependency audit, and PR sequence.
2. **PR 1:**
   - Standalone optional CLI utility `tools/Cadence.LegacyUpscalerRestore` (`net10.0`, zero references from `src/Cadence`, excluded from `dist/Cadence-win-x64`) with dry-run, path-containment, symlink/reparse-point blocking, SHA-256 verification, explicit removal confirmation, and atomic backup preservation on partial/failed restore.
   - `tools/Cadence.LegacyUpscalerRestore.Tests` (`net10.0`, xUnit) covering all edge cases.
   - `src/Cadence/Services/LegacyConfigBackupHelper.cs` + `ConfigStore.cs` one-time pre-migration backup (`config.legacy-upscaler-backup.json`) + `ConfigStoreTests.cs` tests.
   - CI integration in `.github/workflows/ci.yml` to test `tools/Cadence.LegacyUpscalerRestore.Tests` on Windows and Linux.
3. **PR 2:** Extract the 5 shared `UpdateService` HTTP/checksum/ZIP helpers into a core utility (with unit tests), remove manifest-based `HasManagedFrameGenDll` probing from `SessionOrchestrator*.cs`, and remove `IUpscalerManager` from `SessionOrchestrator`.
4. **PR 3:** Remove upscaler manager, downloader, models, UI (`MainWindow.Upscalers.cs` + XAML expander/toggle), obsolete `AppConfig`/`GameProfile` properties, and upscaler-only tests; rebalance `MainWindow.xaml`.
5. **PR 4:** Update active docs (`README.md`, `spec.md`, `TROUBLESHOOTING.md`, `NOTICE.md`, `docs/COMPATIBILITY_MATRIX.md`, `Cadence.csproj`, `BottleneckAnalyzer.cs`), run Windows + Linux CI and physical smoke tests, and produce the 7-point final audit report.

---

## 4. Non-Negotiable Safety Checklist

- [ ] Never delete `%AppData%\ConsoleModePro\Upscalers` automatically.
- [ ] Never delete `.consolemode-upscaler-manifest.json` or `.cmpro.orig` files automatically.
- [ ] Never modify, overwrite, or remove any game-folder DLL during Cadence startup or game launch.
- [ ] Preserve `%AppData%\ConsoleModePro` data location and all non-upscaler profile/global settings.
- [ ] Keep `EnableFrameGenCoordination` and `FlagFrameGenAware` working as a manual per-game opt-in.
- [ ] Keep Cadence's hook DLL integrity checks, process identity checks, and protected executable blocklist unchanged.
