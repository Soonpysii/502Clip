---
name: 502clip-pet-designer
description: Design and generate standalone ".502pet" animated or static DIY desktop pet icons for 502Clip's floating drag-grip handle (horizontal & vertical strips). Use when the user asks to create, draw, customize, convert, or animate a cartoon desktop pet (e.g., electric mouse, chomper, cat, shiba, robot, astronaut, ghost, emoji mascot) for 502Clip.
---

# 502Clip Drag-Grip Pet Designer (`.502pet` v2, backward-compatible with v1)

This skill teaches AI assistants how to design, animate, validate, and install standalone **`.502pet`** files for **502Clip** (`v1.3.0+` supports `32×32` HiDPI pixel grids and 4-state animations: `idle`, `react`, `drag`, `sleep`; still 100% compatible with v1 `16×16` single-loop files).

---

## 1. Where `.502pet` Files Live

- Put generated files in the `pets/` folder next to `502Clip.exe` / `502clip.db` (or any path the user wants to import via **Settings → 拖动桌宠 → 导入 `.502pet` / 图片**).
- File naming: `<lowercase-id>.502pet` (UTF-8 JSON, no BOM required).
- Users can also right-click the drag grip pet in horizontal/vertical strip mode to switch pets immediately.

---

## 2. Standalone `.502pet` Format Specification (Schema v1)

A `.502pet` file is a single self-contained UTF-8 JSON object with 3 supported rendering modes:

| Mode | Best For | Engine Rendering |
| :--- | :--- | :--- |
| `"pixel"` **(Recommended for AI)** | Cute pixel-art mascots (electric mouse, Pac-Man, cat, robot, slime, retro icons) | Nearest-neighbor crisp upscaling (`64×64` frozen BGRA frames), tiny 1–4 KB file |
| `"svg_paths"` | Smooth flat vector cartoons at 4K HiDPI | WPF `Geometry.Parse` rendered to `96×96` anti-aliased `Pbgra32` frames |
| `"image"` | User-supplied PNG/JPG or animated GIF wrapped as `.502pet` | Native `GifBitmapDecoder` (preserves per-frame GIF timing & compositing) or static image |

### Top-Level Fields

```json
{
  "schemaVersion": 1,
  "id": "my-pet-id",
  "name": "中文名称",
  "nameEn": "English Name",
  "author": "YourName or AI",
  "description": "One-line description of the pet",
  "mode": "pixel",
  "fps": 4.0,
  "bouncePx": 1.2,
  "pixel": { ... }
}
```

- `id`: lowercase ASCII `[a-z0-9-_]`, unique (avoid built-ins `dots`, `elec-mouse`, `chomp-ball`, `pixel-cat`, `arcade-ghost`, `cyber-bot`, `happy-slime`).
- `fps`: animation speed in frames per second (`0.5`–`24.0`). Recommended: `3.5`–`5.5` for expressive active loops.
- `bouncePx`: optional gentle vertical floating/breathing bounce (`0.0`–`3.0` DIP). Set `0` for grounded pets, `0.8`–`1.6` for cute bouncy/floating pets.
- **Activity-Driven 10s Idle Rule (`v1.2.1+`)**: Whenever the user interacts with 502Clip (copy, paste, save, screenshot, favorite, drag, hover), the pet animates through `frames[0..N]`. After **10 seconds of inactivity**, 502Clip automatically settles the pet onto **`frames[0]`** as a static resting image (0% CPU). Therefore, ALWAYS design `frames[0]` as a clean, balanced, adorable resting pose, and put lively reactions (blink, jump, spark, wave, heart, squish) in `frames[1..N]`!

---

## 3. Mode A: `"pixel"` (Recommended for AI Generation)

```json
{
  "schemaVersion": 1,
  "id": "shiba-pup",
  "name": "元气柴犬",
  "nameEn": "Happy Shiba",
  "author": "AI Designer",
  "description": "摇耳朵眨眼的像素小柴犬",
  "mode": "pixel",
  "fps": 3.5,
  "bouncePx": 1.0,
  "pixel": {
    "width": 16,
    "height": 16,
    "palette": {
      "O": "#E89B3C",
      "D": "#C97A20",
      "C": "#FFF5E1",
      "K": "#232326",
      "P": "#FF7675",
      "W": "#FFFFFF"
    },
    "frames": [
      [
        "..OO........OO..",
        ".OOCO......OCOO.",
        ".OOOOO....OOOOO.",
        "..OOOOOOOOOOOO..",
        ".OOOOOOOOOOOOOO.",
        ".OOKWOOOOOOKWOO.",
        ".OOKKOOOOOOKKOO.",
        ".OOCCOOOOOOCCOO.",
        ".OOCCCCKKCCCCOO.",
        "..OCCCCPPCCCCO..",
        "...OCCCCCCCCO...",
        "...OOCCCCCCOO...",
        "...OOCCCCCCOO...",
        "....OO....OO....",
        "....DD....DD....",
        "................"
      ],
      [
        "................",
        "..OO........OO..",
        ".OOCO......OCOO.",
        "..OOOOOOOOOOOO..",
        ".OOOOOOOOOOOOOO.",
        ".OOOOOOOOOOOOOO.",
        ".OOKKOOOOOOKKOO.",
        ".OOCCOOOOOOCCOO.",
        ".OOCCCCKKCCCCOO.",
        "..OCCCCPPCCCCO..",
        "...OCCCCCCCCO...",
        "...OOCCCCCCOO...",
        "...OOCCCCCCOO...",
        "....OO....OO....",
        "....DD....DD....",
        "................"
      ]
    ]
  }
}
```

