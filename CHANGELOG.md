# Changelog

All notable changes to **Cadence** *(formerly ConsoleMode Pro)* are documented here in plain, gamer-friendly language.

## [Unreleased]

> **Active Development (`v0.0.0` Dev Builds):** Formal GitHub Releases are **postponed** while Cadence focuses on frame-pacing validation on real hardware. `.github/workflows/release.yml` is gated behind the `CADENCE_RELEASES_ENABLED=true` repository variable. Testers can download the latest `Cadence-win-x64` build from a green [**GitHub Actions**](https://github.com/SLVRHND-CMD/Cadence/actions) run (older `v1.x` releases remain archived).

### Removed / Core Simplification
- **Built-In Upscaler Management Removed:** Removed built-in downloading, deployment, DLL swapping (OptiScaler, AMD FSR 4, and NVIDIA DLSS swapper), verification, repair, and related UI/profile fields so Cadence stays focused on frame delivery, display synchronization, and diagnostics. Users manage third-party upscalers independently.
- **Manual Frame Gen Coordination:** Decoupled **Frame Gen Coordination** (`EnableFrameGenCoordination`) from upscaler manifests so it acts strictly as a manual per-game opt-in.
- **Legacy Config Backup & Optional Restore Tool:** Loading an older `v1.x` config automatically creates a one-time `config.legacy-upscaler-backup.json` backup without touching `%AppData%\ConsoleModePro\Upscalers` or existing `.cmpro.orig` backups. Added a standalone optional CLI utility (`tools/Cadence.LegacyUpscalerRestore`) for dry-run inspection and hash-verified restoration of legacy deployments.

### Phase C — Frame-Pacing Audit & Presentation Diagnostics *(In Progress)*
- **Presentation & VRR Path Diagnostics:** Added read-only reporting for swapchain interception, raw vs. effective `SyncInterval`, `ALLOW_TEARING` flags, scanout timing source (hardware stats vs. QPC fallback), and average scanout interval.
- **In-Game Diagnostic Snapshot (`Ctrl + Shift + F9`):** Silently saves a full Markdown report to `Reports\` beside `Cadence.exe` (falling back to `%LocalAppData%\Cadence\Reports\` if read-only) and preserves presentation diagnostics in post-session reports.
- **Frame-Pacing Audit & Native Test Expansion:** Added [`docs/research/FRAME_PACING_AUDIT.md`](./docs/research/FRAME_PACING_AUDIT.md) and a 9th deterministic C++20 CTest target (`frame_pacer_audit_tests`).
- **Development Build Identity & Compatibility Matrix:** Reset dev version metadata to `0.0.0`, embedded the short source commit SHA (`v0.0.0 (<sha>)`, or `local` for local builds) in diagnostic reports and the app header subtitle, and updated [`docs/COMPATIBILITY_MATRIX.md`](./docs/COMPATIBILITY_MATRIX.md) for repeatable `0.0.0-dev` hardware testing.
- **Control Center UI Refinement (PR #53):** Transitioned the WPF Control Center (`MainWindow`, `AddGameDialog`, `DarkTheme`) to a warm-neutral, light-first desktop palette with full WCAG AA text contrast and reconciled native CTest documentation to 9 targets.
- **DXGI `PresentArbiter` Interop Gating (PR #54):** Added read-only `PresentArbiter::CanProcessPresent` and gated DXGI pre-Present GPU-fence waits, timestamp polling, post-Present timestamp opening, and DXGI telemetry writes behind `PresentArbiter` ownership so secondary DXGI interop swapchains cannot stall or pollute Vulkan/OpenGL sessions.

### Phase B Foundations *(Experimental — Hardware Validation Pending)*
- **Stability Guard 2.0 & Opt-In GPU Timestamps:** Separated GPU execution time from GPU wait time, added sample freshness, diagnosis confidence, and structured evidence, and added opt-in non-blocking 3-slot D3D11/D3D12 GPU execution timestamp queries (Vulkan/OpenGL honestly report `Unsupported`).
- **Opt-In Read-Only D3D11 RRI Prototype:** Added the platform-independent C++20 Render Resource Inspector core, opt-in D3D11 hook (`FlagEnableResourceInspector`), and self-authored `RriSandboxD3D11` test harness.
- **Integration & Adaptive Quality Frameworks:** Added the game integration registry, settings recovery store, transactional rollback coordinator, adaptive resolution governor, and capability-aware Console Motion Profiles UI using `NoOpGameIntegrationAdapter` only. Real game-engine integrations remain deferred until core frame-pacing validation is complete.

---

## [v1.7.0] - 2026-12-26

*(Consolidation Release: Hardening, Modular Architecture, Cadence Rename & Migration Safety — [Full release notes](./docs/release-notes/v1.7.0.md))*

> **One-Time Manual Upgrade Notice (from v1.6.2 or earlier):** Because `v1.7.0` renames the companion native DLLs from `ConsoleModePro.*.x64.dll` to `Cadence.*.x64.dll`, please download and extract `Cadence-v1.7.0-win-x64.zip` manually once. Your settings, profiles, recovery state, downloaded upscalers in `%AppData%\ConsoleModePro`, and game-folder `.cmpro.orig` backups are preserved automatically. Subsequent in-app updates work normally again.

### Reliability, Hardening & Codebase Consolidation
- **Native Hook, IPC & Security Hardening:** Consolidated audit hardening across DX12/Vulkan hook safety, seqlock IPC consistency, process-identity validation, filesystem/symlink boundary guards, recovery/concurrency reliability, and UI accessibility.
- **Safe Native Attach & Init Failure Handling:** Updated `Cadence.Hook.x64.dll` (`DllMain`) to create its shutdown event before pinning, handle `CreateEventW`, module-pin, and `CreateThread` failures safely under Windows Loader Lock rules (leaving a failed post-pin attach inert), preserve terminal failure states across detach, and leave the IPC heartbeat cleared on runtime init failure so an uninitialized hook is never reported as ready.
- **Cadence Codebase & DLL Rename:** Renamed the solution, C# projects/namespaces, and native DLLs to `Cadence.sln`, `Cadence`, `Cadence.Tests`, `Cadence.Hook.x64.dll`, and `Cadence.Drivers.x64.dll` (and split large service/UI classes into focused modules).
- **Migration Safety:** Preserved `%AppData%\ConsoleModePro` and `.consolemode-upscaler-manifest.json` / `.cmpro.orig` backups; added cross-version single-instance mutex/event handling, legacy `ConsoleModePro` Run-key migration & stale versioned-folder Startup path refresh, legacy `consolemode-*.log` retention cleanup, and stale legacy DLL cleanup in the updater.
- **Unified Version Metadata:** Consolidated application version, diagnostic report version, and HTTP `User-Agent` strings behind `AppVersionInfo` so metadata stays aligned with `v1.7.0`.
- **Auto-Apply Defaults to Off:** Newly added game profiles now default **Turn on automatically when this game starts** (`AutoApply`) to **Off**; you can still opt in per game with the toggle.

---

## [v1.6.2] - 2026-12-25

*(Upscaler Downloads, Overlay Input Isolation, Auto-Updater Rename, DX12 Hardening & Simple UI Mode — [Full release notes](./docs/release-notes/v1.6.2.md))*

### Fixes & Improvements
- **OptiScaler Download Fix:** Updated `UpscalerDownloader` to verify GitHub's built-in asset `digest` (`sha256:...`) alongside `.sha256` sidecar files so official OptiScaler releases (such as v0.9.5) download and verify cleanly, and fall back to the verified `OptiScaler-BC250` ZIP if an official release omits both.
- **NVIDIA DLSS Auto-Download & Auto-Detection:** Added one-click official NVIDIA DLSS download (`nvngx_dlss.dll`, `nvngx_dlssg.dll`, `nvngx_dlssd.dll`) from `NVIDIA/DLSS` on GitHub with Git blob SHA-1 verification into `AppData\Upscalers\DLSS`, automatically sets the DLSS library folder, and auto-detects existing DLLs on startup.
- **Auto-Updater Versioned Folder Rename:** When installed inside a versioned release folder (e.g., `Cadence-v1.6.1-win-x64`), the auto-updater now switches its working directory to `%TEMP%`, renames the folder to the new version after updating, and refreshes the Windows Startup registry path on next launch.
- **Overlay Controller & RawInput Isolation:** Added an XInput hook (`xinput1_4.dll`, `xinput1_3.dll`, `xinput9_1_0.dll`, covering `XInputGetState` and ordinal 100 `XInputGetStateEx`) plus `WM_INPUT` suppression so navigating the in-game overlay menu no longer sends controller or raw input through to the game (with a 200 ms close grace window so releasing `B`/`A` doesn't leak).
- **DirectX 12 Stability Hardening:** Changed `EnableGpuFencePacing` to opt-in (`false` by default) to prevent DX12 queue fence stalls (`ERR_GFX_STATE`) when toggling FPS targets in games like Red Dead Redemption 2, and guarded DX12 overlay/fence signaling against device-removed states.
- **Simple / Advanced UI Mode:** Added a **Simple Mode** default (with a one-click **Advanced Mode** toggle) that keeps everyday game & FPS controls front-and-center while hiding Diagnostics and Advanced Settings until needed, and automatically hides AMD FSR 4 controls on NVIDIA GPUs (and NVIDIA DLSS controls on AMD GPUs).

---

## [v1.6.1] - 2026-12-21

*(Security, Stability, Accessibility & CI Hardening Patch — [Full release notes](./docs/release-notes/v1.6.1.md))*

### Fixes & Hardening
- **Native Hook & Driver Safety:** Prevented DX12 command-queue UAF on teardown, fixed Vulkan `ProbeDummyVulkanIcd` null-handle crash and swapchain re-entrancy / `orig_fn` null checks, tracked DXGI `GraphicsApi` per swapchain, removed silent NVAPI global DRS profile mutation fallback, guarded `DllMain` detach on pinned modules, and enabled MSVC `/W4 /sdl /guard:cf` (`/GUARD:CF`).
- **Security & Reliability:** Enforced fail-closed hook DLL SHA-256 verification with read-locked handle across injection and full-path module matching; added validated manual HTTP redirect handling, missing official OptiScaler `.sha256` fail-closed checks, and zip-bomb limits; upgraded the updater script to atomic `*.new`/`*.old` with rollback and validated cleanup root; disabled `AutoApply` on imported profiles; hardened `UpscalerManager` `.tmp`/source symlink and `ExePath`/`RestoreGame` checks; blocked UNC launches in `GameLauncher`; added `SetPrimaryDisplay` commit rollback, `SteamLibraryScanner` `stackalloc` cap & reparse skipping, `WindowsProcessOptimizer` creation-time PID-reuse check, and double-domain overlay FPS clamping.
- **UI, Controller & Accessibility:** Added `app.manifest` (`PerMonitorV2` DPI), improved `TextMuted`/`Danger`/`BorderSubtle`/focus-ring/checked-tab contrast, fixed controller `Confirm` on `Expander` headers (`ToggleButton`), and added `AutomationProperties` across chrome and primary controls.
- **CI & Governance:** SHA-pinned GitHub Actions, job-scoped `contents: write` in `release.yml`, and added `SECURITY.md`.

---

## [v1.6.0] - 2026-12-21

*(Validation & Polish Release — [Full release notes](./docs/release-notes/v1.6.0.md))*

### Native Testing, DLSS Swapper UX & Diagnostics
- **Expanded Native C++20 Tests & CI:** Added 4 dedicated deterministic CTest targets (`swapchain_policy_tests`, `present_arbiter_tests`, `dx12_queue_registry_tests`, `ipc_client_tests`) alongside `frame_pacer_tests`, made `IpcClient` platform-independent with an external-block test seam and enum/flag sanitization, and wired all 5 targets into Windows and Linux CI.
- **NVIDIA DLSS Swapper Preview & Warnings:** Added installed vs. replacement DLL version comparison, downgrade / unknown-version / incomplete-set warnings, a live pre-apply change preview banner, honest compatibility notes, and a pre-apply confirmation dialog before swapping.
- **Richer Diagnostics, Copy Summary & Export Privacy:** Added one-click **Copy Summary**, plain-text report export (`.txt`), collapsible **Technical Details** in HTML exports, Cadence version / FPS / sync / display / VRR / HDR / audio metadata, distinct attach/session states, and privacy tests covering HTML, Markdown, text, and summary exports (verifying background process redaction and zero leakage of local paths, usernames, or machine names).
- **Compatibility Matrix & Docs:** Separated automated CI coverage from physical hardware validation status (marking untested GPU/API combinations explicitly as **Not Yet Validated**) and updated troubleshooting for DLSS warnings, profile import/export, and issue reporting.

---

## [v1.5.1] - 2026-12-21

*(Safety & Reliability Patch — [Full release notes](./docs/release-notes/v1.5.1.md))*

### Fixes & Hardening
- **Game-Folder Filesystem Boundaries:** Hardened `UpscalerManager` scanning, deployment, verification, and restoration to skip/reject reparse points, symlinks, junctions, `..` traversal, rooted paths, and alternate data streams inside the game folder while preserving normal symlinked game library roots and `.cmpro.orig` backups.
- **Dynamic Overlay Hotkey Label:** Native Quick Access Menu title now reflects the active keyboard hotkey preset (`Alt+C`, `Alt+End`, or `Alt+F8`) instead of the hardcoded `Alt+Ins` label.
- **Atomic & Version-Checked Profile Import:** Enforced `SchemaVersion` validation, 5 MB / 500-profile safety limits, duplicate-executable deduplication, and atomic staged imports (leaving existing profiles untouched on failure; legacy raw JSON arrays remain supported).
- **Documentation & Troubleshooting:** Added NVIDIA DLSS Swapper and filesystem-boundary troubleshooting guidance, updated the hardware compatibility matrix checklist, and clarified heuristic anti-cheat and file-detection compatibility disclaimers.

---

## [v1.5.0] - 2026-12-21

*(NVIDIA DLSS Swapper, OptiScaler Guidance, Hotkey Presets & Portability — [Full release notes](./docs/release-notes/v1.5.0.md))*

### Upscaler Boost & Compatibility Guidance
- **NVIDIA DLSS DLL Swapper:** Detects `nvngx_dlss.dll`, `nvngx_dlssg.dll`, and `nvngx_dlssd.dll` versions and swaps matching DLLs from a user-selected local library with `.cmpro.orig` backups, anti-cheat & symlink guards, SHA-256 verification/repair, and one-click restore (no proprietary NVIDIA DLLs bundled). **Upscaler Boost** now auto-shows on both AMD and NVIDIA GPUs.
- **Plain-English OptiScaler Compatibility Verdict:** Added a color-coded **Likely Supported / Unlikely / Blocked** banner with plain-English guidance and a one-click **Check OptiScaler Compatibility List ↗** link.

### Overlay, Portability & Privacy
- **Configurable Overlay Keyboard Hotkey:** Added **`Alt + C` (Default)**, **`Alt + End`**, and **`Alt + F8`** presets in **App Settings**, synced live to the native hook via IPC offset `208`.
- **Portable Profile Import / Export:** Export and import validated JSON profiles under **App Settings** (strips machine-local paths/device IDs, sanitizes enums, preserves local paths on update, and rejects protected executables).
- **Session Report Privacy Toggle:** Added **Hide top background process name in exported session reports** (`[Redacted]` in HTML and Markdown exports).

---

## [v1.4.0] - 2026-12-21

*(Reliability, Compatibility & Documentation Polish — [Full release notes](./docs/release-notes/v1.4.0.md))*

### Fixes & Reliability
- **OptiScaler-Safe Overlay Hotkey (`Alt + C`):** Changed the in-game Quick Access Menu keyboard shortcut from `Alt + Insert` to `Alt + C` to avoid colliding with OptiScaler's `Insert` menu key.
- **Reliable Auto-Apply & Launch Attachment:** Added bounded retries (with backoff) for transient early-launch attach failures, PID-handoff auto-apply from `Idle`, non-blinking staged retries during **Launch Game**, and explicit attach-failure logging in **Recent Activity**.

### Compatibility Check & Documentation
- **Upgraded Compatibility Check:** Added target-display awareness (with disconnected display fallback warning), HDR vs. SDR display distinction, target audio endpoint checks, and an explicit single-player/offline anti-cheat caution.
- **Docs, Visuals & Test Matrix:** Updated `README.md` with Control Center, in-game overlay, and architecture visuals plus a Portable badge; synced `spec.md`, `CHANGELOG.md`, and `AGENTS.md`; added `TROUBLESHOOTING.md` and `docs/COMPATIBILITY_MATRIX.md`.

---

## [v1.3.1] - 2026-12-21

*(Patch release — [Full release notes](./docs/release-notes/v1.3.1.md))*

### Fixes
- **In-App Updater Button Now Enables Immediately:** Fixed `CheckForUpdatesAsync` refreshing the update banner while `_updateBusy` was still `true`, so **Install & Restart** is clickable immediately once an update check completes without minimizing to tray first.

---

## [v1.3.0] - 2026-12-21

*(Console Motion, Couch PC & Multi-Storefront Update — [Full release notes](./docs/release-notes/v1.3.0.md))*

### Console Motion & VRR Pacing Engine
- **GPU-Fence Pacing, Custom FPS & Exact Fixed-Hz Sync:** Improved frame-pacing smoothness across 30, 40, and Custom FPS targets (including 45 FPS) with DXGI `SyncInterval` matching on Fixed-Hz displays and VRR LFC ceiling alignment (e.g., picking 120 Hz or 180 Hz when available for sub-48 FPS targets).
- **VRR-Safe Cap & Frame Gen Coordination:** Added one-click VRR-Safe Cap and Frame Generation coordination flags, plus live scanout jitter, judder count, and GPU wait telemetry.
- **Smarter Stability Guard:** Added shader-compilation and traversal spike filtering to prevent premature auto-tier step-downs, paired with hysteresis step-up cooldowns.

### Couch PC Experience
- **Multi-Monitor / TV & Audio Output Targeting:** Added per-game target display selection (with optional temporary primary-monitor switching) and default Windows audio output endpoint targeting, applied in staged order and restored in reverse order.
- **Per-Game Windows HDR Auto-Toggle:** Added `Unchanged`, `Force On`, and `Force Off` HDR control via Win32 DisplayConfig Advanced Color (automatically skipped on SDR displays).
- **Crash & Reboot Safe Recovery:** Failed launches, cancellations, and hook-attach failures roll back staged display, HDR, and audio changes; after a reboot, persistent Audio, HDR, and VRR states restore while skipping transient refresh-rate and primary-display switches.
- **Controller-First UI & PlayStation Glyphs:** Added XInput navigation to the main Cadence launcher, live Xbox / PlayStation (DualSense) glyph switching, and 5 customizable overlay menu chord presets.

### Multi-Storefront Discovery & HTML Reports
- **5-Storefront Auto-Discovery:** Expanded **Add Game** scanning to **Steam**, **Epic Games**, **GOG Galaxy**, **Xbox / PC Game Pass**, and **Playnite** (with Steam winning on duplicates).
- **Self-Contained HTML Session Reports:** Export Stability Guard diagnostics as a dark offline `.html` report with inline SVG progress bars, KPI cards, and system telemetry (Markdown and text exports remain available).

---

## [v1.2.0] - 2026-12-20

### Rebrand, Retro Theme & Icon
- Renamed **ConsoleMode Pro** to **Cadence** (`Cadence.exe` / `Cadence-v1.2.0-win-x64.zip`). Existing profiles and downloaded OptiScaler / FSR 4 files in `%AppData%\ConsoleModePro` carry over automatically.
- Replaced the bright white default Windows title bar with a **blended dark slate-teal `WindowChrome` title bar** on both the main window and **Add Game** dialog.
- Restyled the desktop app and in-game overlay with a crisp **Windows 2000 Dark Edition** inspired charcoal + steel-border + retro cyan theme (`2px` corners, readable `Segoe UI` / `Consolas` fonts).
- Added a custom multi-size retro **CRT monitor + cyan pulse icon** (`Cadence.ico`) for File Explorer, taskbar, title bar, and the system tray (with a status dot for idle / active / warning).

### Built-In Auto-Updater
- Added automatic GitHub release checks on startup (toggleable in **App Settings**) plus a manual **Check for Updates** button.
- Added a compact sidebar update banner that downloads the new `.zip`, verifies `SHA256SUMS.txt`, swaps files in place when no game is running, and restarts cleanly.

### Security & Hardening
- Bundled all PR #6 security hardening fixes: current-user-only shared-memory ACLs, spoofed PID/enum protection, `System32`-only XInput loading, hook DLL symlink & hash-tamper checks, symlinked `.exe` launch blocking, fail-closed upscaler checksum checks, config sanitization on load, Dependabot security alerts + weekly config, and GitHub Actions upgrades off Node 20.

---

## [v1.1.0] - 2026-12-17

### Highlights & Performance
- Upgraded ConsoleMode Pro to **.NET 10 LTS** for snappier startup, lower overhead, and faster launching from the single portable `.exe`.
- Improved frame limiter timing precision so locked framerates (30, 40, 60 FPS) feel steadier and hitches stay smaller.
- Widened the overlay's P99 and frametime history window so brief loading spikes settle down naturally, and reduced background controller polling when controllers are disconnected.

### Game Launchers, Monitors & TVs
- Added automatic monitor refresh-rate restore when exiting a game attached manually via **Apply Now**.
- Added automatic refresh-rate recovery after Windows Sleep, Hibernation, or an unexpected restart while a custom refresh rate was active.
- Improved refresh-rate switching on TVs and monitors that advertise `59.94 Hz` / `60 Hz` or `119.88 Hz` / `120 Hz` modes.
- Fixed re-attaching when a game launches through a separate splash screen, launcher stub, or Elevated/Admin process.
- Made G-Sync and FreeSync detection accurately check your Windows primary display without false warnings on multi-GPU laptops.

### Stability & Graphics Compatibility
- Fixed crashes and screen-resize flickers in DirectX 11, DirectX 12, Vulkan, and OpenGL games.
- Improved background startup reliability and made sure profile saves never corrupt settings if Windows shuts down mid-write.
- Protected user edits in `OptiScaler.ini` when verifying or repairing upscaler files, and hardened the built-in system safety blocklist.

### UI & Everyday Polish
- Styled dropdown menus in full dark mode and added visible focus outlines for keyboard and controller navigation.
- Clarified AMD FSR 4 preset descriptions and RX 6000 compatibility labels.
- Updated the system tray icon badge to `"CM"`, showed the current version in the sidebar, and paused background status updates while minimized to the tray.

---

## [v1.0.1] - Previous Maintenance Release
- Standalone `.exe` packaging polish, automated release checksums (`SHA256SUMS.txt`), and initial stability fixes.

## [v1.0.0] - Initial Public Release
- Launch of ConsoleMode Pro: per-game 30 / 40 / 60 / custom FPS caps, automatic 120 Hz / 60 Hz refresh-rate switching, compact in-game overlay + controller quick menu, Stability Guard recovery, and optional AMD FSR 4 / OptiScaler management.
