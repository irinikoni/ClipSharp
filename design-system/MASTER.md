> Outdated. The design language of both apps is `DESIGN.md` in the suite root.

# ClipSharp — Design System (`MASTER.md`)

**Aesthetic Stance:** Industrial Utilitarian / Tactical HUD (Zero-dependency WebView2 Desktop App).  
**Runtime:** Embedded Microsoft Edge WebView2 over C# Native AOT. 100% offline bundled fonts (`Barlow`, `Barlow Condensed`, `JetBrains Mono`).

## 1. Surface & Color Tokens
| Token | Value | Role |
| :--- | :--- | :--- |
| `--bg-canvas` | `#0B0E14` | Root window canvas, inset wells, video theater backdrop |
| `--bg-surface` | `#111620` | Primary section cards, tables, toolbars |
| `--bg-elevated` | `#171D2A` | Secondary buttons, sticky table headers, interactive controls |
| `--bg-hover` | `#1E2634` | Row & control hover highlight |
| `--border-hairline` | `rgba(255, 255, 255, 0.06)` | Primary `1px` structural borders & internal dividers |
| `--border-hi` | `rgba(255, 255, 255, 0.14)` | Focused/active borders & popover/modal frames |
| `--text` | `#E8ECF3` | Primary high-contrast copy |
| `--muted` | `#8792A4` | Secondary labels, timestamps, metadata |
| `--accent` | `#F59E0B` | Primary CTA fill, active tab rule, selected row left bar |
| `--accent-hover` | `#D97706` | Primary CTA hover |
| `--ok` | `#10B981` | Strength (80+), ready/installed/archived states |
| `--warn` | `#F59E0B` | Caution, Steam beta badge, medium-severity leak |
| `--err` | `#EF4444` | Critical leak (<40), destructive hover, errors |
| `--blue` | `#38BDF8` | Special kill tags, secondary chart series |

## 2. Typography & Tabular Precision
- **Display / Headers:** `Barlow Condensed` (600–700, uppercase, `0.04em` tracking)
- **UI Body:** `Barlow` (400–600, `13px`, `1.4` line-height)
- **Telemetry / IDs / Timestamps:** `JetBrains Mono` (400–600)
- **Mandatory `tabular-nums`:** Applied globally to every table, duration, score, percentage, file size, timecode, and match ID.

## 3. Structural & Anti-Slop Rules
- **No box-in-box nesting:** One card elevation per section; separate internal items with `1px` `--border-hairline` dividers and `8px` / `12px` / `16px` spacing.
- **Strict button hierarchy:**
  - Primary (`#F59E0B` fill, `#0B0E14` bold text): max 1–2 per view (`Scan`, `Save`, `▶ Launch Map`).
  - Secondary (`#171D2A` fill, `1px` hairline border): standard actions.
  - Destructive (muted red text, subtle red tint on hover only): `Delete`, `Clean Pool`.
- **Desktop ergonomics:** `user-select: none` on chrome/headers/buttons; `user-select: text` on match IDs, file paths, share codes, and inputs. Custom thin scrollbars (`#0B0E14` / `#1E2634`). `contain: layout paint` on video playback containers.
