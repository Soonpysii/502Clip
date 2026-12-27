<div align="center">

<img src="src/AgyClip/Resources/502Clip.png" alt="502Clip Logo" width="88" />

# 502Clip

### An intuitive, open-source clipboard manager — radiant and fluid.

[简体中文](README.md) · **English**

[![Release](https://img.shields.io/github/v/release/Soonpysii/502Clip?color=FF6B00&label=Release&style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Runtime](https://img.shields.io/badge/.NET%20Framework%204.8-Zero%20Runtime-10B981?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Portable](https://img.shields.io/badge/Portable-2.08%20MB-6366F1?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Website](https://img.shields.io/badge/Website-502clip.com-0EA5E9?style=flat-square)](https://502clip.com/en/)
[![License](https://img.shields.io/badge/Open%20Source-100%25%20Free-22C55E?style=flat-square)](https://github.com/Soonpysii/502Clip)

<br />

<img src="docs/assets/hero-banner.png" alt="502Clip v2.5.0 — An intuitive, open-source clipboard manager, radiant and fluid." width="100%" />

</div>

---

## Why 502Clip?

Most clipboard tools are either bloated with cluttered popups or limited to plain text. Built for real-world desktop productivity and engineering workflows, **502Clip** unites **per-app clipboard libraries**, **LAN pet-radar AirDrop**, **zero-app phone QR web drop**, **long screenshot / native MP4 recording / offline OCR**, **drag-to-pin always-on-top windows**, and **frosted liquid glass + animated pixel pets** into one sleek floating strip.

| Highlight | What You Get |
| :--- | :--- |
| **Zero-Runtime Native** | Built on Windows' built-in `.NET Framework 4.8` — runs out of the box on Windows 10 / 11 (`2.08 MB` portable, `3.54 MB` installer) |
| **Quiet Edge-Docked Default** | Fresh installs launch as a **right-edge dark frosted Pixel Cat capsule** that glides open on hover — switch freely between Panel, Horizontal, and Vertical strips with independent position memory |
| **Local-First Privacy** | 100% offline with everything stored in a single local `502clip.db` (SQLite) file; LAN transfers never touch any cloud server; one-click backup & merge restore |
| **Lightweight & Smooth** | Pure 2D high-refresh rendering with zero shader overhead; AirDrop activates on demand only when the tab is open, and pets auto-sleep after 10 min idle |

---

## Core Features

### 1. Three Display Modes · Single-Pass Iridescent Copy Glow

Switch effortlessly between **Standard Panel** (4 tabs: `Current App / All / Screenshots / AirDrop`), **Compact Vertical Strip**, and **Compact Horizontal Strip** with smooth wheel scrolling when items overflow:
- **Focus-Free Direct Paste**: Powered by Win32 `WS_EX_NOACTIVATE` + `SendInput`. Toggle `⚡` Direct Paste to click any pill and paste straight into your active cursor without losing window focus.
- **Subtle Iridescent Feedback**: Clicking to copy or paste triggers a single smooth rainbow edge glow around the window — clean, immediate feedback with zero layout jitter.
- **Edge-Docked Pet Capsule**: Fresh installs dock cleanly to the right screen edge without overwriting your saved panel/strip geometry; hover reveals smoothly and retracts gently after leaving.

<div align="center">
  <img src="docs/assets/demo-glow.gif" alt="Three display modes with single-pass iridescent copy glow" width="96%" />
</div>

---

### 2. Drag-to-Pin Any Window: Keep Excel Floating Above PowerPoint

Stop alt-tabbing back and forth while referencing spreadsheets, docs, or blueprints:
- **Drag onto 502Clip to Pin**: Grab the title bar of any window (e.g., an Excel sheet) and drag it onto the 502Clip strip or panel — release to pin it globally on top.
- **Copy Across Windows Seamlessly**: Pinned windows display a crisp **brand-orange following border** (async Win32 positioning to prevent deadlocks). Click back into PowerPoint to paste data while Excel stays pinned right on top.
- **One-Click Unpin**: Click the `📌 N` badge on the strip or press `Alt + T` to restore; all windows automatically unpin when 502Clip exits.

<div align="center">
  <img src="docs/assets/demo-pin-excel-ppt.png" alt="Pin an Excel window on top of PowerPoint to copy data effortlessly" width="96%" />
</div>

---

### 3. `Alt + A` Precision Capture · Long Shot · Native MP4 Recording · Offline PP-OCRv4

Tired of picking save directories, inventing filenames, and cleaning up screenshots scattered across your desktop?
- **WeChat-Style Clean Snapping & One-Click Collect**: Multi-monitor high-DPI aware with single-copy `BitBlt`, guaranteed fullscreen fallback box, pixel magnifier, and `C` to copy HEX color codes; click orange **Collect** to archive straight into Screenshot History with renaming, star favorites, and zoomable topmost re-editing.
- **Rolling Long Screenshot Stitching**: Uses ZNCC offset alignment, `StaticMask` fixed-region suppression, and safe auto-scrolling to reduce misalignment and gray blocks, opening directly inside the unified editor.
- **Native H.264 MP4 Region Recording**: 3-second visual countdown, muted by default with optional system audio or microphone capture, hotkey stop, and automatic cleanup of previous unsaved temp recordings.
- **In-Place OCR & Offline High-Accuracy Engine**: Select and copy recognized text directly over screenshots, with optional one-click download of the offline [**RapidOCR PP-OCRv4 Engine**](https://502clip.com/downloads/502Clip-OcrEngine-PPOCRv4-win-x64.zip) for sharper Chinese/symbol recognition.

<div align="center">
  <img src="docs/assets/demo-screenshot-collect.png" alt="Alt+A screenshot capture and one-click collect into horizontal strip" width="96%" />
</div>

---

### 4. LAN AirDrop · Pet Radar & Full-Format Clipboard Transfer

Share files and clipboard payloads across PCs on the same network without third-party cloud messengers or USB drives:
- **On-Demand Pet Radar**: Activates when you open the AirDrop tab (auto-idles when unused). Displays each peer's **pixel pet, device name, and LAN IP** — right-click a peer pet to send files immediately.
- **Smooth High-Speed Engine**: 128 KB slice reporting, 512 KB socket buffers, 2-second EMA speed smoothing, and ordered async disk writing, with automatic keep-awake and edge glow during active transfers.
- **Physical NIC Isolation (Zero VPN/TUN Conflicts)**: Pins sockets directly to the physical LAN interface (`IP_UNICAST_IF`) so transfers never break your VPN proxy routes.
- **Right-Click Clipboard AirDrop**: Right-click any clipboard entry and choose **Send via AirDrop** to transmit text, images, files, or proprietary binary formats directly into the peer's system clipboard and `502clip.db`.
- **Safe Wi-Fi Direct Hotspot Fallback**: Direct PC-to-PC transfer when no router is available, with an explicit warning prompt before starting a hotspot if an active TUN adapter is detected.
- **Native LAN Remote Desktop (`v2.5.0`)**: Right-click any peer pet on the AirDrop radar to launch **Remote Control** or **View Screen Only**; powered by pure Windows-native **DXGI Desktop Duplication + low-latency HW/SW H.264 60fps + 250ms idle 4:4:4 lossless text sharpening + dirty-tile fallback** over dual ECDH P-256 + AES-256 encrypted TCP channels, with zero-password first-approval remembering (one-click revoke anytime), multi-monitor switching, negative-coord mouse & ScanCode input, bidirectional clipboard sync, and drag-and-drop file transfer.

<div align="center">
  <img src="docs/assets/demo-airdrop.png" alt="502Clip LAN AirDrop pet radar, transfer history, and Wi-Fi Direct" width="96%" />
</div>

---

### 5. Zero-App Phone QR Web Drop · Live Progress & Two-Way Clipboard

On the same Wi-Fi, any iPhone or Android phone scans the QR code with Camera or WeChat — zero app installation, zero cloud relay:
- **Live PC-Side Progress & Received List**: The QR card embeds a **real-time upload/download progress bar** and a clickable **Received from Phone** list (last 20 items) with one-click folder reveal.
- **Prominent Mobile Banners**: Pushing files or text from PC triggers a bright orange arrival banner and orange download button on mobile, switching to a crisp green `✓ Downloaded` badge once complete.
- **Secure Ephemeral Session**: Generates a random 12-hex session token per activation and stops listening the moment you close the card, with HTTP `Range 206` streaming support.

<div align="center">
  <img src="docs/assets/demo-phone-qr.png" alt="502Clip zero-app phone QR web drop dark and light UI plus mobile preview" width="96%" />
</div>

---

### 6. Pet Companion, Prevent Sleep & Built-In Updater

- **ZH/EN Auto-Translation & `Alt × 2` 5-Layer Selection Pickup**: Auto-translates text containing Chinese to English and pure English to Chinese (optional OpenAI/DeepSeek API → Bing CN → Google → MyMemory 4-tier fallback + 50-entry persistent history). Direct UIA `Document` lookup + lossless clipboard fallback captures selections even when unfocused or `oncopy`-blocked; one-click Copy closes automatically.
- **Synchronized Prevent Sleep Toggle**: Available from both the **pet right-click menu** and the **system tray menu** — activates a crisp **2px orange border** across all window modes and resets cleanly on restart (session-only).
- **Refined Menus, Independent Effect Toggles & iOS Neutral Themes**: Click-to-Paste moved into the pet menu (aligned vector orange check column & `1.5px` orange border); separate toggles for Pet Sparkle and Edge Glow; pure charcoal Dark (`#191B1A`) and neutral iOS Light/Dark Frosted themes with matching Win11 dark title bar and rounded orange CheckBoxes.
- **11 Built-In 32×32 Pixel Pets & Out-of-Bounds Sparkles**: Includes **Pixel Cat (default)**, **Merit Wooden Fish**, **Spark Mouse**, **Pixel Mario**, **Iron Hero**, **Princess Zelda**, and more with bursting 4-point sparkle effects. Level any pet to `Lv.5` to unlock it as your custom taskbar/window/tray icon, or import `.502pet` packages.
- **16 Themes (4 Classic/Glass + 12 Natural UI Palettes) & 5%–100% Opacity**: Includes Light, Charcoal Dark, iOS Light/Dark Liquid Glass, plus 12 curated AAA-contrast Natural UI palettes (**Glacier Slate, Midnight Pine, Monsoon Moss, Volcanic Basalt, Sahara Dune, Deep Tide, Birch Paper, Aurora Night, Lavender Meadow, Fern Hollow, Coral Lagoon, Alpine Dusk**) with matched Win11 title bar colors, harmonious strip swatches, and live color-dot previews in Settings.
- **Smart Hybrid Strip Layout Memory**: Automatically remembers a compact Horizontal/Vertical strip layout once on first move/resize/mode switch (lit orange dot), then stays locked against accidental edits until updated by left-clicking the app icon or cleared via right-click (Standard panel is never recorded).

<div align="center">
  <img src="docs/assets/demo-companion-extras.png" alt="502Clip pet context menu Prevent Sleep and dark/light screenshot history" width="96%" />
</div>

<br />

<div align="center">
  <img src="docs/assets/demo-themes-pets.png" alt="Four horizontal strip themes and animated pixel pets" width="96%" />
</div>

---

## Per-App Auto-Switching · Lossless All-Format Storage

- **Automatic Per-App Libraries**: Tracks the active foreground app (including UWP windows) and automatically displays that app's dedicated clipboard items, plus multi-app shared groups and the full All Records overview.
- **Manual-First, Optional Auto-Capture**: Respects your clipboard by default — click `+` or press `Alt + S` to save, or toggle automatic capture anytime from Settings or the tray menu.
- **Full Binary Format Fidelity**: Preserves plain text, images, file drops (`CF_HDROP`), HTML/RTF, and proprietary binary clipboard formats from CAD, PLC, and professional IDE tools verbatim.

---

## Download & Quick Start

Grab the latest **v2.4.1** build from [**502clip.com**](https://502clip.com/en/) or [**GitHub Releases**](https://github.com/Soonpysii/502Clip/releases/latest):

- **Windows Installer** (recommended, Start Menu shortcut & optional autostart): `502Clip-Setup-2.4.1.exe` (`3.49 MB`)
- **Portable ZIP** (extract & run, fully self-contained): `502Clip-Portable-2.4.1-win-x64.zip` (`2.01 MB`)
- **Offline High-Accuracy OCR Engine** (optional direct download): [`502Clip-OcrEngine-PPOCRv4-win-x64.zip`](https://502clip.com/downloads/502Clip-OcrEngine-PPOCRv4-win-x64.zip)

### Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Alt + V` | Show / hide the 502Clip floating window |
| `Alt + S` | Save current system clipboard into the active app's list |
| `Alt + A` | Launch precision screenshot capture (press again to stop active recording) |
| `Alt + T` | Toggle always-on-top pin for the active foreground window |
| `Alt × 2` | Instant ZH/EN auto-translation (5-layer lossless selection pickup, customizable) |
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
