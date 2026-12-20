# WorkCtl Dynamic Workspace Prototype Design

## Minimal Composable Layout Model
```text
Window
  └─ WorkspaceTab (stable WorkspaceId, DisplayName, optional WSCTL ProjectId)
       └─ LayoutNode
            ├─ SplitNode (Orientation: Horizontal | Vertical, Ratio, First, Second)
            └─ TabGroupNode (1-level internal tabs initially, ActivePaneId)
                 └─ Pane (Stable PaneId, PaneKind, Title, FocusState, OwnedProcessId?)
```

## Supported Pane Kinds (On-Demand Resource Creation)
- **Shell**: Reuses `ConPtyTerminalSession` + `VtTerminalBuffer` + `TerminalCanvasControl`. Created only when explicitly opened; closing one pane terminates only its owned ConPTY session.
- **Code (Neovim)**: Runs user's installed `nvim` inside an existing ConPTY pane (zero custom editor rewrite; never modifies personal Neovim config).
- **Output / Verification**: Read-only run records displaying project, cwd, exact command, runtime/provider, timestamps, exit code, stdout/stderr, and explicit status (`Running | Passed | Failed | Cancelled | TimedOut | NotRun | Unknown`). Never infers pass from zero/skipped tests.
- **Visual Preview**: Bounded local read-only WPF preview (PNG/JPEG/text/Markdown/JSON/CSV; SVG/HTML deferred as active content; bounded file size; handles corrupted/unsupported files cleanly).
- **Assistant & Guide**: Reuses `WorkCtlAssistant`, `AssistantToolDispatcher`, and `GuideCatalog`.

## Adaptive Layout Guarantees
- **Wide (`>= 1200px`)**: Multi-pane splits (including optional 4-pane Coding View preset).
- **Medium (`960–1199px`)**: Primary pane + selected secondary pane.
- **Narrow (`< 960px`)**: Single focused pane with internal tab switcher — preserves all `PaneId`s and live ConPTY sessions without recreating processes.
- **Persistence**: Saves layout metadata only; never replays commands or restarts historical workloads on launch.
