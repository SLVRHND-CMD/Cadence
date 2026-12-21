# Cadence Phase 2 — Couch PC Experience Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (inline execution, cost-efficient default) or superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Deliver Phase 2 ("Couch PC Experience"): multi-monitor/TV targeting with optional primary display switching, per-game Windows HDR auto-toggle, Windows Core Audio output switching, controller-first WPF desktop navigation with a dynamic hint bar, Xbox vs. PlayStation (DualSense) glyphs, and custom in-game overlay toggle chords — all defaulting to no-op on single-monitor 1080p SDR setups.

**Architecture:** Extend the 256-byte binary IPC block with `FlagPlayStationGlyphs` (`1u << 8`) and `overlay_chord_preset` (offset `204`, leaving `reserved[48]` at offset `208`). Add hardware-abstracted, mockable `IDisplayService` extensions (multi-display enumeration, primary switch via `CDS_SET_PRIMARY`, HDR via `DisplayConfig` Advanced Color APIs), `IAudioEndpointService` (Core Audio `IMMDeviceEnumerator` + `IPolicyConfig`), and `IGamepadInputService` (dynamic XInput polling). Stage environment changes before launch in `SessionOrchestrator` with atomic `RecoveryState`, reverse-order teardown, and immediate rollback on launch or hook-attach failure.

**Tech Stack:** `.NET 10` (`net10.0-windows`, x64, WPF), **C++20** (MSVC x64, `ConsoleModePro.Hook.x64.dll`), Win32 `DisplayConfig` / `ChangeDisplaySettingsExW`, Core Audio COM, dynamic XInput (`xinput1_4.dll` / `xinput9_1_0.dll` / `xinput1_3.dll`), xUnit, CMake/CTest.

**Spec:** `docs/superpowers/specs/2026-12-20-couch-pc-experience-design.md`

