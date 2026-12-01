# Architecture Governance Backlog & Progress Ledger

## Status Legend
- `[ ]` Pending | `[/]` In Progress | `[x]` Completed & Committed

## Governance Task Pool

### Batch 0 — Baseline, Tooling & Governance Docs
- [x] Initialize Git baseline on `main` and create isolated worktree (`refactor/architecture-governance`)
- [x] Add `.editorconfig` and `Directory.Build.props` for consistent style & compiler analysis
- [x] Author `docs/architecture/ARCHITECTURE.md`, `ADR.md`, and `BACKLOG.md`

### Batch 1 — Core Decoupling, Contracts & Single Source of Truth
- [ ] Consolidate duplicate Win32 clipboard format constants into `Domain/ClipboardFormatIds.cs` (delete duplicates in `ClipContentHelper` & `Win32Clipboard`)
- [ ] Extract `IClipRepository` and `IAppSettingsStore` contracts in `Domain/Contracts.cs`
- [ ] Implement canonical `AppSettingsStore` (SSOT for settings, coordinate sanitization, `SettingsChanged` event) and migrate all callers
- [ ] Implement `ClipLibraryService` (canonical mutation/query facade) and deduplicate text-payload rebuilding between `ClipContentHelper` and `SqliteClipRepository`
- [ ] Extract `Infrastructure/AppLogger.cs`, `Infrastructure/SingleInstanceGuard.cs`, and `Infrastructure/TrayIconController.cs` out of `App.xaml.cs`
- [ ] Add unit tests: `AppSettingsStoreTests.cs`, `ClipLibraryServiceTests.cs`

### Batch 2 — `MainWindow` Decomposition & Apple Design System SSOT
- [ ] Split `Resources/DesignTokens.xaml` from `Resources/Styles.xaml` + create canonical `StripColorPalette.cs` and eliminate scattered hardcoded colors & duplicate AppIcon fallback templates
- [ ] Extract `WindowDragController` (Win32 `GetCursorPos` + `CaptureMouse` deep module)
- [ ] Extract `EdgeDockBehavior` (Standard-mode edge snap, hover poll, collapse/expand animations)
- [ ] Extract `WindowHotkeyController` (`Alt+V` / `Alt+S` Win32 hotkey lifecycle)
- [ ] Extract `ClipContextMenuBuilder` (canonical clip item & app selector menus)
- [ ] Decompose `MainWindow.xaml` (798 lines) into `StandardPanelView`, `HorizontalStripView`, `VerticalStripView`, `CollapsedEdgeHandleControl`
- [ ] Slim `MainWindow.xaml.cs` from 1,100 lines down to a thin shell orchestrator (< 320 lines)

### Batch 3 — Enforceable Architecture Guardrails & Final Verification
- [ ] Add `ArchitectureTests.cs` enforcing layer boundaries, zero `DragMove()`, zero direct SQLite in Views, zero `double.NaN` settings defaults, zero duplicate `CF_*` constants, single `SaveSettings` owner
- [ ] Update `README.md` & `docs/architecture/BACKLOG.md` with final metrics
- [ ] Run full test suite (`dotnet test`), Release publish (`dotnet publish`), and live smoke test
- [ ] Fast-forward merge `refactor/architecture-governance` to `main` and rebuild `publish/AgyClip.exe`

## Pending Product / Breaking Decisions (Non-Blocking)
- **NuGet advisory `NU1903` on transitive `SQLitePCLRaw.lib.e_sqlite3 2.1.11`**: Currently the latest `Microsoft.Data.Sqlite 10.0.0` transitively references `SQLitePCLRaw.bundle_e_sqlite3 2.1.11`. Upgrading to `SQLitePCLRaw` 3.x would require switching off `Microsoft.Data.Sqlite` meta-package to manual provider wiring (`Microsoft.Data.Sqlite.Core` + native SQLite). Recorded as non-blocking; monitor `Microsoft.Data.Sqlite 10.0.x` patch release.
