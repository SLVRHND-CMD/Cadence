# Security Policy

## Supported Versions

Security fixes are released on the latest minor/patch version of **Cadence**.

| Version | Supported |
| ------- | --------- |
| 1.6.x   | Yes       |
| < 1.6.0 | No        |

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Instead, report vulnerabilities privately through GitHub Security Advisories for this repository:
https://github.com/SLVRHND-CMD/Cadence/security/advisories/new

Include as much detail as possible:
- Affected version / commit SHA
- Component (`Cadence.exe`, `ConsoleModePro.Hook.x64.dll`, `ConsoleModePro.Drivers.x64.dll`, updater, or upscaler downloader)
- Minimal reproduction steps and expected vs. actual behavior

## Safety & Usage Notes

- Cadence injects a native graphics hook (`ConsoleModePro.Hook.x64.dll`) for **single-player/offline games only**. Do **not** use it with online multiplayer games or anti-cheat protected titles.
- Release bundles are currently unsigned; verify downloads against `SHA256SUMS.txt` published with each GitHub release.
