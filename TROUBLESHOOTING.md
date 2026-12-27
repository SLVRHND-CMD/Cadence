# Cadence Troubleshooting Guide

Common fixes and diagnostic steps for **Cadence** *(formerly ConsoleMode Pro)*. For setup basics, see [README.md](./README.md).

---

## 1. In-Game Overlay Doesn't Appear

1. **Check the HUD toggle & global switch:**
   - Press **`Alt + O`** in-game to make sure the FPS bar wasn't toggled off.
   - Open **Advanced Settings → App Settings** and confirm **Enable in-game overlay for all games** is checked.
   - Confirm the per-game overlay style under **Advanced Settings → Display & Sync** is not set to **Hidden**.
2. **Controller shortcut doesn't open the Quick Menu:**
   - On Windows, the **Guide** button often opens Xbox Game Bar before Cadence sees it. Use **`LB + RB + View`** instead, or switch to one of the other **5 overlay menu chord presets** under **Advanced Settings → App Settings**.
   - On keyboard, press **`Alt + C`** *(changed from `Alt + Insert` to avoid colliding with OptiScaler's `Insert` menu key — customizable in **App Settings** to **`Alt + C`**, **`Alt + End`**, or **`Alt + F8`**)*.
3. **Overlay missing in Vulkan, OpenGL, DX11, or DX12 games:**
   - Confirm the game shows as **attached** in Cadence's Control Center status / **Recent Activity** log.
   - Try switching the game between **Borderless Fullscreen** and **Exclusive Fullscreen** (some drivers and Vulkan swapchains behave differently on resize or Alt-Tab).
   - Temporarily close or disable conflicting overlays/hooks (e.g., **RTSS**, **MSI Afterburner**, **Special K**, or recording hooks) that may intercept the same swapchain.
4. **Still hidden in a Vulkan game:**
   - Keep `Cadence.Hook.x64.dll` and `Cadence.Drivers.x64.dll` in the exact same folder as `Cadence.exe`, and check `%AppData%\ConsoleModePro\logs\` for the latest session log.

---

## 2. Game Crashes on Launch or Won't Attach

1. **Verify anti-cheat compatibility:**
   - Cadence injects a native graphics hook DLL and is designed **only for single-player / offline games without anti-cheat**. Do **not** use it with online multiplayer games protected by Vanguard, Easy Anti-Cheat, BattlEye, or Ricochet.
   - Even if no anti-cheat warning appears, some single-player games ship with always-on anti-cheat or aggressive integrity checks.
2. **Check Antivirus / Windows Defender exclusions:**
   - If your antivirus quarantined `Cadence.Hook.x64.dll` or `Cadence.Drivers.x64.dll`, restore it and verify all three release files sit together in the same folder. Add an exclusion for your Cadence folder only if you verified the release against `SHA256SUMS.txt`.
3. **Elevation (Run as Administrator):**
   - Normally you should **not** run Cadence as Administrator. Only right-click and choose **Run as administrator** if the target game itself runs elevated (otherwise Windows blocks attachment).
4. **Launcher stubs & splash screens:**
   - If a game starts through a launcher stub or splash screen, use **▶ Launch Game** (or wait for the actual game window to open and click **Apply Now**). Check the game's executable path under **Advanced Settings** to make sure it points to the real game binary (e.g., `*-Win64-Shipping.exe` for Unreal Engine games).

---

## 3. Windows SmartScreen or "Unrecognized App" Warning

Because Cadence is a free open-source tool without a paid code-signing certificate, Windows SmartScreen can flag a newly published release.

1. Download **only** from official [**GitHub Releases**](https://github.com/SLVRHND-CMD/Cadence/releases/latest) along with `SHA256SUMS.txt`.
2. Verify the ZIP checksum in PowerShell:
   ```powershell
   Get-FileHash Cadence-v1.7.0-win-x64.zip -Algorithm SHA256
   ```
   *(Replace the filename with the version you downloaded and compare against `SHA256SUMS.txt`.)*
3. If the hash matches, click **More info → Run anyway** on the SmartScreen prompt and keep all extracted files together in a normal folder (avoid running directly from inside the `.zip`).

---

## 4. Refresh Rate, HDR, or Audio Didn't Restore

Cadence writes `%AppData%\ConsoleModePro\recovery.json` atomically before changing your display refresh rate, primary monitor, HDR state, audio output, or VRR setting.

- **After a game crash or app crash:** Re-open **Cadence**. Startup recovery reads `recovery.json` and automatically restores your previous settings in reverse order.
- **After a Windows reboot:** Cadence restores persistent **Audio**, **HDR**, and **VRR** states, and intentionally skips transient refresh-rate and primary-display switches to avoid applying stale display modes from a previous boot.
- **After unplugging a TV or second monitor:** If the original display identity no longer matches, Cadence safely skips applying a mismatched refresh rate and clears the stale recovery entry so you aren't stuck on an invalid mode.
- **Manual fallback:** You can always reset your refresh rate, primary display, HDR toggle, and default audio device directly in **Windows Settings → System → Display / Sound**.

---

## 5. Third-Party Upscalers & Frame Generation Coexistence

Cadence does **not** download, install, swap, verify, or modify third-party upscaler DLLs (OptiScaler, FSR, DLSS, or XeSS). You manage those graphics tools independently, and Cadence focuses on frame pacing, display synchronization, and diagnostics.

- **Hotkey coexistence:** The default overlay quick-menu key is **`Alt + C`** (avoiding OptiScaler's `Insert` key). You can switch it to **`Alt + End`** or **`Alt + F8`** under **Advanced Settings → App Settings**.
- **Third-party `dxgi.dll` proxy / wrapper:** If a game uses a user-installed `dxgi.dll` proxy, start the game first and use **Apply Now** if late-attach works better for your setup, and check `%AppData%\ConsoleModePro\logs\` if attachment fails.
- **Manual Frame Generation Coordination:** Open **Advanced Settings → Frame Pacing** and enable **Frame Gen Coordination** *only* when the game is actively using supported Frame Generation (in-game or third-party). Cadence no longer auto-detects frame generation from DLL filenames or manifests, and this option does not generate frames itself. Leave it unchecked for games without Frame Generation.

---

## 6. Restoring Legacy Cadence v1.x Upscaler Backups

If you previously used Cadence's retired built-in upscaler manager (`v1.3`–`v1.7.0`), upgrading **never** automatically deletes or modifies:

- `%AppData%\ConsoleModePro\Upscalers`
- `.consolemode-upscaler-manifest.json` in game folders
- `.cmpro.orig` backup files in game folders

When loading or saving a legacy `v1.7.0` `config.json` containing old upscaler keys, Cadence also creates a one-time backup at `%AppData%\ConsoleModePro\config.legacy-upscaler-backup.json` before rewriting config data (without overwriting any existing backup).

### Option A — Standalone Legacy Restore Utility (Recommended)

Run the standalone utility from `tools/Cadence.LegacyUpscalerRestore` (not bundled with the main Cadence app):

```powershell
# 1. Read-only dry-run inspection (default — modifies nothing)
dotnet run --project tools/Cadence.LegacyUpscalerRestore -- "C:\Path\To\Game" --dry-run

# 2. Apply verified restores from .cmpro.orig backups
dotnet run --project tools/Cadence.LegacyUpscalerRestore -- "C:\Path\To\Game" --apply

# 3. Also allow removal of verified HadOriginal=false deployed files (e.g., generated OptiScaler.ini)
dotnet run --project tools/Cadence.LegacyUpscalerRestore -- "C:\Path\To\Game" --apply --confirm-remove
```

Additional flags: `--keep-backups` (retain `.cmpro.orig` files after a clean restore), `--yes` (skip interactive prompts; `--confirm-remove` is still required for deletions), and `--json` (machine-readable report).

The utility enforces strict path containment inside the selected game directory, blocks symlinks/junctions/reparse points and traversal paths, verifies SHA-256 hashes of both backup and deployed files, skips any user-modified or missing files, and **preserves all `.cmpro.orig` backups and the manifest** whenever a restore is partial or fails.

### Option B — Manual Recovery Fallback

If `.consolemode-upscaler-manifest.json` is missing, malformed, or skipped due to a hash mismatch:
1. Close the game.
2. Restore any `.cmpro.orig` file manually by renaming it back over the corresponding DLL (removing the `.cmpro.orig` suffix), **or**
3. Run **Verify integrity of game files** in your storefront launcher (Steam, Epic, GOG, or Xbox).

---

## 7. Profile Import / Export Issues

- **Unsupported schema version:** Cadence rejects profile bundles with an unrecognized future `SchemaVersion` instead of guessing how to interpret them. Update Cadence or export from a matching version.
- **File size or profile count limits:** Imports enforce a 5 MB file-size limit and a 500-profile limit. Failed imports are atomic — your existing profiles remain untouched.
- **Duplicate executables or protected system apps:** Duplicate executable entries within a single import are deduplicated predictably, and protected Windows system executables are always skipped. Machine-local executable paths, display IDs, and audio endpoint IDs are stripped on export and preserved locally when updating an existing profile.

---

## 8. Reporting an Issue

When opening a bug report or asking for help:

1. **Copy a one-click Diagnostic Summary:** Click **Copy Summary** in the **Stability Guard** section to copy a concise, paste-ready summary containing your Cadence version, attach state (**Blocked Executable**, **Attach Failed**, **Hook Loaded (No Telemetry Yet)**, **Unrecognized Graphics API**, **Active**, or **Game Session Ended**), graphics API, FPS/sync mode, target display, and VRR/HDR/audio flags.
2. **Export a full Stability Guard report:** Click **Export Report…** to save a self-contained dark **`.html`** report (with collapsible **Technical Details**), **`.md`**, or plain-text **`.txt`**.
   - Reports do **not** include personal file paths, Windows usernames, machine names, or raw audio endpoint IDs.
   - Review the **Top Background Process** field before posting publicly if you prefer to omit running app names (enable **Hide top background process name in exported session reports** in **App Settings** to redact it across HTML, Markdown, text, and **Copy Summary**).
3. **Locate diagnostic logs:** Click **Advanced Settings → App Settings → Open Logs Folder** (or open `%AppData%\ConsoleModePro\logs\`). Logs rotate automatically every 7 days.
4. Include your **Windows version**, **GPU vendor/driver**, and monitor refresh rate/VRR range if not already captured in the summary.