## Global Constraints
- Target `.NET 10` (`net10.0-windows`, x64) for WPF and **C++20** (MSVC x64) for `ConsoleModePro.Hook.x64.dll`.
- Keep `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h` and `src/ConsoleModePro/Services/NativeIpcProtocol.cs` strictly binary-compatible (`sizeof == 256`, `Pack = 8`, Magic `0x434D5031`, Version `1`, offsets `0..203` unchanged).
- Keep WinForms isolated to `src/ConsoleModePro/UI/TrayManager.cs`; preserve explicit WPF aliases (`Application`, `MessageBox`, `Brush`, `OpenFileDialog`) in `.xaml.cs` files.
- Enforce the protected executable blocklist everywhere.
- Never change live monitor primary status, refresh rate, HDR, audio endpoints, or inject DLLs during builds or automated tests; mock `IDisplayService`, `IAudioEndpointService`, `IGamepadInputService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
- All new per-profile Couch PC fields default to no-op (`TargetDisplayDeviceName = ""`, `MakeTargetDisplayPrimary = false`, `HdrMode = Unchanged`, `TargetAudioDeviceId = ""`).
- No dedicated `45 FPS` preset button (keep `45 FPS` as Custom).
- Never intercept desktop controller input when `MainWindow` is hidden, minimized, or unfocused.
- Linux devbox runs `ctest` (`frame_pacer_tests`) and `dotnet build -p:EnableWindowsTargeting=true`; Windows MSVC DLL compilation and `.NET 10` xUnit execution are verified via GitHub Actions CI (`windows-build-and-test`).

## Review Focus
1. **Disconnected target display fallback (Task 4):** Profile targets `\\.\DISPLAY2` which is absent from `GetAvailableDisplays()` → falls back to primary display without throwing or calling `SetPrimaryDisplay`.
2. **Pre-launch rollback on launch failure/timeout/cancel (Task 4):** `LaunchAndActivateAsync` stages primary switch + Hz + HDR + audio *before* `launcher.Launch(profile)`; on failure, timeout, or cancellation, all staged changes roll back in reverse order and `RecoveryState` is cleared.
3. **Immediate rollback on `AttachAndConfigure` failure (Task 4):** When `AttachAndConfigure` fails after hardware changes were applied, `ActivateProfile` immediately rolls back audio, HDR, VRR, Hz, and primary display, clears `RecoveryState`, and returns `State = Idle`.
4. **SDR monitor HDR skip (Task 4):** Profile sets `HdrMode = ForceOn` on a display whose `GetHdrEnabled(...)` returns `null` (SDR) → skips `SetHdrEnabled`, leaves `HdrWasChanged = false`, and proceeds with launch/attach.
5. **TriggerBack threshold & unfocused desktop guard (Tasks 2 & 5):** `OverlayChordPreset.TriggerBack` (`LT+RT+Back`) fires only when both triggers are `>= 128` AND `Back` is held (not at `127`); `MainWindow` ignores every `GamepadAction` when `!IsVisible || !IsActive || WindowState == WindowState.Minimized`.

---

### Task 1: IPC 256-Byte Contract Extensions & Couch PC Models

**Files:**
- Modify: `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h`
- Modify: `src/ConsoleModePro/Services/NativeIpcProtocol.cs`
- Create: `src/ConsoleModePro/Models/CouchPcModels.cs`
- Modify: `src/ConsoleModePro/Models/GameProfile.cs`
- Modify: `src/ConsoleModePro/Models/AppConfig.cs`
- Modify: `src/ConsoleModePro/Services/Interfaces/INativeEngineService.cs`
- Modify: `src/ConsoleModePro/Services/NativeEngineService.cs`
- Test: `native/tests/frame_pacer_tests.cpp`
- Test: `src/ConsoleModePro.Tests/NativeIpcProtocolTests.cs`

**Interfaces:**
- Consumes: existing `IpcBlock` / `NativeIpcBlock` layout (`0..203`), `FeatureFlags` / `NativeFeatureFlags` (`bits 0..7`).
- Produces:
  - C++ (`consolemode::ipc`): `FlagPlayStationGlyphs = 1u << 8`, `enum class OverlayChordPreset : uint32_t { Default = 0, BumperBack = 1, BumperStart = 2, TriggerBack = 3, GuideConfirm = 4 }`, `uint32_t overlay_chord_preset` at offset `204`, `uint8_t reserved[48]` at offset `208`.
  - C# (`ConsoleModePro.Models`): `ProfileHdrMode`, `ControllerGlyphStyle`, `OverlayChordPreset`, `DisplayInfo`, `AudioEndpointInfo`; new `GameProfile`, `GlobalSettings`, and `RecoveryState` properties.
  - C# (`ConsoleModePro.Services`): `NativeFeatureFlags.FlagPlayStationGlyphs = 1u << 8`, `NativeIpcBlock.OverlayChordPresetOffset = 204`, `NativeIpcBlock.OverlayChordPreset` (`[FieldOffset(204)]`), `Reserved[48]` (`[FieldOffset(208)]`), `KnownFeatureFlagsMask` updated.
  - `INativeEngineService`: optional trailing `OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default` on `AttachAndConfigure` and `UpdateActiveConfig`; `IHostIpcStore.WriteHostConfig` optional trailing `uint overlayChordPreset = 0` written inside the odd/even `ConfigSequence` seqlock.

- [ ] **Step 1: Add failing C++ and C# IPC contract assertions**
  - In `native/tests/frame_pacer_tests.cpp` (`TestIpcVrrExtensions` or new `TestIpcCouchPcExtensions`): `static_assert(sizeof(IpcBlock) == 256)`, `offsetof(IpcBlock, overlay_chord_preset) == 204`, `offsetof(IpcBlock, reserved) == 208`, `FlagPlayStationGlyphs == (1u << 8)`, `OverlayChordPreset` enum values `0..4`.
  - In `src/ConsoleModePro.Tests/NativeIpcProtocolTests.cs`: verify `Marshal.SizeOf<NativeIpcBlock>() == 256`, `Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayChordPreset)) == 204`, `Reserved` at `208`, `FlagPlayStationGlyphs == (1u << 8)`, and `GameProfile.Clone()` preserves the 4 new Couch PC fields with no-op defaults.

- [ ] **Step 2: Run native test build to confirm RED**
  - Run: `cmake --build build-native-tests --target frame_pacer_tests`
  - Expected: compile error on missing `overlay_chord_preset` / `FlagPlayStationGlyphs`.

- [ ] **Step 3: Implement IPC structs, `CouchPcModels.cs`, config models, and `NativeEngineService` seqlock write**
  - Update `ipc_protocol.h` and `NativeIpcProtocol.cs` symmetrically.
  - Create `src/ConsoleModePro/Models/CouchPcModels.cs` with `ProfileHdrMode`, `ControllerGlyphStyle`, `OverlayChordPreset`, `DisplayInfo`, `AudioEndpointInfo`.
  - Extend `GameProfile` (`TargetDisplayDeviceName = ""`, `MakeTargetDisplayPrimary = false`, `HdrMode = Unchanged`, `TargetAudioDeviceId = ""`, copied in `Clone()`), `GlobalSettings` (`ControllerGlyphs = Xbox`, `OverlayChordPreset = Default`), and `RecoveryState` (`PrimaryDisplayWasChanged`, `OriginalPrimaryDisplayDeviceName`, `HdrWasChanged`, `OriginalHdrEnabled`, `HdrDisplayDeviceName`, `AudioDeviceWasChanged`, `OriginalAudioDeviceId`).
  - Update `INativeEngineService`, `NativeEngineService`, and `MemoryMappedIpcStore.WriteHostConfig` (write offset `204` inside odd/even `ConfigSequence` seqlock), and update existing test fakes implementing `INativeEngineService` with matching default parameter.

- [ ] **Step 4: Verify GREEN**
  - Run: `cmake --build build-native-tests --target frame_pacer_tests && timeout 10 ctest --test-dir build-native-tests --output-on-failure && dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: `ctest` `1/1` pass and `0 Warning(s), 0 Error(s)`.

