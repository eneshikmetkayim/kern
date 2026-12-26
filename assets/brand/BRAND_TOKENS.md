# KERN Visual Identity & Brand Tokens (Provisional Working Name)

> **Note:** `KERN` is a provisional working name. Display strings are centralized in `src/SentinelDriver.Core/AppBrand.cs`, `src/SentinelDriver.App/Styles/BrandTokens.xaml`, and the `App.Title` / `Settings.AboutTitle` keys across all 22 locale files.

## Color System & WCAG 2.1 Contrast Validation

| Role | Token | Hex | Contrast Validation |
| :--- | :--- | :--- | :--- |
| Brand Accent (Dark primary fill / nav pill / focus / progress) | `KernMintColor` | `#13D9A5` | `8.92:1` AAA vs `#202020` dark Mica |
| Dark Hover Accent | `KernMintHoverDarkColor` | `#2CE3B3` | `11.28:1` AAA vs `#111318` foreground |
| Dark Pressed Accent | `KernMintPressedDarkColor` | `#0FB88B` | `7.30:1` AAA vs `#111318` foreground |
| Text on Dark Mint Fill | `KernBlackColor` | `#111318` | `10.17:1` AAA vs `#13D9A5` fill |
| Light Theme Primary Fill / Accent Text | `KernMintLightModeFillColor` | `#0A7E60` | `5.05:1` AA vs `#FFFFFF` text & `4.70:1` AA vs `#F3F4F5` |
| Light Theme Hover Fill | `KernMintLightModeHoverColor` | `#086D52` | `6.30:1` AA vs `#FFFFFF` text |
| Light Theme Pressed Fill | `KernMintLightModePressedColor` | `#065C45` | `7.85:1` AAA vs `#FFFFFF` text |
| Brand Dark Reference | `KernGraphiteColor` | `#1C1D21` | Reference only (UI surfaces use Fluent Mica/Acrylic) |
| Brand Light Reference | `KernFluentLightColor` | `#F3F4F5` | Reference only (UI surfaces use Fluent Mica/Acrylic) |

## Deliverables in `assets/brand/`

- `kern-logo-horizontal-dark.svg` — Primary horizontal lockup with custom vector geometric KERN wordmark (dark)
- `kern-logo-horizontal-light.svg` — Primary horizontal lockup with custom vector geometric KERN wordmark (light)
- `kern-logo-monochrome.svg` — Monochrome horizontal lockup (`currentColor`)
- `kern-wordmark-dark.svg` / `kern-wordmark-light.svg` / `kern-wordmark-monochrome.svg` — Standalone custom geometric vector wordmarks
- `kern-symbol-dark.svg` / `kern-symbol-light.svg` / `kern-symbol-monochrome.svg` — Standalone geometric K symbol (`64×64` grid)
- `kern-symbol-small-dark.svg` / `kern-symbol-small-light.svg` / `kern-symbol-small-monochrome.svg` — Dedicated optically simplified small-icon variants (`16×16` pixel grid)
- `kern-symbol-tile.svg` — Standalone Graphite rounded tile symbol
- `kern.ico` — Multi-size Windows application icon (`16` & `24` small optical variant; `32`, `48`, `64`, `128`, `256` px standard)
- `kern-icon-256.png` — 256×256 PNG app icon
- `kern-social-preview.svg` / `kern-social-preview.png` — 1280×640 GitHub social preview
