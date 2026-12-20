# WorkCtl

**WorkCtl** is a native Windows ConPTY terminal (`workctl-terminal.exe`) and structured read-only workstation CLI (`wctl` / `workctl-next.exe`) built on .NET 10.

> **Current Status:** `1.0.0-rc.2` (Pre-Release Candidate — Windows 10/11 x64, .NET 10 Windows Desktop Runtime).
> Preserves native PowerShell 7, Windows PowerShell 5.1, and CMD sessions as the primary workspace while adding non-blocking workstation management drawers, read-only development service observation, and fail-closed loopback browser launch authorization.

![WorkCtl Native Terminal](WorkCtlNext/docs/images/workctl-terminal-main.png)

## Quick Install (Windows)

### Scoop (Recommended)
WorkCtl is published as `workctl-next` in the `voidwalker-at` Scoop bucket so it coexists cleanly alongside legacy `workctl.cmd` shims:

```powershell
scoop bucket add voidwalker-at https://github.com/Voidwalker-AT/scoop-bucket
scoop install voidwalker-at/workctl-next
```

### Portable ZIP
1. Download `WorkCtl-v1.0.0-rc.2-windows-x64-portable.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/Voidwalker-AT/Workctl/releases).
2. Verify the SHA-256 checksum:
   ```powershell
   Get-FileHash .\WorkCtl-v1.0.0-rc.2-windows-x64-portable.zip -Algorithm SHA256
   ```
3. Extract and launch `workctl-terminal.exe` or `wctl.cmd`.

## Key Features
- **Native ConPTY Terminal (`workctl-terminal.exe`)**: Multi-tab and split workspaces hosting real `pwsh.exe`, `powershell.exe`, and `cmd.exe` sessions with VT100/TrueColor rendering, scrollback search (`Ctrl+Shift+F`), copy/paste, and font zoom.
- **Non-Blocking Management Drawers**:
  - Tasks (`Ctrl+Shift+T`), Projects & Runtimes (`Ctrl+Shift+P`), Files (`Ctrl+Shift+E`), Packages (`Ctrl+Shift+G`), Unified Guide (`Ctrl+Shift+H`), Command Palette (`Ctrl+Shift+K`), and Development Services.
- **Fail-Closed Development Service Authority**:
  - Read-only Win32 process-tree and TCP socket observation (`GetExtendedTcpTable`); zero active HTTP probing and zero WebView2.
  - Explicit user-triggered system browser launches require fresh `(PID, CreationTimeUtcTicks, LocalAddress, LocalPort, AddressFamily, Transport)` ownership revalidation, positive HTTP evidence, unshadowed loopback/wildcard verification, and pre-launch cancellation/context checks.
- **Structured Read-Only Agent CLI (`wctl` / `workctl-next.exe`)**: Zero-ANSI JSON envelopes on `stdout` (`wctl --version`, `wctl capabilities --compact --json`, `wctl context --json`, `wctl utavo --json`).
- **Settings Authority**: `%LOCALAPPDATA%\WorkCtl\settings.json` (overridable via `WORKCTL_SETTINGS_PATH`).

## Repository Layout
- `WorkCtlNext/` — Active .NET 10 Windows Terminal, CLI, PowerShell Predictor, xUnit suite, Python evaluator suite, documentation, and reproducible packaging (`packaging/build_portable_release.py`).
- `workctl/` — Preserved legacy PowerShell workstation control scripts.
- `wsctl/` — Preserved workspace control tooling.

## Build & Verify from Source
```powershell
dotnet build WorkCtlNext\WorkCtlNext.slnx -c Release
dotnet test WorkCtlNext\tests\WorkCtlNext.Tests\WorkCtlNext.Tests.csproj -c Release --no-build -- xUnit.MaxParallelThreads=4
python -m pytest WorkCtlNext\docs\eval\test_eval_scorer.py -v
```

## Documentation & Governance
- [Installation & Packaging](WorkCtlNext/docs/INSTALLATION_AND_PACKAGING.md)
- [Architecture](WorkCtlNext/docs/ARCHITECTURE.md) & [Architectural Debt](WorkCtlNext/docs/ARCHITECTURE_DEBT.md)
- [Security Policy](SECURITY.md)
- [Contributing](CONTRIBUTING.md) & [Engineering Governance (`AGENTS.md`)](AGENTS.md)
- [Changelog](CHANGELOG.md)
- [License (MIT)](LICENSE)