- [ ] **Step 5: Commit**
  - `git commit -m "feat: extend 256-byte IPC contract and models for Couch PC Phase 2"`

---

### Task 2: Native Overlay Chord Matcher & PlayStation/Xbox Prompts

**Files:**
- Modify: `native/ConsoleModePro.Hook/src/ipc_client.h`
- Modify: `native/ConsoleModePro.Hook/src/ipc_client.cpp`
- Modify: `native/ConsoleModePro.Hook/src/hook_runtime.h`
- Modify: `native/ConsoleModePro.Hook/src/hook_runtime.cpp`
- Modify: `native/ConsoleModePro.Hook/include/consolemode/overlay_state.h`
- Modify: `native/ConsoleModePro.Hook/src/overlay_state.cpp`
- Modify: `native/ConsoleModePro.Hook/src/overlay_renderer.cpp`
- Test: `native/tests/frame_pacer_tests.cpp`

**Interfaces:**
- Consumes: `ipc::FlagPlayStationGlyphs`, `ipc::OverlayChordPreset`, offset `204` `overlay_chord_preset` from Task 1.
- Produces:
  - `bool MatchOverlayChord(uint32_t preset, uint16_t buttons, uint8_t left_trigger, uint8_t right_trigger)`
  - `const char* OverlayChordLabel(uint32_t preset, bool playstation_glyphs)`
  - `hook_runtime::OverlayChordPreset() -> uint32_t`, `hook_runtime::UsePlayStationGlyphs() -> bool`

