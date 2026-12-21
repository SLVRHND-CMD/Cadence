# Cadence Phase 2 — Couch PC Experience Design Spec

**Date:** 2026-12-20  
**Execution Strategy:** Inline (single-session)  
**Status:** Approved by user

---

## Intent & Why

Phase 1 delivered console-grade 30/40/Custom FPS motion and VRR frame pacing (merged via PRs #14 and #15). Phase 2 makes Cadence feel like a true living-room / couch PC console launcher and session manager across three pillars:

1. **Multi-Monitor / TV & Audio Output Targeting** — let each game profile target a specific monitor/TV (and optionally switch it to the Windows primary display so games launch directly on it) plus a specific Windows audio output endpoint, restoring everything on exit or crash.
2. **Per-Game Windows HDR Auto-Toggle** — let each game profile request `Unchanged`, `ForceOn`, or `ForceOff` for Windows HDR on the target display, safely skipped on SDR panels and restored on exit or crash.
3. **Controller-First Desktop UI, PlayStation Glyphs & Custom Overlay Chord** — add XInput navigation and a dynamic button-hint bar to `MainWindow`, add a global Xbox vs. PlayStation (DualSense) glyph setting, and allow remapping the in-game overlay toggle chord (`Guide+A` / `LB+RB+Back` / `LB+RB+Start` / `LT+RT+Back` / `Default`) synced over the existing 256-byte IPC block.

**Single-Monitor 1080p SDR Default Guarantee:** All new per-profile targeting fields default to no-op (`TargetDisplayDeviceName = ""` = Primary, `MakeTargetDisplayPrimary = false`, `HdrMode = ProfileHdrMode.Unchanged`, `TargetAudioDeviceId = ""` = System Default), so single-monitor 1080p SDR setups see zero unwanted display, HDR, or audio changes while immediately gaining controller-first navigation, PlayStation/Xbox glyphs, and custom overlay chords.

---

## Goals, Non-Goals & Anti-Goals

### Goals
- Enumerate active Windows displays (`DisplayInfo`) with friendly names, primary status, resolution, current/supported refresh rates, and HDR capability/state (`DisplayConfig`).
- Allow per-profile targeting of a specific display (`TargetDisplayDeviceName`), optional primary-display promotion (`MakeTargetDisplayPrimary`), per-display HDR mode (`ProfileHdrMode`), and default audio output device (`TargetAudioDeviceId`).
- Extend `RecoveryState` so primary display, refresh rate, VRR, HDR state, and default audio endpoint are persisted atomically before mutating hardware state and restored in reverse order on `Deactivate()` or crash recovery.
- Add `ControllerGlyphStyle` (`Xbox`, `PlayStation`) and `OverlayChordPreset` (`Default`, `BumperBack`, `BumperStart`, `TriggerBack`, `GuideConfirm`) to `GlobalSettings`, with full desktop XInput navigation in `MainWindow` (active only while `MainWindow` is visible and focused) plus a bottom dynamic Controller Hint Bar.
- Sync `FlagPlayStationGlyphs` (`1u << 8`) and `overlay_chord_preset` (byte offset `204`) to `ConsoleModePro.Hook.x64.dll` inside the existing 256-byte `IpcBlock` / `NativeIpcBlock` so `overlay_renderer.cpp` honors custom chords (including `LT`/`RT` analog triggers) and displays Xbox or PlayStation prompts.

### Non-Goals
- No SignPath code signing or WinGet/Scoop packaging.
- No non-Steam storefront auto-discovery (Epic, GOG, Game Pass, Playnite — deferred to Phase 3).
- No Stability Guard step-back-up Auto-Tier hysteresis or HTML session reports (deferred to Phase 3).
- No remote JSON manifest for OptiScaler/FSR 4 downloads (deferred to Phase 3).
- No dedicated `45 FPS` preset button in the UI (user explicitly opted to keep `45 FPS` as Custom).
- No raw DualSense HID driver, haptics, adaptive triggers, or LED control — rely on standard XInput (native, Steam Input, or DS4Windows) for zero extra native dependencies.

### Anti-Goals
- Never break the 256-byte binary IPC layout (`sizeof == 256`, `Pack = 8`, Magic `0x434D5031`, Version `1`).
- Never mutate live monitor primary status, refresh rate, HDR, or Windows audio endpoints during automated builds or tests (all hardware services must be mocked behind interfaces).
- Never leave a secondary TV stuck as primary or HDR/audio stuck in a modified state after a game crash or unexpected exit.
- Never intercept controller input when `MainWindow` is minimized, hidden to tray, or unfocused (so the launcher never interferes with a running game).
- Never introduce WinForms outside `src/ConsoleModePro/UI/TrayManager.cs` or omit explicit WPF `CS0104` aliases in `.xaml.cs` files.

---

## Constraints

- `.NET 10` (`net10.0-windows`, x64) for WPF app; **C++20** (MSVC x64) for `ConsoleModePro.Hook.x64.dll`.
- Keep `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h` and `src/ConsoleModePro/Services/NativeIpcProtocol.cs` strictly binary-compatible.
- Enforce the protected executable blocklist across injection, `ProcessWatcher`, and UI dialogs.
- Automated tests in `src/ConsoleModePro.Tests` must mock `IDisplayService`, `IAudioEndpointService`, `IGamepadInputService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
- Linux devbox runs `frame_pacer_tests` (`ctest`) and `dotnet build -p:EnableWindowsTargeting=true`; Windows MSVC DLL compilation and `.NET 10` xUnit runtime execution are verified via GitHub Actions CI (`windows-build-and-test`).

---

## Approaches Considered

| Approach | Description | Trade-offs | Decision |
| --- | --- | --- | --- |
| **Approach A (Selected)** | Complete Phase 2 in one cohesive spec: Multi-Monitor/TV + Audio switching + Windows HDR auto-toggle + Controller-first WPF UI + PlayStation/Xbox glyphs & custom overlay chord synced via IPC. | Touches both C# services/UI and a small slice of the C++ hook (`ipc_protocol.h`, `ipc_client`, `hook_runtime`, `overlay_renderer.cpp`), all covered by unit tests and Windows CI. | **Selected** |
| **Approach B** | C#-only implementation (skip native overlay glyph/chord IPC changes). | Avoids C++ changes, but leaves the in-game overlay stuck on hardcoded Xbox prompts and fixed chords. | Rejected |
| **Approach C** | Same scope as Approach A split into two sequential PRs (Controller/Glyphs first, Display/Audio/HDR second). | Smaller PRs, but duplicates coordination and design review overhead. | Rejected |

---

## Technical Design

### 1. Binary-Compatible 256-Byte IPC Extensions
Files:
- `native/ConsoleModePro.Hook/include/consolemode/ipc_protocol.h`
- `src/ConsoleModePro/Services/NativeIpcProtocol.cs`
- `src/ConsoleModePro/Services/NativeEngineService.cs` (`KnownFeatureFlagsMask` + `WriteHostConfig` seqlock)

Keep `kIpcMagic = 0x434D5031`, `kIpcVersion = 1`, `sizeof(IpcBlock) == 256`, `Pack = 8`, and all offsets `0..203` unchanged.

- **New `FeatureFlags` / `NativeFeatureFlags` bit:**
  - `FlagPlayStationGlyphs = 1u << 8`
- **New `OverlayChordPreset` enum (shared numeric values):**
  - `Default = 0` (`Guide+A` **or** `LB+RB+Back` — preserves existing behavior)
  - `BumperBack = 1` (`LB+RB+Back` / `L1+R1+Create`)
  - `BumperStart = 2` (`LB+RB+Start` / `L1+R1+Options`)
  - `TriggerBack = 3` (`LT+RT+Back` / `L2+R2+Create`, analog trigger threshold `>= 128`)
  - `GuideConfirm = 4` (`Guide+A` / `PS+Cross`)
- **New field carved from `reserved[52]` at offset `204` (leaving `reserved[48]` at offset `208`):**

| Offset | Type | Field | Writer | Meaning |
| --- | --- | --- | --- | --- |
| `204` | `uint32_t` | `overlay_chord_preset` | Host (inside odd/even `ConfigSequence` seqlock) | `OverlayChordPreset` (`0..4`) |
| `208` | `uint8_t[48]` | `reserved` | — | Reserved for future phases |

Add matching `static_assert` checks in `ipc_protocol.h`, `NativeIpcProtocolTests.cs` offset/size checks, and include `FlagPlayStationGlyphs` in `KnownFeatureFlagsMask`.

---

### 2. Models & Config Extensions
Files:
- `src/ConsoleModePro/Models/DisplayCapabilities.cs`
- `src/ConsoleModePro/Models/GameProfile.cs`
- `src/ConsoleModePro/Models/AppConfig.cs`
- `src/ConsoleModePro/Models/CouchPcModels.cs` (new)

- **Enums & records (`CouchPcModels.cs`):**
  - `public enum ProfileHdrMode { Unchanged = 0, ForceOn = 1, ForceOff = 2 }`
  - `public enum ControllerGlyphStyle { Xbox = 0, PlayStation = 1 }`
  - `public enum OverlayChordPreset : uint { Default = 0, BumperBack = 1, BumperStart = 2, TriggerBack = 3, GuideConfirm = 4 }`
  - `public sealed record DisplayInfo(string DeviceName, string FriendlyName, bool IsPrimary, int Width, int Height, int CurrentRefreshRateHz, bool HdrSupported, bool HdrEnabled);`
  - `public sealed record AudioEndpointInfo(string Id, string FriendlyName, bool IsDefault);`
- **`GameProfile` (cloned in `Clone()`, backward-compatible defaults):**
  - `public string TargetDisplayDeviceName { get; set; } = string.Empty;` (`""` = current primary display)
  - `public bool MakeTargetDisplayPrimary { get; set; } = false;`
  - `public ProfileHdrMode HdrMode { get; set; } = ProfileHdrMode.Unchanged;`
  - `public string TargetAudioDeviceId { get; set; } = string.Empty;` (`""` = keep current default output)
- **`GlobalSettings`:**
  - `public ControllerGlyphStyle ControllerGlyphs { get; set; } = ControllerGlyphStyle.Xbox;`
  - `public OverlayChordPreset OverlayChordPreset { get; set; } = OverlayChordPreset.Default;`
- **`RecoveryState` (atomic persistence):**
  - `public bool PrimaryDisplayWasChanged { get; set; }`
  - `public string? OriginalPrimaryDisplayDeviceName { get; set; }`
  - `public bool HdrWasChanged { get; set; }`
  - `public bool OriginalHdrEnabled { get; set; }`
  - `public string? HdrDisplayDeviceName { get; set; }`
  - `public bool AudioDeviceWasChanged { get; set; }`
  - `public string? OriginalAudioDeviceId { get; set; }`

---

### 3. Multi-Display & Windows HDR (`IDisplayService` / `DisplayService`)
Files:
- `src/ConsoleModePro/Services/Interfaces/IDisplayService.cs`
- `src/ConsoleModePro/Services/DisplayService.cs`

Extend `IDisplayService` with default interface implementations (keeping existing minimal fakes compiling cleanly while real implementations and Phase 2 tests override them explicitly):
- `IReadOnlyList<DisplayInfo> GetAvailableDisplays() => [];`
- `DisplayCapabilities GetDisplayCapabilities(string? deviceName) => GetPrimaryDisplayCapabilities();`
- `bool SetRefreshRate(string? deviceName, int refreshRateHz) => SetRefreshRate(refreshRateHz);`
- `bool SetPrimaryDisplay(string deviceName) => false;`
- `bool? GetHdrEnabled(string? deviceName) => null;`
- `bool SetHdrEnabled(string? deviceName, bool enabled) => false;`

`DisplayService` implementation details:
- **Enumeration:** Use `EnumDisplayDevicesW` (`DISPLAY_DEVICE_ACTIVE`) combined with `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` source/target friendly names (`DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME` for `monitorFriendlyDeviceName`, falling back to `DeviceString` / `DeviceName`), current `DEVMODEW` resolution/Hz, and HDR query.
- **Per-display refresh rate:** Reuse existing `ChangeDisplaySettingsExW(targetDevice, ref mode, ...)` with `CDS_TEST` validation before apply and post-apply readback. Passing `null`/`""` continues to resolve the current primary display.
- **Primary display switching (`SetPrimaryDisplay`):**
  1. Look up all active display positions via `EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS)`.
  2. Bail out returning `true` if `deviceName` is already at `(0, 0)` / primary.
  3. Compute delta `(-targetX, -targetY)` and stage every active display with `CDS_UPDATEREGISTRY | CDS_NORESET` (setting `CDS_SET_PRIMARY` on the target display and shifting all other displays' `dmPosition` by the delta so relative monitor layout is preserved).
  4. Commit atomically with `ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero)`.
- **Windows HDR query/toggle:**
  - Locate the matching active `DISPLAYCONFIG_PATH_INFO` by comparing `DISPLAYCONFIG_SOURCE_DEVICE_NAME.viewGdiDeviceName` against `deviceName` (case-insensitive).
  - Query via `DisplayConfigGetDeviceInfo` with `DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO` (`type = 9`). Return `null` if unsupported (`(value & 0x1) == 0` = `!advancedColorSupported`). Return `(value & 0x2) != 0` (`advancedColorEnabled`).
  - Toggle via `DisplayConfigSetDeviceInfo` with `DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE` (`type = 10`, bit `0` = `enableAdvancedColor`). Verify via readback. If the panel is SDR or Windows returns non-zero, log a warning and return `false` without aborting game launch.

---

### 4. Audio Endpoint Switching (`IAudioEndpointService` / `WindowsAudioEndpointService`)
Files:
- `src/ConsoleModePro/Services/Interfaces/IAudioEndpointService.cs` (new)
- `src/ConsoleModePro/Services/WindowsAudioEndpointService.cs` (new)

Interface:
- `IReadOnlyList<AudioEndpointInfo> GetOutputDevices();`
- `string? GetDefaultOutputDeviceId();`
- `bool SetDefaultOutputDevice(string deviceId);`

Implementation:
- Uses Windows Core Audio COM (`IMMDeviceEnumerator` CLSID `BCDE0395-E52F-467C-8E3D-C4579291692E`, `eRender`, `DEVICE_STATE_ACTIVE`, `PKEY_Device_FriendlyName`) to enumerate playback devices and identify the current default (`eConsole`).
- Uses `IPolicyConfig` (`CLSID 870AF99C-171D-4F9E-AF0D-E63DF40C2BC9`, `IID F8679F50-850A-41CF-9C72-430F290290C8`) `SetDefaultEndpoint(deviceId, role)` for `eConsole` (`0`), `eMultimedia` (`1`), and `eCommunications` (`2`) — with COM vtable ordering verified against Windows 10/11 Core Audio headers (only `GetMixFormat`..`SetDefaultEndpoint` slots needed; declare exact stub slots in order).
- Wraps COM calls in `try/catch` (returning empty list / `null` / `false` gracefully with warning log if COM or `IPolicyConfig` is unavailable on a given OS build). Always calls `Marshal.ReleaseComObject` in `finally`.

---

### 5. `SessionOrchestrator` Apply, Restore & Crash Recovery Order
Files:
- `src/ConsoleModePro/Services/SessionOrchestrator.cs`
- `src/ConsoleModePro/App.xaml.cs` (inject `WindowsAudioEndpointService` into `SessionOrchestrator`)

Optional constructor parameter: `IAudioEndpointService? audioService = null` (keeps existing tests compiling without changes).

**Apply order (shared `ApplySessionEnvironment` helper + `AttachAndConfigure`):**
1. Resolve `targetDisplay = string.IsNullOrWhiteSpace(profile.TargetDisplayDeviceName) ? primaryCaps.DeviceName : profile.TargetDisplayDeviceName`.
   - Check `GetAvailableDisplays()` when a non-empty `TargetDisplayDeviceName` is configured; if that display is currently disconnected, log a warning and fall back to the primary display.
2. Read capabilities on `targetDisplay` via `GetDisplayCapabilities(targetDisplay)` and check `IsModeSupported`.
3. Capture original state before mutating anything (`originalPrimaryDisplay`, `originalHz` on `targetDisplay`, `originalVrr`, `originalHdr` on `targetDisplay`, `originalAudioId`).
4. **If `profile.MakeTargetDisplayPrimary` and target is not already primary:** persist `RecoveryState` first, call `SetPrimaryDisplay(targetDisplay)`, track `PrimaryDisplayWasChanged = true`.
5. **Refresh rate** on `targetDisplay` (via `SetRefreshRate(targetDisplay, targetHz.Value)`), persisting `RecoveryState` (`RefreshRateWasChanged` + `DisplayDeviceName = targetDisplay`).
6. **VRR** (via `_vrrProvider.TrySetVrrEnabled`), persisting `RecoveryState` (`VrrWasChanged`).
7. **HDR:** If `profile.HdrMode is ForceOn or ForceOff`, call `GetHdrEnabled(targetDisplay)`. If supported (`is bool currentHdr`) and `currentHdr != desiredHdr`, persist `RecoveryState` and call `SetHdrEnabled(targetDisplay, desiredHdr)`, tracking `HdrWasChanged`, `OriginalHdrEnabled`, `HdrDisplayDeviceName`.
8. **Audio Output:** If `!string.IsNullOrWhiteSpace(profile.TargetAudioDeviceId)` and `_audioService` is present, verify `deviceId` exists in `GetOutputDevices()` and differs from `GetDefaultOutputDeviceId()`; persist `RecoveryState` and call `SetDefaultOutputDevice(profile.TargetAudioDeviceId)`, tracking `AudioDeviceWasChanged`, `OriginalAudioDeviceId`.
9. **Native hook attach** with `flags` (including `FlagPlayStationGlyphs` when `global.ControllerGlyphs == ControllerGlyphStyle.PlayStation`) and `overlayChordPreset = global.OverlayChordPreset`.

**Builder-check resolutions (engineering calls):**
- **Pre-launch environment staging in `LaunchAndActivateAsync`:** When Cadence launches a game, it applies steps 1–8 (`ApplySessionEnvironment`) *before* calling `launcher.Launch(profile)` so the game initializes on the target TV, sees HDR at startup, and binds to the target audio output. If `launcher.Launch` fails, times out (90s), or is cancelled, Cadence immediately restores the staged environment in reverse order and clears `RecoveryState`. When `ActivateProfile` subsequently attaches after the process appears, it skips re-applying already-staged environment state. (An idempotency flag `_environmentPreparedForExe` prevents `OnWatchedProcessStarted` auto-apply from racing or double-applying while a launch is in flight.)
- **Rollback on `AttachAndConfigure` failure (step 9):** If `AttachAndConfigure` fails after steps 4–8 mutated display/VRR/HDR/audio, `ActivateProfile` immediately executes the same reverse rollback sequence as `Deactivate()`, clears `RecoveryState`, and returns `State = Idle` so the TV, HDR, or audio device are never stranded.
- **Mid-session profile vs. global edits:** Changing `TargetDisplayDeviceName`, `MakeTargetDisplayPrimary`, `HdrMode`, or `TargetAudioDeviceId` on an already-active profile saves to config and **applies on the next session** (avoiding disruptive live primary-display/HDR/audio switches mid-game and keeping `RecoveryState` simple; show a brief `"Applies on next launch"` note under those profile controls). Changing `GlobalSettings.ControllerGlyphs` or `OverlayChordPreset` updates the live session immediately via `RefreshActiveGlobalSettings()` (updating `FlagPlayStationGlyphs` and `overlay_chord_preset` inside the `ConfigSequence` seqlock).

**Reverse restore order in `Deactivate()`, rollback, and crash recovery (`RecoverIfNeeded()`):**
1. Clear native hook config (`ClearActiveConfig()`).
2. Restore default audio endpoint if `AudioDeviceWasChanged` (even across reboots, since default audio device persists in Windows).
3. Restore HDR state on `HdrDisplayDeviceName` if `HdrWasChanged` (even across reboots, since HDR state persists in Windows).
4. Restore VRR state if `VrrWasChanged` (persists across reboots).
5. Restore refresh rate on `DisplayDeviceName` if `RefreshRateWasChanged` and not from a previous OS boot (matching existing guard).
6. Restore original primary display if `PrimaryDisplayWasChanged` and not from a previous OS boot.
7. Clear `RecoveryState` once restoration completes.

---

### 6. Controller-First Desktop UI & Glyphs
Files:
- `src/ConsoleModePro/Services/Interfaces/IGamepadInputService.cs` (new)
- `src/ConsoleModePro/Services/XInputGamepadInputService.cs` (new)
- `src/ConsoleModePro/UI/ControllerGlyphFormatter.cs` (new)
- `src/ConsoleModePro/UI/MainWindow.xaml`
- `src/ConsoleModePro/UI/MainWindow.xaml.cs`

**`IGamepadInputService` & `XInputGamepadInputService`:**
- Semantic enum:
  `GamepadAction { MoveUp, MoveDown, MoveLeft, MoveRight, Confirm, Back, PrevSection, NextSection, LaunchSelected }`
- Event: `event EventHandler<GamepadAction>? ActionTriggered;`
- Dynamic `xinput1_4.dll` / `xinput9_1_0.dll` / `xinput1_3.dll` loading via `NativeLibrary.TryLoad` (never statically linked), 2.5s backoff on disconnected controller slots, polled at ~60 Hz on a WPF `DispatcherTimer` (or background-safe timer callback invoked on UI thread) **only while active/enabled**.
- Edge detection for buttons (`A`/`Cross` = Confirm, `B`/`Circle` = Back, `LB`/`L1` = PrevSection, `RB`/`R1` = NextSection, `Y`/`Triangle` = LaunchSelected).
- Initial delay (`400 ms`) + repeat rate (`140 ms`) for held D-pad / Left Stick (`|thumb| >= 16384`).
- Pure static helper `GamepadButtonMapper.EvaluateActions(...)` so button/stick decoding and repeat timing are 100% unit-testable without real hardware.

**`ControllerGlyphFormatter`:**
- Maps button roles & `OverlayChordPreset` to display labels for both `Xbox` and `PlayStation`:
  - `Confirm`: `"A"` / `"Cross"`
  - `Back`: `"B"` / `"Circle"`
  - `Launch`: `"Y"` / `"Triangle"`
  - `PrevNextSection`: `"LB / RB"` / `"L1 / R1"`
  - `OverlayChordPreset`:
    - `Default`: `"Guide+A / LB+RB+Back"` | `"PS+Cross / L1+R1+Create"`
    - `BumperBack`: `"LB+RB+Back"` | `"L1+R1+Create"`
    - `BumperStart`: `"LB+RB+Start"` | `"L1+R1+Options"`
    - `TriggerBack`: `"LT+RT+Back"` | `"L2+R2+Create"`
    - `GuideConfirm`: `"Guide+A"` | `"PS+Cross"`

**`MainWindow` UI changes (matching existing Win2000 Dark Edition style):**
- **MainWindow root grid:** Add a compact `RowDefinition Height="Auto"` bottom **Controller Hint Bar** showing dynamic hints (`D-Pad Move • A Select • B Back • LB/RB Pane • Y Launch • Menu: LB+RB+Back`, automatically updating to PlayStation labels when `ControllerGlyphStyle.PlayStation` is selected).
- **Profile Editor (inside Advanced section, right below Display & Timing):**
  - `TargetDisplayCombo` (`Primary Display (Default)` + active displays formatted as `"{FriendlyName} ({W}×{H} @ {Hz}Hz){HDR badge}"`)
  - `MakePrimaryDisplayCheck` (`Set as primary monitor while game runs (great for TVs)`)
  - `HdrModeCombo` (`Unchanged` / `Force On` / `Force Off`)
  - `TargetAudioCombo` (`System Default` + active playback devices)
- **App Settings (lines 753–773):**
  - `ControllerGlyphsCombo` (`Xbox` / `PlayStation (DualSense)`)
  - `OverlayChordCombo` (all 5 `OverlayChordPreset` options with dynamically labeled text)
- **Controller navigation (`HandleGamepadAction` in `MainWindow.xaml.cs`):**
  - Ignored unless `IsVisible && IsActive && WindowState != WindowState.Minimized`.
  - `PrevSection` moves keyboard focus to `ProfilesListBox` (Game List pane); `NextSection` moves focus to the first visible focusable control in the Profile Settings pane.
  - `MoveUp` / `MoveDown`: changes `ProfilesListBox.SelectedIndex` when focused in the Game List, or calls `MoveFocus(TraversalRequest)` within the Settings pane.
  - `MoveLeft` / `MoveRight`: steps `ComboBox.SelectedIndex` or `RadioButton` siblings when focused on one.
  - `Confirm`: toggles `CheckBox`, checks `RadioButton`, clicks `Button`, or moves into Settings when on a game in `ProfilesListBox`.
  - `Back`: returns focus to `ProfilesListBox` (or closes an open modal/dropdown).
  - `LaunchSelected`: calls the existing Launch/Apply action for the selected game profile.

---

### 7. Native Overlay Chord & Glyph Support (`ConsoleModePro.Hook`)
Files:
- `native/ConsoleModePro.Hook/src/ipc_client.h` / `ipc_client.cpp`
- `native/ConsoleModePro.Hook/src/hook_runtime.h` / `hook_runtime.cpp`
- `native/ConsoleModePro.Hook/src/overlay_state.h` / `overlay_state.cpp` (if prompt helper lives there)
- `native/ConsoleModePro.Hook/src/overlay_renderer.cpp`
- `native/tests/frame_pacer_tests.cpp`

- Read `overlay_chord_preset` (offset `204`) inside the `config_sequence` seqlock in `ipc_client.cpp`, and expose `OverlayChordPreset()` and `UsePlayStationGlyphs()` in `hook_runtime`.
- Extract a pure, platform-independent helper `MatchOverlayChord(uint32_t preset, uint16_t buttons, uint8_t left_trigger, uint8_t right_trigger)` (in `overlay_state.h/.cpp` or a small header tested in `frame_pacer_tests.cpp`) so all 5 presets and the `>= 128` trigger threshold are unit-tested on both Linux and Windows:
  - `kGamepadGuide = 0x0400`, `kGamepadA = 0x1000`, `kGamepadLB = 0x0100`, `kGamepadRB = 0x0200`, `kGamepadBack = 0x0020`, `kGamepadStart = 0x0010`, `kTriggerThreshold = 128`.
- Update `PollControllerChord()` in `overlay_renderer.cpp` to pass `state.gamepad.buttons`, `state.gamepad.left_trigger`, `state.gamepad.right_trigger` into `MatchOverlayChord`.
- Update overlay title bar / quick-menu footer strings in `overlay_renderer.cpp` to show the active chord label and Xbox vs. PlayStation glyphs (`L1+R1+Create` / `PS+Cross`, `Cross` Select, `Circle` Close vs. `LB+RB+Back` / `Guide+A`, `A` Select, `B` Close).

---

## What's Left to the Builder
- Exact XAML spacing, margins, and combo-box widths matching `DarkTheme.xaml` (Win2000 Dark Edition).
- Exact `IPolicyConfig` vtable slot stubs (verified against Windows SDK Core Audio interface layout; gracefully no-ops on failure).
- Exact helper method placement between `MainWindow.xaml.cs` and `ControllerGlyphFormatter.cs`.

---

## Verification Strategy
1. **Linux devbox:**
   - `cmake --build build-native-tests --target frame_pacer_tests && timeout 10 ctest --test-dir build-native-tests --output-on-failure` (IPC 256-byte offset `204` `static_assert` + `MatchOverlayChord` tests for all 5 presets & trigger threshold).
   - `dotnet build ConsoleModePro.sln -p:EnableWindowsTargeting=true --nologo -v minimal` (`0 Warning(s), 0 Error(s)`).
2. **GitHub Actions Windows CI (`windows-build-and-test`):**
   - Full MSVC x64 C++20 compilation of `ConsoleModePro.Hook.x64.dll` (verifying `overlay_renderer.cpp` and `ipc_client.cpp`), `ctest`, and `.NET 10` xUnit test execution covering:
     - `NativeIpcProtocolTests` (256-byte struct, offset `204`, `FlagPlayStationGlyphs`).
     - `SessionOrchestratorTests` (display targeting, missing-display fallback, primary switch & restore, HDR ForceOn/ForceOff/SDR-skip & restore, audio switch & restore, reverse teardown & crash recovery across reboot guard).
     - `CouchPcTests` (new: `ControllerGlyphFormatter` Xbox/PlayStation strings, `GamepadButtonMapper` edges/stick deadzone/repeat delay, `DisplayCapabilities`/model cloning).
3. **Manual Windows testing (post-merge / PR artifact):**
   - Single 1080p SDR monitor: confirm defaults produce zero mode/HDR/audio changes.
   - Plugged-in controller: confirm D-pad/stick navigation, `LB`/`RB` pane switch, `A`/`B`/`Y` actions, bottom hint bar updates live when toggling `Xbox` ↔ `PlayStation`, and custom overlay chord opens the in-game quick menu (with matching Xbox/PS glyphs) without stealing input while unfocused/minimized.
   - (Optional on TV/HDR setup): confirm TV targeting, primary switch, HDR toggle, and audio output switching all restore cleanly on game exit.
