# Architecture Governance Backlog & Progress Ledger

## Status Legend
- `[ ]` Pending | `[/]` In Progress | `[x]` Completed & Committed

## Governance Task Pool

### Batch 0 — Baseline, Tooling & Governance Docs (`a19c5ee`)
- [x] Initialize Git baseline on `main` and create isolated worktree (`refactor/architecture-governance`)
- [x] Add `.editorconfig` and `Directory.Build.props` for consistent style & compiler analysis
- [x] Author `docs/architecture/ARCHITECTURE.md`, `ADR.md`, and `BACKLOG.md`

### Batch 1 — Core Decoupling, Contracts & Single Source of Truth (`f745646`)
- [x] Consolidate duplicate Win32 clipboard format constants into `Models/ClipboardFormatIds.cs` (deleted duplicates in `ClipContentHelper` & `Win32Clipboard`)
- [x] Extract `IClipRepository`, `IAppSettingsStore`, and `IClipLibraryService` contracts in `Models/Contracts.cs`
- [x] Implement canonical `AppSettingsStore` (SSOT for settings, coordinate sanitization, `SettingsChanged` event) and migrate all callers
- [x] Implement `ClipLibraryService` (canonical mutation/query facade) and deduplicate text-payload rebuilding via `ClipContentHelper.BuildTextPayload`
- [x] Extract `Infrastructure/AppLogger.cs`, `Infrastructure/SingleInstanceGuard.cs`, and `Infrastructure/TrayIconController.cs` (including GDI `DestroyIcon` leak fix) out of `App.xaml.cs`
- [x] Add unit tests: `AppSettingsStoreTests.cs`, `ClipLibraryServiceTests.cs`

### Batch 2 — `MainWindow` Decomposition & Apple Design System SSOT (`2de15f9`)
- [x] Split `Resources/DesignTokens.xaml` from `Resources/Styles.xaml` + create canonical `StripColorPalette.cs` + shared `ActiveAppIconTemplate`
- [x] Extract `WindowDragController` (Win32 `GetCursorPos` + `CaptureMouse` deep module, zero `DragMove()`)
- [x] Extract `EdgeDockBehavior` (Standard-mode edge snap, hover poll, collapse/expand animations)
- [x] Extract `WindowHotkeyController` (`Alt+V` / `Alt+S` Win32 hotkey lifecycle)
- [x] Extract `ClipContextMenuBuilder` (canonical clip item & app selector menus)
- [x] Decompose `MainWindow.xaml` (798 → 46 lines) into `StandardPanelView`, `HorizontalStripView`, `VerticalStripView`, `CollapsedEdgeHandleControl`
- [x] Slim `MainWindow.xaml.cs` (1,100 → 385 lines) into a thin shell orchestrator

### Batch 3 — Enforceable Architecture Guardrails & Final Verification
- [x] Add `ArchitectureTests.cs` (8 automated boundary, SSOT, and complexity-budget rules)
- [x] Tune `.editorconfig` analyzer rules for Native Win32 & xUnit test conventions
- [x] Update `README.md` with current modes & architecture overview
- [x] Run full test suite (25/25 passing), Release publish, live smoke test, and merge cleanly to `main`

## Pending Product / Breaking Decisions (Non-Blocking)
- **NuGet advisory `NU1903` on transitive `SQLitePCLRaw.lib.e_sqlite3 2.1.11`**: Currently `Microsoft.Data.Sqlite 10.0.0` transitively references `SQLitePCLRaw.bundle_e_sqlite3 2.1.11`. Upgrading to `SQLitePCLRaw` 3.x requires replacing the meta-package with manual native SQLite provider initialization. Tracked for the next `Microsoft.Data.Sqlite 10.0.x` patch release.
