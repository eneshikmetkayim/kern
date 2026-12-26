<p align="center">
  <img src="assets/brand/kern-social-preview.png" alt="KERN — Windows System &amp; Driver Utility" width="760" />
</p>

# KERN

[![Windows Build & Test CI](https://github.com/eneshikmetkayim/kern/actions/workflows/ci.yml/badge.svg)](https://github.com/eneshikmetkayim/kern/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/eneshikmetkayim/kern?label=Release)](https://github.com/eneshikmetkayim/kern/releases/latest)
[![License: PolyForm Noncommercial 1.0.0](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-blue.svg)](LICENSE)
[![Platform: Windows 10/11 | .NET 9](https://img.shields.io/badge/Platform-Windows%2010%2F11%20%7C%20.NET%209-0078D4.svg)](#system-requirements)

**KERN** is a native Windows 10/11 desktop utility built with Fluent Design 2 (`.NET 9` + WPF-UI Mica/Acrylic) for parallel driver updates, full 3rd-party OEM driver backup and restore, safe hardware tuning, Windows 11 architecture benchmarking, and hardware health diagnostics — designed for a minimal resource footprint.

- **Repository:** [https://github.com/eneshikmetkayim/kern](https://github.com/eneshikmetkayim/kern)
- **Releases:** [https://github.com/eneshikmetkayim/kern/releases](https://github.com/eneshikmetkayim/kern/releases)
- **Verification Report:** [docs/quality/FINAL_CLOSURE_REPORT.md](docs/quality/FINAL_CLOSURE_REPORT.md)

---

## Key Features

- **Multi-Source Parallel Driver Updates** — Pooled multi-node **Microsoft Update Catalog** scanning (balanced HTML HWID parsing, strict AMD64/OEM SUBSYS/class/extension filtering, branch-aware version comparison) combined with direct **NVIDIA Official (Game Ready & Studio)**, **AMD Radeon/Adrenalin & Ryzen Chipset**, **Intel Platform**, and **Motherboard/Laptop OEM** providers.
- **Full 3rd-Party OEM Driver Backup & Restore** — Atomic v2 backup snapshots (`backup-manifest.json` + SHA-256 and byte-size integrity checks, `.backup-in-progress` / `.backup-complete` markers), installed-vs-backup diff inspection, and pre-`pnputil` abort guardrails that preserve existing backups on failure.
- **Background Download & Install Queue with Live Activity Console** — Concurrent streamed downloads with speed/ETA telemetry, `.cab` SHA-1 / WHCP `WinVerifyTrust` / `.inf` verification, sequential installation locking, and a persistent collapsible bottom monospace activity drawer.
- **Performance & Hardware Health Suite** — Safe **MSI Mode** tuning with USB xHCI safety locks, **Input Lag & Windows Timer Resolution (`NtQueryTimerResolution`) + BCD** auditing, **Smart Standby Cache Purge**, safe **Superseded DriverStore Cleanup**, and driverless **NVMe/CIM S.M.A.R.T. Disk & Laptop Battery Health**.
- **Windows 11 Architecture Alignment Matrix & 5-Metric Scientific A/B Lab** — Evidence-based alignment matrix separating Detected Fact, OS Default, Recommendation, Applicability, and Trade-Offs alongside a repeatable 5-metric A/B benchmark (QPC latency, High-Resolution Waitable Timer jitter, thread dispatch latency, DPC/Interrupt sampling, and application process CPU overhead).
- **Customizable Windows 10/11 Alerts & Notifications** — Native WinRT Toast delivery via unpackaged AUMID (`KERN.SentinelDriver`), Quiet Hours, fullscreen/D3D suppression, category/severity rules, tray minimize-and-restore lifecycle, and explicit tray balloon fallback.
- **22 UI Languages + Automatic Arabic RTL** — All 22 embedded JSON language packs (`en-US`, `tr-TR`, `ar-SA`, `az-AZ`, `cs-CZ`, `de-DE`, `es-ES`, `fr-FR`, `hi-IN`, `id-ID`, `it-IT`, `ja-JP`, `ko-KR`, `nl-NL`, `pl-PL`, `pt-BR`, `ru-RU`, `sv-SE`, `uk-UA`, `vi-VN`, `zh-CN`, `zh-TW`) with full 559-key parity, instant runtime switching, and automatic RTL layout for Arabic.
- **Guided Wizard, Command Palette (`Ctrl+K`) & Sanitized Feedback Hub** — Opt-in 4-step Guided Wizard, quick keyboard navigation, Dark/Light/Mica/Acrylic/High Contrast themes, and one-click diagnostic ZIP export with automatic username, path, password, and token redaction.

---

## Screenshots

### Home & Driver Updates (Multi-Select + Decoupled Details)
| Home (Dark Mica) | Driver Updates — Batch Multi-Select |
| :---: | :---: |
| ![Home Dark](docs/screenshots/01_home_dark.png) | ![Driver Updates Multi-Select](docs/screenshots/02_updates_multiselect_dark.png) |

| Driver Updates — Expanded Technical Details | MSI Mode & Input Lag Tuning |
| :---: | :---: |
| ![Driver Updates Expanded](docs/screenshots/03_updates_expanded_details_dark.png) | ![MSI Mode Dropdown](docs/screenshots/06_msi_tuning_dropdown_dark.png) |

### Full Driver Backup & Restore
| Create 3rd-Party OEM Backup (Dark) | Restore from Snapshot (Light) |
| :---: | :---: |
| ![Backup Create Dark](docs/screenshots/04_backup_restore_dark.png) | ![Backup Restore Light](docs/screenshots/05_backup_restore_light.png) |

### Background Queue & Live Activity Console
| Live Activity Console (Dark) | Persistent Collapsible Bottom Console Drawer |
| :---: | :---: |
| ![Activity Console Live Dark](docs/screenshots/07_console_live_queue_dark.png) | ![Bottom Console Drawer](docs/screenshots/08_console_bottom_drawer_dark.png) |

| Activity Console (Light) | Feedback & Sanitized Diagnostics |
| :---: | :---: |
| ![Activity Console Light](docs/screenshots/09_console_light.png) | ![Feedback Hub Dark](docs/screenshots/10_feedback_dark.png) |

### Settings, 22-Language i18n (RTL) & Collapsible Sidebar
| Settings — 22 Languages (Dark) | Arabic RTL Layout |
| :---: | :---: |
| ![Settings i18n Dark](docs/screenshots/11_settings_i18n_dark.png) | ![Settings Arabic RTL](docs/screenshots/12_settings_arabic_rtl_dark.png) |

| Settings (Light Theme & Backdrop Flyout) | Animated Compact Sidebar Rail |
| :---: | :---: |
| ![Settings Light](docs/screenshots/13_settings_light.png) | ![Collapsed Sidebar](docs/screenshots/14_collapsed_sidebar_dark.png) |

---

## System Requirements

- **Operating System:** Windows 10 (version 2004 / Build `19041` or newer) or Windows 11, **64-bit (x64)**
- **Runtime (Prebuilt Release):** None required — the GitHub Releases standalone binary is self-contained for `win-x64` (no separate .NET 9 Desktop Runtime installation needed).
- **Build from Source:** .NET 9 SDK (or newer .NET SDK targeting `net9.0-windows10.0.19041.0`) on Windows x64.

---

## Download & SHA-256 Verification

Download the latest release assets from [GitHub Releases](https://github.com/eneshikmetkayim/kern/releases):

- **`KERN-v2.0.0-win-x64.exe`** — Single-file self-contained Windows x64 executable with all 22 UI languages embedded. Drop anywhere and run directly.
- **`KERN-v2.0.0-win-x64-portable.zip`** — Portable archive containing `KERN.exe`, `Assets\kern-icon-256.png` (for the custom KERN app logo inside Windows 10/11 Action Center Toast notifications), and `LICENSE`.
- **`SHA256SUMS.txt`** — SHA-256 checksums for all release assets.

Verify your download in PowerShell before running:

```powershell
Get-FileHash .\KERN-v2.0.0-win-x64.exe -Algorithm SHA256
# Compare the returned Hash value against SHA256SUMS.txt from the same release
```

> **Windows SmartScreen Notice:** Community builds of KERN are not Authenticode code-signed with a commercial EV certificate. Windows Defender SmartScreen may display an "Unknown publisher" warning on first launch. Always verify the SHA-256 checksum against `SHA256SUMS.txt` (or build directly from source below) before proceeding.

---

## Security & Elevation Model

- **Least Privilege by Default (`asInvoker`):** KERN launches non-elevated and performs hardware inventory, catalog scanning, A/B benchmarking, and diagnostics in read-only mode without Administrator privileges.
- **On-Demand UAC Elevation:** Elevation is requested only when the user explicitly initiates a mutating operation (driver installation/restore, MSI Mode registry writes, BCD restoration, Standby cache purge, DriverStore cleanup, or direct NVMe S.M.A.R.T. IOCTL reads). Canceling UAC (`ERROR_CANCELLED 1223`) safely keeps the current non-elevated session open.
- **Backup & Rollback Guardrails:** Registry modifications create atomic JSON rollback snapshots beforehand; driver backup snapshots enforce schema v2 SHA-256 and file-size verification before restore or cleanup.
- **Privacy-Preserving Diagnostics:** Feedback Markdown reports and exported `.zip` bundles automatically redact Windows user profile paths (`<USER>`), passwords, API keys, and tokens (`<REDACTED>`).

---

## Build from Source & Local Verification

```powershell
# Clean Release build (0 warnings, 0 errors)
dotnet clean SentinelDriver.sln -c Release
dotnet restore SentinelDriver.sln
dotnet build SentinelDriver.sln -c Release --no-restore

# Run full automated xUnit test suite
dotnet test SentinelDriver.sln -c Release --no-build
```

### Local Windows Verification Summary

- **Release Build:** `0` warnings, `0` errors (`net9.0-windows10.0.19041.0`).
- **Automated Test Suite:** `154 / 154` passed (`0` failed, `0` skipped), covering catalog parsing/filtering, `.cab`/`.inf` verification, NVIDIA/AMD/Intel/OEM providers, MSI Mode safety locks, atomic registry rollback, backup integrity v2, WinRT Toast policy & dry-run honesty, culture-independent `powrprof.dll` power-plan detection, UAC cancel hardening, tray restore, accessibility XAML guards, and 22-language key/placeholder parity.
- For the complete audit matrix, exact verification commands, and honest manual/elevated verification boundaries, see [docs/quality/FINAL_CLOSURE_REPORT.md](docs/quality/FINAL_CLOSURE_REPORT.md).

---

## CLI Modes

Headless CLI modes run without initializing WPF or DirectX:

```powershell
# Read-only live diagnostic scan (SMBIOS, PnP, Unified GPU/AMD/Intel/Catalog, OEM, MSI, Input Lag, Timer Resolution)
.\KERN-v2.0.0-win-x64.exe --smoke-test

# Read-only 5-metric Windows 11 Architecture benchmark baseline
.\KERN-v2.0.0-win-x64.exe --arch-benchmark

# Headless periodic background check (writes %LocalAppData%\SentinelDriver\last_check.json)
.\KERN-v2.0.0-win-x64.exe --background-check

# Dry-run background check (simulates notification policy without dispatching an OS Toast popup)
.\KERN-v2.0.0-win-x64.exe --background-check --dry-run
```

---

## Solution Structure

- `SentinelDriver.sln`
- `src/SentinelDriver.Core/` (`net9.0-windows10.0.19041.0`) — Hardware inventory (SMBIOS/WMI/`cfgmgr32.dll`), multi-node Microsoft Update Catalog client, NVIDIA/AMD/Intel/OEM providers, `.cab`/SHA-1/`WinVerifyTrust`/`.inf` verifier, v2 OEM `pnputil` backup & restore, `BackgroundOperationQueue` + `LiveConsoleLogger`, MSI Mode & Input Lag/BCD/Memory/DriverStore/S.M.A.R.T./Battery services, Win11 Architecture Alignment Matrix & 5-Metric A/B Benchmark engine, WinRT Toast notification delivery pipeline, atomic registry backup/rollback, Task Scheduler integration, and 22 embedded JSON language packs.
- `src/SentinelDriver.App/` (`net9.0-windows10.0.19041.0`, `AssemblyName: SentinelDriver.App`) — Windows 10/11 Fluent Design 2 WPF desktop application (WPF-UI 4 + CommunityToolkit.Mvvm), adaptive high-Hz finite motion, Dark/Light/Mica/Acrylic/High Contrast theming, on-demand UAC elevation, collapsible bottom live console drawer, and headless CLI entry points.
- `tests/SentinelDriver.Tests/` (`net9.0-windows10.0.19041.0`, xUnit) — 154 automated unit and regression tests.
- `docs/quality/FINAL_CLOSURE_REPORT.md` — Full technical debt closure, runtime verification, and limitation report.
- `assets/brand/` — Official KERN geometric K symbol, wordmarks, multi-size `.ico`, 256×256 PNG icon, and WCAG-validated Mint Fluent 2 brand tokens.

> **Internal Identifier Note:** Project, solution, assembly, AUMID (`KERN.SentinelDriver`), Task Scheduler task (`SentinelDriver-PeriodicCheck`), and local data directory (`%LocalAppData%\SentinelDriver`) identifiers intentionally retain the `SentinelDriver` name for backward compatibility.

---

## License

KERN is source-available software licensed under the **[PolyForm Noncommercial License 1.0.0](LICENSE)** (`PolyForm-Noncommercial-1.0.0`), which is a noncommercial source-available license (not an OSI-approved open-source license).

- **Permitted:** Free for personal, educational, research, charitable, public safety/health, environmental, government, and other noncommercial use, modification, and redistribution.
- **Prohibited:** Commercial use, resale, or monetization of KERN or derivative works is not permitted without separate permission from the licensor.
- **Required Notice & Attribution:** Any redistribution must include a copy of the license terms (or URL `https://polyformproject.org/licenses/noncommercial/1.0.0`) and preserve the `Required Notice:` line (`Required Notice: Copyright (c) 2026 Enes Hikmet Kayım (https://github.com/eneshikmetkayim/kern)`).

Copyright © 2026 Enes Hikmet Kayım. See [LICENSE](LICENSE) for full terms.
