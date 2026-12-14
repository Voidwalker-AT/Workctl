# WorkCtl — Native Intelligent Windows Terminal

> **Status:** Standalone Native ConPTY Windows Terminal (`workctl-terminal.exe`) + Shared Read-Only Structured Agent CLI (`workctl-next.exe`).
> Preserves native PowerShell 7 / Windows PowerShell 5.1 / CMD sessions as the primary interaction surface, enhances them with non-blocking workstation management drawers, and leaves legacy `workctl`, `wsctl`, `ulvo`, `utavo`, and global PowerShell profiles untouched.

## Build and Run (Exact Commands)

```powershell
# Offline-capable restore from local NuGet cache (only needed once for xUnit test dependencies)
dotnet restore E:\Workspace\Active\WorkCtlNext\WorkCtlNext.slnx --source "$env:USERPROFILE\.nuget\packages"

# Build Release binaries (WorkCtlTerminal + WorkCtlNext have zero external NuGet dependencies)
dotnet build E:\Workspace\Active\WorkCtlNext\WorkCtlNext.slnx --no-restore -c Release

# Launch Standalone Native Windows Terminal (PowerShell 7 default, multi-tab ConPTY)
E:\Workspace\Active\WorkCtlNext\src\WorkCtlTerminal\bin\Release\net10.0-windows\workctl-terminal.exe
# Optional profile flags: --shell pwsh | --shell winps | --shell cmd | --cwd <path>

# Launch legacy in-console TUI (if desired inside an existing terminal tab)
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe

# Run Read-Only Agent CLI structured JSON queries (valid from any working directory, zero ANSI)
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe --help
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe capabilities --compact --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe context --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe project list --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe project inspect WorkCtlNext --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe projects --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe runtimes --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe utavo --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe packages --query git --limit 15 --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe guide --query ulvo --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe tasks --sort mem --limit 10 --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe tasks inspect --pid $PID --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe storage --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe network --json
E:\Workspace\Active\WorkCtlNext\src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe git --path E:\Workspace --json

# Run full verification suite (both parallel and deterministic sequential execution)
E:\Workspace\Active\WorkCtlNext\tests\WorkCtlNext.Tests\bin\Release\net10.0\WorkCtlNext.Tests.exe
E:\Workspace\Active\WorkCtlNext\tests\WorkCtlNext.Tests\bin\Release\net10.0\WorkCtlNext.Tests.exe -parallel none
```

## Architecture & Capabilities
- **Genuine Native ConPTY Terminal (`ConPtyTerminalSession` + `VtTerminalBuffer` + `TerminalCanvasControl`)**:
  - Hosts real interactive PowerShell 7 (`pwsh.exe`), Windows PowerShell 5.1 (`powershell.exe`), and CMD (`cmd.exe`) sessions via Win32 `CreatePseudoConsole` with persistent variables, working directory, native quoting/pipelines, dynamic resizing, and per-tab lifecycle isolation.
  - Full VT100/ANSI screen buffer supporting 16/256/TrueColor SGR, reverse video (`7`/`27`), alternate screen (`?1049h`/`?1049l`), DECSTBM scroll regions (`CSI r`), IL/DL/ICH/DCH line/char editing, charset designator parsing (`ESC ( B`), `OSC 0/2` window titles, and `OSC 9;9` / `OSC 7` live CWD tracking.
  - Interactive ergonomics: multi-tab bar (`+ PS`, `+ WinPS`, `+ CMD`, `Ctrl+Shift+N`, `Ctrl+Shift+W`), mouse-drag cell selection + `Ctrl+Shift+C`/`Ctrl+Shift+V` copy/paste, `Ctrl+Shift+F` in-terminal scrollback search with highlight, `Ctrl+=`/`Ctrl+-`/`Ctrl+0` font zoom, and `Shift+PageUp`/`Shift+PageDown` / wheel scrollback.
- **Non-Blocking Management Drawers (Shell Always Preserved)**:
  - **Tasks (`Ctrl+Shift+T`)**: Searchable live Windows process list via `WindowsTelemetryProvider`, click-to-inspect **Impact Preview** (`ProcessTerminationService`), graceful `WM_CLOSE`, and two-step identity-verified Force Kill.
  - **Projects & Runtimes (`Ctrl+Shift+P`)**: Live WSCTL project registry + ULVO & UTAVO status; double-click navigates active shell (`Set-Location` / `cd /d`) without auto-running project scripts.
  - **Files (`Ctrl+Shift+E`)**: Directory browser backed by `FileSystemService` + `ProtectedPathPolicy` with protection badges, folder navigation, "CD in Shell", and path copy.
  - **Packages (`Ctrl+Shift+G`)**: Read-only WinGet and Scoop inventory via `PackageProvider` with strict `[Scoop]` / `[WinGet]` separation and confirmation-gated command previews (inserts into shell without executing).
  - **Unified Guide (`Ctrl+Shift+H` / `F1`)**: Searchable `GuideCatalog` across WorkCtl, ULVO, UTAVO, WSCTL, WinGet, Scoop, PowerShell, CMD, Git, `rg`, and `fd`; double-click inserts example into shell without executing.
  - **Command Palette (`Ctrl+Shift+K`)**: Keyboard-first launcher for tabs, drawers, search, font zoom, and clipboard actions.
- **Structured Agent CLI (`AgentCli` + `CapabilityDispatcher`)**:
  - Compact zero-ANSI JSON envelopes on `stdout`, diagnostics on `stderr`, strictly `ReadOnly` (mutating and shell-execution verbs blocked with exit code `2`).

## Documentation Index
- [`docs/DESIGN_SYSTEM.md`](docs/DESIGN_SYSTEM.md)
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)
- [`docs/CAPABILITY_CONTRACTS.md`](docs/CAPABILITY_CONTRACTS.md)
- [`docs/AGENT_CLI.md`](docs/AGENT_CLI.md)
- [`docs/MANUAL_TERMINAL_ACCEPTANCE.md`](docs/MANUAL_TERMINAL_ACCEPTANCE.md)
