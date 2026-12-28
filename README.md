<div align="center">

<img src="./src/Cadence/Assets/Cadence.png" alt="Cadence Icon" width="84" />

# Cadence

*(formerly ConsoleMode Pro)*

**A console-like frame-pacing and display/VRR orchestrator for single-player Windows PC games.**

[![Status](https://img.shields.io/badge/Status-In%20Active%20Development-F59E0B?style=flat-square)](./docs/research/FRAME_PACING_AUDIT.md)
[![Platform](https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square&logo=windows)](https://dotnet.microsoft.com/)
[![Engine](https://img.shields.io/badge/APIs-DX11%20%7C%20DX12%20%7C%20Vulkan%20%7C%20OpenGL-00599C?style=flat-square)](./native/Cadence.Hook)
[![License](https://img.shields.io/badge/License-MIT-22C58B?style=flat-square)](./LICENSE)

</div>

> [!WARNING]
> **Active Development — Not a Stable Release**  
> Cadence is under **active development** and is **prone to issues, bugs, glitches, and breaking changes**. Features, pacing behavior, and diagnostics are actively being audited and validated on real hardware. Expect rough edges and keep backups of anything important before testing.

> [!CAUTION]
> **Single-Player / Offline Games Only**  
> Cadence injects a native graphics hook to pace frames. **Do not use it with online multiplayer games or games protected by anti-cheat** (Vanguard, Easy Anti-Cheat, BattlEye, Ricochet, etc.). For multiplayer/anti-cheat games, use [**ConsoleMode Lite**](https://github.com/SLVRHND-CMD/ConsoleMode) instead.

---

## How Cadence Is Designed to Work (Target Vision)

Once all planned implementations, refinements, fixes, and polish are complete, **Cadence** is designed to give PC games the smooth, predictable frame delivery and couch-friendly flow of a console—in one standalone dark utility with no RTSS or complex third-party setup:

- **Predictable Console-Like Frame Pacing**  
  Delivers steady, low-jitter frame pacing at **30**, **40**, **45**, **60**, or **Custom (15–360) FPS** across **DirectX 11, DirectX 12, Vulkan, and OpenGL**—coordinating deadline waits, GPU completion sync, and frame presentation to avoid micro-stutter without adding unnecessary input lag.

- **Display, VRR & Living-Room Orchestration**  
  Matches monitor refresh rates on **Fixed-Hz** displays, coordinates **FreeSync / G-Sync** and **LFC** on VRR displays, and optionally switches target monitor, **Windows HDR**, and **audio output** per game when launching—then safely restores your desktop settings in reverse order on exit (or after a crash/reboot).

- **Controller-First Couch Experience**  
  Discovers installed games across **Steam, Epic Games, GOG Galaxy, Xbox / PC Game Pass, and Playnite**, lets you navigate the launcher with Xbox or PlayStation (DualSense) prompts, and provides a lightweight **in-game quick menu** (`Alt + C` or controller chords like `Guide + A` / `LB + RB + View`) and toggleable HUD (`Alt + O`) so you can adjust FPS targets without leaving the game.

- **Truthful, Actionable Diagnostics**  
  When a game cannot hold its target, **Stability Guard** surfaces clear telemetry—separating CPU/GPU work, GPU wait, GPU execution timestamps (opt-in), scanout jitter/judder (hardware stats vs. QPC fallback), and presentation/VRR path flags. Pressing **`Ctrl + Shift + F9`** in-game silently saves a full Markdown report to `Reports\` beside `Cadence.exe` (falling back to `%LocalAppData%\Cadence\Reports\` if read-only), alongside manual **HTML / Markdown / Text** exports and one-click clipboard summaries.

---

## UI & Overlay Previews

> *Barebone visual previews of the current `v0.0.0` (in-development) Control Center and Dear ImGui overlay (shown on a plain dark background).*

### Control Center
![Cadence Control Center UI](./docs/media/cadence-control-center.png)

### In-Game Overlay & Quick Menu
![Cadence In-Game Overlay UI](./docs/media/cadence-ingame-overlay.png)

---

## Current Status & Scope Guardrails

Cadence is currently focused on **Phase C — Frame Pacing Excellence**: auditing the core pacing pipeline and validating real hardware behavior before adding new integrations or UI features.

- **Being validated / refined:** Physical 120 Hz AMD/VRR and multi-API (DX11/DX12/Vulkan/OpenGL) pacing consistency, latency, and presentation-path behavior.
- **Kept experimental / paused:** Stability Guard tuning, Render Resource Inspector (RRI), and Adaptive Quality.
- **Out of scope:** Cadence does **not** install, download, or modify third-party upscalers (OptiScaler, FSR, DLSS, XeSS), does **not** toggle vendor driver features (e.g., AMD Anti-Lag), and does **not** implement Intel hardware VRR (IGCL falls back to Fixed-Hz).

---

## Trying Early Builds

> [!IMPORTANT]
> **Formal Releases Postponed**  
> Formal GitHub Releases are **postponed for now** while Cadence is in active development. `.github/workflows/release.yml` is gated behind the `CADENCE_RELEASES_ENABLED=true` repository variable so `v*` tag pushes skip release builds and publishing until releases resume. Older `v1.x` releases remain archived and do not reflect the current `v0.0.0` dev codebase. To test the latest dev version, download the **`Cadence-win-x64`** artifact from the latest green PR / CI run in [**GitHub Actions**](https://github.com/SLVRHND-CMD/Cadence/actions) or build from source below.

1. Download the **`Cadence-win-x64`** artifact from the latest green PR or `main` run in [**GitHub Actions**](https://github.com/SLVRHND-CMD/Cadence/actions).
2. Extract the archive and keep all three files in the same folder:
   - `Cadence.exe`
   - `Cadence.Hook.x64.dll`
   - `Cadence.Drivers.x64.dll`
3. If checking an archived release bundle, you can verify it against `SHA256SUMS.txt` using `Get-FileHash .\Cadence-vX.Y.Z-win-x64.zip -Algorithm SHA256`.

> *Upgrading from an older `v1.x` build or encountering SmartScreen / legacy upscaler files? See [CHANGELOG.md](./CHANGELOG.md) and [TROUBLESHOOTING.md](./TROUBLESHOOTING.md).*

---

## Building from Source (Windows x64)

### Prerequisites
- **Windows 10 / 11 (x64)**
- **Visual Studio 2022** (Desktop development with C++ and CMake)
- **.NET 10 SDK (x64, LTS)**

### Build & Test
```powershell
# 1. Native C++20 hook & driver DLLs + CTest suite
cmake -B build-native -A x64
cmake --build build-native --config Release
ctest --test-dir build-native -C Release --output-on-failure

# 2. WPF app & unit tests
dotnet build Cadence.sln -c Release
dotnet test Cadence.sln -c Release

# Optional: publish self-contained bundle into .\releases\
.\publish-release.ps1
```

---

## Documentation

- [Frame-Pacing Pipeline Audit (PR C1)](./docs/research/FRAME_PACING_AUDIT.md) — per-API timing sequences, metric definitions, and audit findings.
- [Compatibility Matrix](./docs/COMPATIBILITY_MATRIX.md) — hardware/API validation checklist.
- [Troubleshooting & Recovery](./TROUBLESHOOTING.md) — SmartScreen, overlay issues, recovery, and legacy v1.x restore notes.
- [Changelog](./CHANGELOG.md) — release history and migration notes.
- [Technical Spec](./spec.md) — detailed architecture and roadmap.
- [Third-Party Notices](./NOTICE.md) — bundled native dependency attributions.

---

## License

Licensed under the [MIT License](./LICENSE).
