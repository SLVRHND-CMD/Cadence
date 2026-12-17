# Changelog

All notable changes to **ConsoleMode Pro** are documented here in plain, gamer-friendly language.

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
