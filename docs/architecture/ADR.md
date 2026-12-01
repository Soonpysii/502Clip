# Architecture Decision Records (ADR)

## ADR-001: Keep Single App Assembly with Enforced Namespace Boundaries (Deletion Test)
- **Context**: The codebase is ~4,000 LOC targeting Windows desktop (.NET 10 WPF). Splitting into 4+ separate `.csproj` assemblies (`Domain.csproj`, `Application.csproj`, `Infrastructure.csproj`, `UI.csproj`) would add project-reference boilerplate and slower builds without independent deployment units.
- **Decision**: Retain one application project (`src/AgyClip/AgyClip.csproj`) and one test project (`tests/AgyClip.Tests/AgyClip.Tests.csproj`), organized into strict layered namespaces (`Domain` / `Application` / `Infrastructure` / `Presentation`) enforced by automated reflection & source-level tests in `ArchitectureTests.cs`.
- **Deletion Test**: Adding extra `.csproj` layers would add build/packaging complexity without hiding any runtime complexity; automated architecture tests give identical boundary enforcement at near-zero overhead.

## ADR-002: `AppSettingsStore` as Single Source of Truth for Configuration
- **Context**: Previously, a mutable `AppSettings` reference was shared across `MainWindow`, `SettingsWindow`, `ClipboardCoordinatorService`, `ForegroundTrackerService`, and `MainViewModel`, with 4 separate call sites manually invoking `_repository.SaveSettings(_settings)` and manually calling `UpdateSettings(...)`.
- **Decision**: Introduce `AppSettingsStore` (implementing `IAppSettingsStore`) owning the canonical `AppSettings`, providing atomic `Update(Action<AppSettings>)` that sanitizes floating-point coordinates, persists once to `IClipRepository`, and raises `SettingsChanged`.
- **Deletion Test**: Removing `AppSettingsStore` causes mutation and synchronization complexity to immediately leak back into every UI window and service.

## ADR-003: `ClipLibraryService` Decouples UI from SQLite & Eliminates Duplicated Domain Logic
- **Context**: `MainWindow.xaml.cs` and `SettingsWindow.xaml.cs` directly called `SqliteClipRepository`, and `SqliteClipRepository.UpdateItem` duplicated `ClipContentHelper`'s text preview, hashing, code detection, and UTF-16 encoding logic.
- **Decision**: Introduce `IClipRepository` (data access contract) and `ClipLibraryService` (canonical mutation & query facade). Extract text-payload rebuilding into `ClipContentHelper.BuildTextPayload(...)` as the single canonical implementation.
- **Deletion Test**: Eliminates duplicated text-format construction and prevents Views from depending on SQLite internals.

## ADR-004: Decompose `MainWindow` into Deep Controllers + Focused Mode UserControls
- **Context**: `MainWindow.xaml` (798 lines) and `MainWindow.xaml.cs` (1,100 lines) acted as god files mixing 3 distinct visual shells, Win32 dragging, edge auto-hide timers/animations, global hotkeys, and context menu construction.
- **Decision**:
  - Extract deep single-purpose controllers: `WindowDragController`, `EdgeDockController`, `WindowHotkeyController`, `ClipContextMenuBuilder`.
  - Split `MainWindow.xaml` into 4 cohesive UserControls: `StandardPanelView`, `HorizontalStripView`, `VerticalStripView`, `CollapsedEdgeHandleControl` plus shared `AppIconBadge` template.
- **Deletion Test**: Each controller encapsulates a non-trivial Win32/timer/UI state machine behind a tiny event-driven API, enabling parallel Agent development on individual views or controllers without merge conflicts.

## ADR-005: Separate `DesignTokens.xaml` + `StripColorPalette` for Apple HIG Design System
- **Context**: Colors and radii were duplicated between `Styles.xaml`, hardcoded hex values in 3 XAML windows, and `ClipItemViewModel`.
- **Decision**: Extract `Resources/DesignTokens.xaml` as the SSOT for all Apple HIG neutral light palette tokens, and `StripColorPalette` as the SSOT for the 8 warm/natural strip chip colors.

## ADR-006: Infrastructure Extraction out of `App.xaml.cs`
- **Context**: `App.xaml.cs` mixed single-instance `Mutex`/`EventWaitHandle` IPC, GDI tray icon drawing & menu wiring, portable DB path probing, exception logging, and dependency wiring.
- **Decision**: Extract `SingleInstanceGuard`, `TrayIconController`, and `AppLogger` under `Infrastructure/`, leaving `App.xaml.cs` as a minimal Composition Root.