### Pixel Design Rules (CRITICAL for Crispness at 24×24 DIP)
1. **Use a `16×16` grid** (or `12×12` / `20×20`). Every row string in every frame MUST have exact length `== width`, and every frame MUST have exact count `== height`.
2. **Transparent pixels**: Use `.` (dot) or space (` `). Never map `.` in `palette`.
3. **Palette discipline**: Use 4–7 harmonious single-character keys (`#RRGGBB` or `#AARRGGBB`). Ensure strong contrast against light gray (`#EBEBF0`) drag-grip pill backgrounds! Avoid pure white silhouettes without a darker outline/body tone.
4. **Readable silhouette**: Leave at least 1 pixel of transparent margin on edges where possible; keep eyes (`2×2` or `1×2` with a white highlight pixel) crisp and expressive.
5. **Natural 2–4 frame idle loops**: Repeat the resting frame (`[idle, idle, action, blink]`) so blinking or ear-wiggling feels organic instead of frantic!

---

## 4. Mode B: `"svg_paths"` (Smooth HiDPI Vector Cartoon)

```json
{
  "schemaVersion": 1,
  "id": "mini-slime",
  "name": "果冻史莱姆",
  "nameEn": "Jelly Slime",
  "author": "AI Designer",
  "description": "Q弹起伏的矢量果冻史莱姆",
  "mode": "svg_paths",
  "fps": 4.0,
  "bouncePx": 0.6,
  "svgPaths": {
    "viewBoxWidth": 32,
    "viewBoxHeight": 32,
    "frames": [
      [
        { "data": "M 5,24 C 5,11 10,7 16,7 C 22,7 27,11 27,24 C 27,27 23,28 16,28 C 9,28 5,27 5,24 Z", "fill": "#38BDF8", "stroke": "#0284C7", "strokeWidth": 1.6 },
        { "data": "M 10,13 C 11,10 14,10 15,12", "stroke": "#E0F2FE", "strokeWidth": 2.0 },
        { "data": "M 11,18 A 1.6,1.6 0 1 1 11.1,18 Z", "fill": "#1E293B" },
        { "data": "M 21,18 A 1.6,1.6 0 1 1 21.1,18 Z", "fill": "#1E293B" }
      ],
      [
        { "data": "M 4,25 C 4,14 9,10 16,10 C 23,10 28,14 28,25 C 28,28 23,28.5 16,28.5 C 9,28.5 4,28 4,25 Z", "fill": "#38BDF8", "stroke": "#0284C7", "strokeWidth": 1.6 },
        { "data": "M 9.5,15 C 11,12.5 14,12.5 15,14", "stroke": "#E0F2FE", "strokeWidth": 2.0 },
        { "data": "M 10,19.5 L 13,19.5", "stroke": "#1E293B", "strokeWidth": 1.8 },
        { "data": "M 19,19.5 L 22,19.5", "stroke": "#1E293B", "strokeWidth": 1.8 }
      ]
    ]
  }
}
```

- `data`: Standard SVG/WPF Path mini-language (`M`, `L`, `C`, `Q`, `A`, `Z`).
- Paint order is top-to-bottom (later layers draw on top of earlier layers).

---

## 5. Mode C: `"image"` (Embedded PNG / Animated GIF)

```json
{
  "schemaVersion": 1,
  "id": "custom-gif-pet",
  "name": "自定义动图",
  "nameEn": "Custom GIF Pet",
  "author": "User",
  "mode": "image",
  "fps": 6.0,
  "bouncePx": 0.0,
  "image": {
    "mimeType": "image/gif",
    "base64": "<BASE64_ENCODED_GIF_OR_PNG>"
  }
}
```

- Supported `mimeType`: `image/gif` (animated or static), `image/png`, `image/jpeg`, `image/bmp`.
- Keep image bytes under 4 MB (recommended `<= 128×128 px` transparent background for crispness & tiny size).

---

## 6. AI Authoring Checklist

Before saving a `.502pet` file, verify:
1. Valid UTF-8 JSON with `schemaVersion: 1` and non-empty `id`, `name`, `nameEn`, `mode` (no `//` comments, no ellipsis `...`, no duplicate JSON keys).
2. **`frames` MUST be a single 2D array (`string[][]`)**: `"frames": [ [16 rows], [16 rows], ... ]`. NEVER repeat `"frames"` multiple times as sibling keys and NEVER flatten it into a 1D `string[]`.
3. For `"pixel"`: every frame has exactly `height` rows, every row has strictly `width` ASCII characters, every non-dot symbol exists in `palette` as `#RRGGBB` or `#AARRGGBB`, and do NOT map `"."` in `palette`.
4. **Real animation differences**: ensure `frames[1..N]` have genuine pixel changes (blink, bounce, jump, heart, sparkle) relative to `frames[0]` — never copy-paste identical frames!
5. For `"svg_paths"`: every `data` path is valid SVG path syntax within `0..viewBoxWidth` × `0..viewBoxHeight`.
6. Save into `<502ClipDir>/pets/<id>.502pet` and instruct the user to right-click the drag grip pet → **管理桌宠...** (or **设置 → 拖动桌宠 → 管理与导入桌宠...**) to activate it!
