<div align="center">

<img src="src/AgyClip/Resources/502Clip.png" alt="502Clip Logo" width="88" />

# 502Clip

### An intuitive, open-source clipboard manager — radiant and fluid.

[简体中文](README.md) · **English**

[![Release](https://img.shields.io/github/v/release/Soonpysii/502Clip?color=FF6B00&label=Release&style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Runtime](https://img.shields.io/badge/.NET%20Framework%204.8-Zero%20Runtime-10B981?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Portable](https://img.shields.io/badge/Portable-1.82%20MB-6366F1?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Website](https://img.shields.io/badge/Website-502clip.com-0EA5E9?style=flat-square)](https://502clip.com/en/)
[![License](https://img.shields.io/badge/Open%20Source-100%25%20Free-22C55E?style=flat-square)](https://github.com/Soonpysii/502Clip)

<br />

<img src="docs/assets/hero-banner.png" alt="502Clip — An intuitive, open-source clipboard manager, radiant and fluid." width="100%" />

</div>

---

## Why 502Clip?

Most clipboard tools are either bloated with cluttered popups or limited to plain text. Built for real-world desktop productivity and engineering workflows, **502Clip** unites **per-app clipboard libraries**, **one-click screenshot collection**, **drag-to-pin always-on-top windows**, and **frosted liquid glass + animated pixel pets** into one sleek floating strip.

| Highlight | What You Get |
| :--- | :--- |
| **Zero-Runtime Native** | Built on Windows' built-in `.NET Framework 4.8` — runs out of the box on Windows 10 / 11 (`1.82 MB` portable, `3.34 MB` installer) |
| **Refined Defaults** | Launches fresh with **Frosted Liquid Glass (Dark)**, **Floating Standard Panel**, and **Pixel Orange Cat** — switch to the signature **Horizontal Strip** in one click |
| **Local-First Privacy** | 100% offline with everything stored in a single local `502clip.db` (SQLite) file; zero cloud tracking, one-click backup & merge restore |
| **Lightweight & Smooth** | Pure 2D high-refresh rendering with zero shader overhead; pets rest in a 0%-CPU awake static pose and sleep after 10 min idle |

---

## Core Features

### 1. Three Display Modes · Single-Pass Iridescent Copy Glow

Switch effortlessly between **Standard Panel**, **Compact Vertical Strip**, and **Compact Horizontal Strip**:
- **Focus-Free Direct Paste**: Powered by Win32 `WS_EX_NOACTIVATE` + `SendInput`. Toggle `⚡` Direct Paste to click any pill and paste straight into your active cursor without losing window focus.
- **Subtle Iridescent Feedback**: Clicking to copy or paste triggers a single smooth rainbow edge glow around the window — clean, immediate feedback with zero layout jitter.
- **Quick Edge Auto-Hide**: Click the header edge-collapse button to dock and auto-hide to the right screen edge instantly; hover to reveal.

<div align="center">
  <img src="docs/assets/demo-glow.gif" alt="Three display modes with single-pass iridescent copy glow" width="96%" />
</div>

---

### 2. Drag-to-Pin Any Window: Keep Excel Floating Above PowerPoint

Stop alt-tabbing back and forth while referencing spreadsheets, docs, or blueprints:
- **Drag onto 502Clip to Pin**: Grab the title bar of any window (e.g., an Excel sheet) and drag it onto the 502Clip horizontal strip or panel — release to pin it globally on top.
- **Copy Across Windows Seamlessly**: Pinned windows display a crisp **brand-orange following border** (async Win32 positioning to prevent deadlocks). Click back into PowerPoint to paste data while Excel stays pinned right on top.
- **One-Click Unpin**: Click the `📌 N` badge on the strip or press `Alt + T` to restore; all windows automatically unpin when 502Clip exits.

<div align="center">
  <img src="docs/assets/demo-pin-excel-ppt.png" alt="Pin an Excel window on top of PowerPoint to copy data effortlessly" width="96%" />
</div>

---

### 3. `Alt + A` Precision Capture · One-Click "Collect" (No More Cluttered Folders)

Tired of picking save directories, inventing filenames, and cleaning up screenshots scattered across your desktop?
- **High-Refresh Capture, Long Shot & Recording**: Multi-monitor high-DPI aware with single-copy `BitBlt`, pixel magnifier, `C` to copy HEX color codes, arrows, brush, mosaic, text, step numbers, WeChat-style in-place OCR, **rolling long screenshot stitching**, and **native H.264 MP4 region screen recording** (3s visual countdown, optional audio, hotkey stop).
- **Collect Straight into 502Clip**: Click orange **Collect** to archive into screenshot history & copy — **no folders to manage, no desktop clutter**. Supports zoomable & topmost re-editing, renaming, and built-in update checking from `502clip.com`.
- **Dedicated Screenshot History**: Revisit and re-annotate past captures anytime from the Screenshots tab.

<div align="center">
  <img src="docs/assets/demo-screenshot-collect.png" alt="Alt+A screenshot capture and one-click collect into horizontal strip" width="96%" />
</div>

---

### 4. Four Curated Themes · 11 Animated Pixel Pets

- **4 Themes**: **Frosted Liquid Glass (Dark, default)**, **Frosted Liquid Glass (Light)**, **Classic Light**, and **Classic Dark** — high-density frosted translucency designed for legibility and elegance.
- **11 Built-In 32×32 Pixel Pets**: Including **Pixel Cat (default)**, **Merit Wooden Fish**, **Spark Mouse**, **Pixel Mario**, **Iron Hero**, **Princess Zelda**, and more — each with independent nicknames and gentle long-term leveling.
- **Unlock Custom App Icons at `Lv.5`**: Level any pet to `Lv.5` to permanently unlock setting it as 502Clip's taskbar, window, and tray icon. Also supports importing custom `.502pet` packages via the built-in AI creator prompt.

<div align="center">
  <img src="docs/assets/demo-themes-pets.png" alt="Four horizontal strip themes and animated pixel pets" width="96%" />
</div>

---

### 5. Per-App Auto-Switching · Lossless All-Format Storage

- **Automatic Per-App Libraries**: Tracks the active foreground app (including UWP windows) and automatically displays that app's dedicated clipboard items, plus multi-app shared groups and global pinned snippets.
- **Manual-First, Optional Auto-Capture**: Respects your clipboard by default — click `+` or press `Alt + S` to save, or toggle automatic capture anytime from Settings or the tray menu.
- **Full Binary Format Fidelity**: Preserves plain text, images, file drops (`CF_HDROP`), HTML/RTF, and proprietary binary clipboard formats from CAD, PLC, and professional IDE tools verbatim.

---

## Download & Quick Start

Grab the latest build from [**502clip.com**](https://502clip.com/en/) or [**GitHub Releases**](https://github.com/Soonpysii/502Clip/releases/latest):

- **Windows Installer** (recommended, Start Menu shortcut & optional autostart): `502Clip-Setup-2.0.8.exe`
- **Portable ZIP** (extract & run, fully self-contained): `502Clip-Portable-2.0.8-win-x64.zip`

### Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Alt + V` | Show / hide the 502Clip floating window |
| `Alt + S` | Save current system clipboard into the active app's list |
| `Alt + A` | Launch precision screenshot capture |
| `Alt + T` | Toggle always-on-top pin for the active foreground window |
| `C` *(during capture)* | Copy HEX color under the magnifier crosshair |

---

## Build from Source

Requirements: Windows 10 / 11 + `.NET SDK` (targeting `net48`), plus Inno Setup 6 for building the installer.

```powershell
# 1. Run full test suite (including architecture guardrails & localization parity)
dotnet test AgyClip.sln --verbosity minimal

# 2. Publish portable build to publish/
dotnet publish src\AgyClip\AgyClip.csproj -c Release -o publish

# 3. Build installer & portable ZIP (automatically synced with <Version>)
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

Architecture maps and design decisions live in `docs/architecture/`:
- [ARCHITECTURE.md](docs/architecture/ARCHITECTURE.md)
- [ADR.md](docs/architecture/ADR.md)
- [BACKLOG.md](docs/architecture/BACKLOG.md)

---

<div align="center">

Made with care by **SoonpySii** · If 502Clip saves you time every day, consider giving it a **Star ⭐**!

</div>