- [ ] **Step 1: Write failing native tests in `frame_pacer_tests.cpp` (`TestOverlayChordsAndGlyphLabels`)**
  - Test all 5 presets (`Default`, `BumperBack`, `BumperStart`, `TriggerBack`, `GuideConfirm`), including `TriggerBack` returning `false` at `left_trigger = 127, right_trigger = 128` and `true` at `left_trigger = 128, right_trigger = 128` with `kGamepadBack` (Review Focus #5).
  - Test `Default` accepts both `Guide+A` and `LB+RB+Back`, rejects `LB+RB+Start`.
  - Test `OverlayChordLabel` returns Xbox labels (`LB+RB+Back`, `LB+RB+Start`, `LT+RT+Back`, `Guide+A`) vs PlayStation labels (`L1+R1+Create`, `L1+R1+Options`, `L2+R2+Create`, `PS+Cross`).

- [ ] **Step 2: Run native tests to confirm RED**
  - Run: `cmake --build build-native-tests --target frame_pacer_tests`
  - Expected: compile error on missing `MatchOverlayChord` / `OverlayChordLabel`.

- [ ] **Step 3: Implement chord matcher, IPC seqlock read, `hook_runtime` getters, and `overlay_renderer.cpp` integration**
  - Read `overlay_chord_preset` inside `ipc_client.cpp`'s `config_sequence` seqlock; store atomics in `hook_runtime.cpp` (`OverlayChordPreset()`, `UsePlayStationGlyphs()`).
  - Implement `MatchOverlayChord` and `OverlayChordLabel` in `overlay_state.h/.cpp` using constants `kGamepadGuide = 0x0400`, `kGamepadA = 0x1000`, `kGamepadLB = 0x0100`, `kGamepadRB = 0x0200`, `kGamepadBack = 0x0020`, `kGamepadStart = 0x0010`, `kTriggerThreshold = 128`.
  - In `overlay_renderer.cpp`: pass `buttons`, `left_trigger`, `right_trigger` into `MatchOverlayChord` inside `PollControllerChord()`; display active chord label and `Cross`/`Circle` vs `A`/`B` hints in the quick-menu title bar/footer.

- [ ] **Step 4: Verify GREEN**
  - Run: `cmake --build build-native-tests --target frame_pacer_tests && timeout 10 ctest --test-dir build-native-tests --output-on-failure`
  - Expected: `1/1` pass.

- [ ] **Step 5: Commit**
  - `git commit -m "feat(overlay): support custom controller chords and PlayStation glyphs"`

---

### Task 3: Multi-Display, Windows HDR & Audio Endpoint Services

**Files:**
- Modify: `src/ConsoleModePro/Services/Interfaces/IDisplayService.cs`
- Modify: `src/ConsoleModePro/Services/DisplayService.cs`
- Create: `src/ConsoleModePro/Services/Interfaces/IAudioEndpointService.cs`
- Create: `src/ConsoleModePro/Services/WindowsAudioEndpointService.cs`
- Create: `src/ConsoleModePro.Tests/CouchPcTests.cs`

**Interfaces:**
- Consumes: `DisplayInfo`, `AudioEndpointInfo`, `DisplayCapabilities` from Task 1.
- Produces:
  - `IDisplayService` default-safe extensions:
    - `IReadOnlyList<DisplayInfo> GetAvailableDisplays() => [];`
    - `DisplayCapabilities GetDisplayCapabilities(string? deviceName) => GetPrimaryDisplayCapabilities();`
    - `bool SetRefreshRate(string? deviceName, int refreshRateHz) => SetRefreshRate(refreshRateHz);`
    - `bool SetPrimaryDisplay(string deviceName) => false;`
    - `bool? GetHdrEnabled(string? deviceName) => null;`
    - `bool SetHdrEnabled(string? deviceName, bool enabled) => false;`
  - `IAudioEndpointService`: `GetOutputDevices()`, `GetDefaultOutputDeviceId()`, `SetDefaultOutputDevice(string deviceId)`.
  - Pure testable helper `DisplayPositionPlanner.ComputePrimaryShift(IReadOnlyList<DisplayPosition> displays, string targetDeviceName)` returning shifted `(X, Y)` coordinates anchored so target is `(0, 0)`.

- [ ] **Step 1: Write failing tests in `CouchPcTests.cs`**
  - Test `DisplayPositionPlanner.ComputePrimaryShift` shifts a secondary display at `(1920, 0)` to `(0, 0)` and primary `(0, 0)` to `(-1920, 0)`, and returns no-op if target is already `(0, 0)` or missing.
  - Test `IDisplayService` default interface methods keep legacy fakes safe.

- [ ] **Step 2: Build tests to confirm RED**
  - Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: compile error on missing `DisplayPositionPlanner` / `IAudioEndpointService`.

- [ ] **Step 3: Implement `IDisplayService`, `DisplayService` (multi-display, `CDS_SET_PRIMARY`, `DisplayConfig` HDR `type = 9` / `type = 10`), `IAudioEndpointService`, and `WindowsAudioEndpointService`**
  - Keep Win32 `DisplayConfig` structs properly aligned (`Pack = 0`/exact SDK offsets: `DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9`, `SET_ADVANCED_COLOR_STATE = 10`, `GET_TARGET_NAME = 2`, `GET_SOURCE_NAME = 1`).
  - Use `DisplayPositionPlanner` inside `DisplayService.SetPrimaryDisplay` (`CDS_UPDATEREGISTRY | CDS_NORESET` + final commit `ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero)`).
  - In `WindowsAudioEndpointService`, enumerate active playback devices via `IMMDeviceEnumerator` (`BCDE0395-E52F-467C-8E3D-C4579291692E`) and switch `eConsole`/`eMultimedia`/`eCommunications` via `IPolicyConfig` (`CLSID 870AF99C-171D-4F9E-AF0D-E63DF40C2BC9`, `IID F8679F50-850A-41CF-9C72-430F290290C8`) with exact stub vtable slot ordering and `try/catch` + `Marshal.ReleaseComObject` cleanup.

- [ ] **Step 4: Verify GREEN**
  - Run: `dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: `0 Warning(s), 0 Error(s)`.

- [ ] **Step 5: Commit**
  - `git commit -m "feat: add multi-display, Windows HDR, and Core Audio endpoint services"`

---

### Task 4: `SessionOrchestrator` Pre-Launch Staging, Reverse Restore & Crash Recovery

**Files:**
- Modify: `src/ConsoleModePro/Services/SessionOrchestrator.cs`
- Test: `src/ConsoleModePro.Tests/SessionOrchestratorTests.cs`

**Interfaces:**
- Consumes: `IDisplayService` extensions, `IAudioEndpointService` (Task 3), `RecoveryState`/`GameProfile`/`GlobalSettings` extensions (Task 1).
- Produces: optional constructor param `IAudioEndpointService? audioService = null`; `ApplySessionEnvironment` / `RestoreSessionEnvironment` internal lifecycle; `_environmentPreparedForExe` idempotency guard for `LaunchAndActivateAsync` vs `OnWatchedProcessStarted`.

- [ ] **Step 1: Write failing orchestrator tests in `SessionOrchestratorTests.cs`**
  - **Review Focus #1:** Disconnected `TargetDisplayDeviceName = @"\\.\DISPLAY2"` falls back to primary without calling `SetPrimaryDisplay`.
  - **Review Focus #2:** `LaunchAndActivateAsync` stages primary switch + Hz + HDR + audio *before* `launcher.Launch`; when `Launch` returns failure, rolls back in reverse order (`Audio -> HDR -> VRR -> Hz -> Primary`) and clears `RecoveryState`.
  - **Review Focus #3:** `ActivateProfile` rolls back all staged hardware changes immediately and clears `RecoveryState` when `AttachAndConfigure` fails.
  - **Review Focus #4:** `HdrMode = ForceOn` on SDR monitor (`GetHdrEnabled` returns `null`) skips `SetHdrEnabled` and leaves `HdrWasChanged = false`.
  - **Crash recovery across reboot:** `RecoverIfNeeded` restores Audio, HDR, and VRR even on a previous OS boot, while skipping Hz and Primary Display restore on a previous OS boot.
  - **Live global update:** `RefreshActiveGlobalSettings()` forwards `FlagPlayStationGlyphs` and `OverlayChordPreset` immediately.

- [ ] **Step 2: Build tests to confirm RED**
  - Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: compile error on missing `audioService` param / `OverlayChordPreset` tracking.

- [ ] **Step 3: Implement staging, rollback, recovery, and glyph/chord flags in `SessionOrchestrator.cs`**
  - Follow exact apply order (`Primary -> Hz -> VRR -> HDR -> Audio -> AttachAndConfigure`) and exact reverse restore order (`ClearActiveConfig -> Audio -> HDR -> VRR -> Hz -> Primary -> ClearRecoveryState`).
  - Persist `RecoveryState` atomically before each hardware mutation.
  - Ensure `LaunchAndActivateAsync` calls `ApplySessionEnvironment` before `launcher.Launch(profile)`, sets `_environmentPreparedForExe`, rolls back on launch failure/timeout/cancel, and `ActivateProfile` skips re-applying when already staged for that exe.

- [ ] **Step 4: Verify GREEN**
  - Run: `dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: `0 Warning(s), 0 Error(s)`.

- [ ] **Step 5: Commit**
  - `git commit -m "feat: stage display/HDR/audio before launch with atomic rollback and recovery"`

---

### Task 5: Controller Input Service & Glyph Formatter

**Files:**
- Create: `src/ConsoleModePro/Services/Interfaces/IGamepadInputService.cs`
- Create: `src/ConsoleModePro/Services/XInputGamepadInputService.cs`
- Create: `src/ConsoleModePro/UI/ControllerGlyphFormatter.cs`
- Test: `src/ConsoleModePro.Tests/CouchPcTests.cs`

**Interfaces:**
- Consumes: `ControllerGlyphStyle`, `OverlayChordPreset` (Task 1).
- Produces:
  - `GamepadAction` enum (`MoveUp`, `MoveDown`, `MoveLeft`, `MoveRight`, `Confirm`, `Back`, `PrevSection`, `NextSection`, `LaunchSelected`)
  - `IGamepadInputService : IDisposable` (`event EventHandler<GamepadAction>? ActionTriggered;`, `void SetEnabled(bool enabled);`)
  - `GamepadButtonMapper` (pure edge + stick deadzone `16384` + `400 ms` initial repeat / `140 ms` repeat interval)
  - `XInputGamepadInputService` (dynamic `NativeLibrary.TryLoad` of `xinput1_4.dll` / `xinput9_1_0.dll` / `xinput1_3.dll`, 2.5s disconnected-slot backoff, ~60 Hz `DispatcherTimer` polling only while enabled)
  - `ControllerGlyphFormatter` (`FormatHintBar(ControllerGlyphStyle, OverlayChordPreset)`, `FormatChordPreset(OverlayChordPreset, ControllerGlyphStyle)`, `FormatButton(string role, ControllerGlyphStyle)`)

- [ ] **Step 1: Write failing tests in `CouchPcTests.cs`**
  - `GamepadButtonMapper` edge triggers for `A`/`B`/`LB`/`RB`/`Y` (no duplicate events while held).
  - Left stick deadzone (`16383` ignored, `16384` triggers `MoveUp`/`MoveDown`/`MoveLeft`/`MoveRight`) + `400 ms` initial repeat / `140 ms` repeat cadence.
  - `ControllerGlyphFormatter` produces exact Xbox vs PlayStation labels for hint bar and all 5 chord presets.

- [ ] **Step 2: Build tests to confirm RED**
  - Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: compile error on missing `GamepadButtonMapper` / `ControllerGlyphFormatter`.

- [ ] **Step 3: Implement `IGamepadInputService`, `GamepadButtonMapper`, `XInputGamepadInputService`, and `ControllerGlyphFormatter`**

- [ ] **Step 4: Verify GREEN**
  - Run: `dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: `0 Warning(s), 0 Error(s)`.

- [ ] **Step 5: Commit**
  - `git commit -m "feat: add XInput desktop navigation service and Xbox/PlayStation glyph formatter"`

---

### Task 6: WPF UI — Display/HDR/Audio Controls, Glyph/Chord Settings, Controller Navigation & Hint Bar

**Files:**
- Modify: `src/ConsoleModePro/App.xaml.cs`
- Modify: `src/ConsoleModePro/UI/MainWindow.xaml`
- Modify: `src/ConsoleModePro/UI/MainWindow.xaml.cs`
- Test: `src/ConsoleModePro.Tests/ControlCenterTests.cs`

**Interfaces:**
- Consumes: `IDisplayService` extensions, `IAudioEndpointService`, `IGamepadInputService`, `ControllerGlyphFormatter` from Tasks 3–5.
- Produces: complete Phase 2 desktop UI wired cleanly with optional `IAudioEndpointService?` and `IGamepadInputService?` params on `MainWindow` constructor.

- [ ] **Step 1: Add UI helper test in `ControlCenterTests.cs`**
  - Test `MainWindow.ShouldProcessGamepadInput(bool isVisible, bool isActive, bool isMinimized)` returns `true` only when `isVisible && isActive && !isMinimized` (Review Focus #5).
  - Test display combo formatting helper (`Primary Display (Default)` and HDR badge).

- [ ] **Step 2: Build tests to confirm RED**
  - Run: `dotnet build src/ConsoleModePro.Tests -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: compile error on missing `ShouldProcessGamepadInput`.

- [ ] **Step 3: Wire `App.xaml.cs`, `MainWindow.xaml`, and `MainWindow.xaml.cs`**
  - Keep all explicit WPF `CS0104` aliases (`Application`, `MessageBox`, `Brush`, `OpenFileDialog`) and WinForms isolation in `TrayManager.cs`.
  - Add Profile Editor controls (`TargetDisplayCombo`, `MakePrimaryDisplayCheck`, `HdrModeCombo`, `TargetAudioCombo` + `"Applies on next launch"` note).
  - Add App Settings controls (`ControllerGlyphsCombo`, `OverlayChordCombo` with dynamic Xbox/PS labels).
  - Add compact bottom **Controller Hint Bar** (`ControllerHintBarText`) in `MainWindow.xaml` root grid.
  - Wire `HandleGamepadAction(GamepadAction)` gated on `ShouldProcessGamepadInput(IsVisible, IsActive, WindowState == WindowState.Minimized)` and enable/disable `_gamepadService` on `Activated`/`Deactivated`/`StateChanged`/`IsVisibleChanged`/`Closed`.
  - Inject `WindowsAudioEndpointService` and `XInputGamepadInputService` in `App.xaml.cs`.

- [ ] **Step 4: Verify GREEN**
  - Run: `cmake --build build-native-tests --target frame_pacer_tests && timeout 10 ctest --test-dir build-native-tests --output-on-failure && dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal`
  - Expected: `1/1` pass and `0 Warning(s), 0 Error(s)`.

- [ ] **Step 5: Commit**
  - `git commit -m "feat(ui): add Couch PC display/HDR/audio controls, glyphs, and controller navigation"`

---

### Task 7: Final Whole-Branch Review, Fix Pass, PR & Windows CI Verification

- [ ] **Step 1:** Dispatch **one** fresh `research` subagent to review `git diff main..HEAD` against the spec, `AGENTS.md`, all 5 Review Focus items, and Windows-only Win32/COM/XInput/C++20 correctness (`DisplayConfig` struct sizes/packing, `IPolicyConfig` vtable order, `ReleaseComObject` lifetimes, `NativeLibrary.TryLoad` cleanup, `overlay_renderer.cpp` MSVC compilation).
- [ ] **Step 2:** Fix all **Critical** and **Important** findings in one TDD pass, run full `ctest` + `dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true`, and commit.
- [ ] **Step 3:** Push `feat/couch-pc-experience`, open PR against `main`, watch `windows-build-and-test` + `linux-native-pacer-tests` until both pass (fixing any MSVC or xUnit issue if CI catches one), and present the PR link + passing CI summary to the user.
