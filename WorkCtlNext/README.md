# WorkCtl — Native Windows ConPTY Terminal & Workstation CLI

> **Status:** `1.0.0-rc.2` (Pre-Release Candidate) — Standalone Native ConPTY Windows Terminal (`workctl-terminal.exe`) + Shared Read-Only Structured Agent CLI (`workctl-next.exe` / `wctl`).
> Preserves native PowerShell 7, Windows PowerShell 5.1, and CMD sessions as the primary interaction surface, enhances them with non-blocking workstation management drawers and read-only development service observation, and leaves legacy `workctl`, `wsctl`, `ulvo`, `utavo`, and global PowerShell profiles untouched.

## Installation (Windows 10/11 x64, .NET 10 Windows Desktop Runtime)

### Scoop (Recommended)
```powershell
scoop bucket add voidwalker-at https://github.com/Voidwalker-AT/scoop-bucket
scoop install voidwalker-at/workctl-next
```

### Portable ZIP
Download `WorkCtl-v1.0.0-rc.2-windows-x64-portable.zip` and `SHA256SUMS.txt` from GitHub Releases, verify the SHA-256 checksum, extract, and launch `workctl-terminal.exe` or `wctl.cmd`.

## Build and Test from Source

```powershell
# Build Release solution (0 warnings, 0 errors; TreatWarningsAsErrors enabled)
dotnet build WorkCtlNext\WorkCtlNext.slnx -c Release

# Run full .NET regression suite (bounded parallelism)
dotnet test WorkCtlNext\tests\WorkCtlNext.Tests\WorkCtlNext.Tests.csproj -c Release --no-build -- xUnit.MaxParallelThreads=4

# Run Python evaluator unit suite
python -m pytest WorkCtlNext\docs\eval\test_eval_scorer.py -v

# Package reproducible portable ZIP + SHA256SUMS.txt
python WorkCtlNext\packaging\build_portable_release.py --version 1.0.0-rc.2 --output-dir dist
```

## Settings Authority
- Default user settings file: `%LOCALAPPDATA%\WorkCtl\settings.json`
- Override for isolated sessions/CI: `WORKCTL_SETTINGS_PATH`

## Key Capabilities
- **Genuine Native ConPTY Terminal (`workctl-terminal.exe`)**: Hosts real PowerShell 7 (`pwsh.exe`), Windows PowerShell 5.1 (`powershell.exe`), and CMD (`cmd.exe`) sessions via Win32 `CreatePseudoConsole` with multi-tab workspaces, splits, VT100/TrueColor rendering, scrollback search, copy/paste, and font zoom.
- **Non-Blocking Management Drawers**: Tasks (`Ctrl+Shift+T`), Projects & Runtimes (`Ctrl+Shift+P`), Files (`Ctrl+Shift+E`), Packages (`Ctrl+Shift+G`), Unified Guide (`Ctrl+Shift+H`), Command Palette (`Ctrl+Shift+K`), and Development Services observation.
- **Fail-Closed Development Service Authority**: Read-only Win32 process-tree and TCP socket observation (zero HTTP probing, zero WebView2). Explicit user-triggered system browser launches require fresh `(PID, CreationTimeUtcTicks, LocalAddress, LocalPort, AddressFamily, Transport)` ownership revalidation, positive HTTP evidence, unshadowed loopback/wildcard verification, and pre-launch cancellation/context checks.
- **Structured Read-Only Agent CLI (`wctl` / `workctl-next.exe`)**: Zero-ANSI JSON envelopes on `stdout`, diagnostics on `stderr`, strictly read-only.

## Documentation Index
- [`docs/INSTALLATION_AND_PACKAGING.md`](docs/INSTALLATION_AND_PACKAGING.md)
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)
- [`docs/ARCHITECTURE_DEBT.md`](docs/ARCHITECTURE_DEBT.md)
- [`docs/CAPABILITY_CONTRACTS.md`](docs/CAPABILITY_CONTRACTS.md)
- [`docs/AGENT_CLI.md`](docs/AGENT_CLI.md)
- [`docs/SETTINGS_ARCHITECTURE.md`](docs/SETTINGS_ARCHITECTURE.md)
- [`docs/KEYBOARD_SHORTCUTS.md`](docs/KEYBOARD_SHORTCUTS.md)
- [`docs/DESIGN_SYSTEM_V2.md`](docs/DESIGN_SYSTEM_V2.md)
- [`AGENTS.md`](AGENTS.md)

## System Control Roadmap Status (R8.3)
- **SC.3.1 (Published):** Read-only native hardware/process/service visibility and mutation safety closure.
- **SC.4 / SC.4.1 / SC.4 Operator-Gate Implementation Closure (Experimental Feature Branch):** Scoped single-operation elevation broker (WorkCtl.ElevationBroker), real Named Pipe IPC launcher (NativeScopedBrokerLauncher), native Win32 elevated confirmation (Win32TrustedElevatedConfirmationProvider), protected %ProgramData% nonce store, standalone disposable qualification service (QualDisposableTestSvc), and strict fail-closed ProductionBlocked default. Live UAC / SCM qualification requires explicit operator execution per [docs/system-control/sc4_operator_elevation_qualification_plan.md](docs/system-control/sc4_operator_elevation_qualification_plan.md).
- **Upcoming:** SC.5, SC.6, SC.7 (not yet implemented).