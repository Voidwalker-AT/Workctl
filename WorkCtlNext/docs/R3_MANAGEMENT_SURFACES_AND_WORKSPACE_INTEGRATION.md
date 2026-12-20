# WorkCtl R3 Management Surfaces & Workspace Integration Architecture

## 1. Shared Surface Abstraction (`ISurfaceHost` & `IManagementSurfaceContent`)

WorkCtl R3 separates **surface content** from **host chrome** so Files Explorer, Projects & Runtimes, and future workstation modules can run inside today's non-blocking `ModuleOverlay` drawer (`DrawerSurfaceHost`) and later inside split-pane tab groups (`PaneSurfaceHost`) without rewriting business logic or duplicating provider registries.

- `IManagementSurfaceContent`: defines `SurfaceId`, `Title`, `CategoryBadge`, `AccentBrushKey`, `ShortcutScope`, `RefreshAsync()`, and `Deactivate()`.
- `ISurfaceHost`: abstracts `HostId`, `SurfaceHostKind` (`Drawer` vs `Pane`), status reporting (`UpdateStatus`), and host dismissal (`CloseHost`).
- `ISurfaceLifecycle`: owns a per-surface `AsyncRequestGate` so rapid navigation, filtering, or project switching cancels and rejects stale async results cleanly.
- `SurfaceSelectionState`: tracks `CurrentDirectory`, multi-selection `SelectedPaths`, `FocusedPath`, internal `ClipboardPaths` + `SurfaceClipboardMode` (`Copy` / `Cut`), and `SelectedProjectId`.

## 2. Unified Workspace Context (`IWorkspaceContextProvider`)

`SharedWorkspaceContextService` is the single window-scoped coordinator uniting:
- `WorkspaceKnowledgeService` (warm derived index reuse with settings fingerprint & staleness checks; avoids full filesystem rescans on every drawer open),
- `WsctlProvider` (authoritative WSCTL project registry & declared actions),
- `UlvoProvider` (authoritative `.ulvo/manifest.toml` runtime & vault bindings; never substitutes PATH Python),
- `UtavoProvider` (qualification & verification availability),
- `GitProvider` (live branch, dirty state, and worktree inspection on selected projects),
- `WorkspaceWatcherService` (debounced/coalesced incremental updates).

Files Explorer, Projects & Runtimes, Terminal navigation, Assistant context, and Guide discovery all read from this shared `SharedProjectContext` rather than maintaining separate caches.

## 3. Authority Boundaries & Shell Safety

- **Filesystem Safety**: All Files Explorer mutations (`New Folder`, `Rename`, `Copy`, `Cut/Move`, `Delete` via Recycle Bin) execute through `FileSystemService` and `ProtectedPathPolicy` with registered project path awareness.
- **Terminal Integration**: `CD in Shell` validates target tab identity, process liveness, and prompt/input readiness (`EvaluateActiveShellAction`), falling back to safe clipboard copy when a foreground command or `Read-Host` prompt is active, and confirms CWD changes via OSC 9;9 / OSC 7.
- **Keyboard Focus**: Files-scoped shortcuts (`Alt+Left`, `Alt+Right`, `Alt+Up`, `Alt+D`, `Ctrl+N`, `F2`, `Ctrl+H`, `F5`) live in `ShortcutScope.Files` in `ShortcutRegistry`, never intercepting native shell typing.

## 4. Next-Step Workspace Integration (`Window -> WorkspaceTab -> SplitLayout -> TabGroup -> Pane`)

To evolve from `DrawerSurfaceHost` to full multi-pane coding workspaces:
1. Introduce `WorkspaceTab` containing a binary `SplitLayout` tree of `TabGroup` leaves.
2. Each `TabGroup` hosts one or more `Pane` instances implementing `ISurfaceHost` (`SurfaceHostKind.Pane`).
3. A `Pane` can host either a `TerminalCanvasControl` (ConPTY shell or Neovim) or any `IManagementSurfaceContent` (`FilesExplorerControl`, `ProjectsSurfaceControl`, Assistant, Diagnostics) while sharing the window-scoped `SharedWorkspaceContextService` and `WorkspaceWatcherService`.
