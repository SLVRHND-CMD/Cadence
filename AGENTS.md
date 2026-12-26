# Cadence Workspace Rules (formerly ConsoleMode Pro)

## Safety & Hardware Guardrails
- Never change live monitor refresh rates (`ChangeDisplaySettingsExW`) or inject DLLs into live system/user processes during builds or automated tests without explicit user approval.
- Automated tests in `src/Cadence.Tests` must mock `IDisplayService`, `INativeEngineService`, `IProcessWatcher`, `IVrrProvider`, and `IConfigStore`.
- Always enforce the protected executable blocklist (`""`, `Global`, `ConsoleModePro.exe`, `ConsoleMode.exe`, `Cadence.exe`, `explorer.exe`, `dwm.exe`, `csrss.exe`, `lsass.exe`, `winlogon.exe`, `services.exe`, `LosslessScaling.exe`, case-insensitive and path-normalized) across injection, `ProcessWatcher`, and UI dialogs.

## Architecture & Sync Rules
- Keep `native/Cadence.Hook/include/cadence/ipc_protocol.h` and `src/Cadence/Services/NativeIpcProtocol.cs` strictly binary-compatible (256-byte packed struct, 8-byte alignment, matching field offsets and magic `0x434D5031`).
- Target `.NET 10` (`net10.0-windows`, x64) for the WPF app and **C++20** (MSVC x64) for `Cadence.Hook.x64.dll`.
- Keep WinForms (`System.Windows.Forms` / `System.Drawing`) isolated to `src/Cadence/UI/TrayManager.cs` via namespace aliases (`Forms`, `Drawing`).
- In WPF `.xaml.cs` files, explicitly alias `Application`, `MessageBox`, `Brush`, and `OpenFileDialog` to prevent `CS0104` collisions.
