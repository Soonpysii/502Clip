# AgyClip Architecture Map

## 1. Layered Dependency Graph (Strict Acyclic Direction)

```mermaid
flowchart TB
    PR["Presentation\n(Views · UserControls · ViewModels · Window Controllers · DesignSystem)"]
    APP["Application\n(AppSettingsStore · ClipLibraryService · ClipboardCoordinatorService · ForegroundTrackerService · ClipboardCaptureProcessor · EdgeDockGeometry)"]
    DOM["Domain\n(Models · Enums · ClipboardFormatIds · ClipContentHelper · Contracts)"]
    INF["Infrastructure\n(Native Win32 · SqliteClipRepository · SingleInstanceGuard · TrayIconController · StartupService · AppLogger)"]

    PR --> APP
    PR --> DOM
    APP --> DOM
    INF --> DOM
    INF -. "Composed at App.xaml.cs Composition Root" .-> APP
```

### Hard Dependency Rules (Enforced by `ArchitectureTests.cs`)
1. **`Domain`** (`AgyClip.Models`, `AgyClip.Domain`): Zero dependencies on `Presentation`, `Infrastructure`, `Storage`, `Views`, `ViewModels`, `Microsoft.Data.Sqlite`, `System.Windows.Controls`, or `System.Windows.Forms`.
2. **`Application`** (`AgyClip.Services`): Depends on `Domain` contracts (`IClipRepository`, `IAppSettingsStore`). Zero dependencies on `Presentation` (`Views`, `ViewModels`).
3. **`Presentation/Views`**: Zero direct references to `SqliteClipRepository`, `Microsoft.Data.Sqlite`, or raw `Window.DragMove()`. All persistent mutations go through `ClipLibraryService` or `AppSettingsStore`.
4. **Composition Root (`App.xaml.cs`)**: Sole owner of wiring concrete Infrastructure implementations (`SqliteClipRepository`, `TrayIconController`, `SingleInstanceGuard`) into Application services and Presentation shells.

---

## 2. State Ownership Map (Single Source of Truth)

| State Domain | Canonical Owner | Persistence | Notification Mechanism |
| --- | --- | --- | --- |
| Application Settings (`AppSettings`) | `AppSettingsStore` | SQLite `settings` table (JSON-safe nullable coords) | `SettingsChanged` event |
| Clipboard Items, Formats & App Profiles | `ClipLibraryService` → `IClipRepository` (`SqliteClipRepository`) | Single portable `agyclip.db` (`journal_mode = DELETE`) | `LibraryChanged` event |
| Active Foreground App Context | `ForegroundTrackerService` | Upserted into `apps` table | `ActiveAppChanged` event |
| System Clipboard Capture / Restore | `ClipboardCoordinatorService` | Via `ClipLibraryService` | `ItemCaptured`, `AutoCaptureChanged` |
| Floating Window View State (Tab, Search, Mode, Toast) | `MainViewModel` | Mode & geometry synced via `AppSettingsStore` | `INotifyPropertyChanged` |
| Window Drag Lifecycle | `WindowDragController` | Saves dropped coordinates via callback | `DragCompleted` event |
| Standard-Mode Edge Auto-Hide Lifecycle | `EdgeDockController` | Reads delay/thickness from `AppSettingsStore` | `CollapseStateChanged` event |
| Global Hotkeys (`Alt+V`, `Alt+S`) | `WindowHotkeyController` | Reads key bindings from `AppSettingsStore` | `ShowRequested`, `QuickSaveRequested` |

---

## 3. Canonical Implementations & Design System SSOT

- **Win32 Clipboard Format IDs**: Defined exclusively in `ClipboardFormatIds` (`CF_UNICODETEXT`, `CF_HDROP`, `CF_DIB`, `CF_DIBV5`, etc.).
- **Apple HIG Design Tokens**: Defined in `Resources/DesignTokens.xaml` (palette, typography, radii, shadows) and `StripColorPalette` (8 curated Apple warm/natural strip tones, zero blue-purple).
- **Window Dragging**: Exclusively `WindowDragController` using Win32 `GetCursorPos` + `CaptureMouse()` with `try/finally` release (zero `Window.DragMove()`).
- **Context Menus**: Exclusively `ClipContextMenuBuilder`, shared across `StandardPanelView`, `HorizontalStripView`, and `VerticalStripView`.
- **Single-File Portable Storage**: Exclusively `SqliteClipRepository` implementing `IClipRepository` with `VACUUM INTO` atomic backup export.
