---
name: 502clip-remote
description: Control another LAN Windows PC headlessly via 502clip-cli without disturbing the local mouse, keyboard, focus, or clipboard.
---

# 502Clip Headless Remote Desktop CLI (`502clip-cli`)

Use `502clip-cli` to inspect and control an authorized LAN Windows PC in the background. Local mouse, keyboard, focus, and clipboard remain completely isolated from the remote session.

## Standard Workflow

1. **Check daemon & discover peers**
   ```bash
   502clip-cli ping
   502clip-cli peers --refresh
   ```
2. **Connect headlessly** (first connection pops an approval dialog on the target PC; subsequent connects are automatic)
   ```bash
   502clip-cli remote connect "<name-or-ip>"
   # Optional flags:
   #   --watch      Open a local viewer window to observe live (still clipboard-isolated)
   #   --privacy    Blank the target PC's physical screen while operating
   #   --view-only  Observe only (blocks all input injection)
   ```
3. **Perceive screen (prefer OCR first to save tokens, or screenshot with `--grid`)**
   ```bash
   502clip-cli remote ocr --find "确定"
   502clip-cli remote screenshot --grid --max-width 1280
   502clip-cli remote screenshot --region 400,200,800,600 -o crop.png
   ```
   - `remote ocr` returns exact remote screen coordinates (`bounds`, `center: {x, y}`).
   - `remote screenshot --grid` draws true remote-screen pixel coordinate labels even when scaled down.
4. **Act (all coordinates are true remote screen pixels unless `--norm` is passed)**
   ```bash
   502clip-cli remote click 960 540
   502clip-cli remote click 960 540 --double
   502clip-cli remote click 960 540 --button right
   502clip-cli remote drag 200 200 600 400
   502clip-cli remote scroll 960 540 -240
   502clip-cli remote type "你好，502Clip" --enter
   502clip-cli remote key "Ctrl+S"
   502clip-cli remote key "Win+R"
   ```
   - `remote type` uses native Unicode injection (`KEYEVENTF_UNICODE`) on v2+ hosts (zero IME issues); add `--paste` only when pasting large multiline text.
5. **Isolated remote clipboard & file transfer**
   ```bash
   502clip-cli remote clip-get --copy
   502clip-cli remote clip-set "remote clipboard only"
   502clip-cli remote send-file "C:\path\to\installer.exe"
   ```
6. **Verify & disconnect when done**
   ```bash
   502clip-cli remote screenshot --wait-fresh-ms 800
   502clip-cli remote disconnect
   ```

## UAC & Elevated Windows
When the target PC runs the 502Clip installed edition (or has System Elevation Service enabled in Settings), `isSystemServiceActive` is `true` and `502clip-cli` can capture and click UAC Secure Desktop prompts and administrator windows directly.

## Exit Codes & Common Errors
- `0`: success (`ok: true`)
- `1`: command/session error (check JSON `code` and `error`)
- `2`: `DaemonNotRunning` — start 502Clip on this PC first
- `3`: `CliDisabled` — enable "允许本机 CLI / Agent 隐式调用远控" in 502Clip Settings

## Safety Rules
- Never touch local desktop apps when the user asked to operate a remote PC.
- If `remote status` shows `permission: "ViewOnly"`, do not attempt input commands.
- Always call `remote release-all` if a sequence fails mid-chord, and `remote disconnect` when finished unless keeping the session open was requested.
