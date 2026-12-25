# WorkCtl R8.3 SC.3 Implemented Capabilities

## Scope & Architecture Integration
SC.3 introduces WorkCtl's first native, strictly non-elevated system mutation capabilities inside the existing architecture (`CapabilityRegistry`, `CapabilityDispatcher`, `AgentCli`, `ProcessRunner`, `CommandKnowledgeCatalog`, `StructuredCompletionService`, `CommandCorrectionEngine`, and `WorkCtlTelemetryLogger`) with **zero** competing control engines and **zero** new NuGet packages (pure native Win32 P/Invoke: `kernel32.dll`, `user32.dll`, `iphlpapi.dll`, `advapi32.dll`).

## Implemented Commands
1. `workctl proc stop <pid> [--dry-run] [--confirm] [--expected-creation-ticks <ticks>] [--timeout-ms <ms>] [--json] [--pretty]`
   - Opens a handle-verified process identity (`OpenProcess`, `GetProcessTimes`, `QueryFullProcessImageNameW`), verifies current-session ownership and non-protected status, enumerates top-level visible windows for the PID, and sends graceful `WM_CLOSE` via `PostMessageW`.
   - For non-GUI / console processes with no top-level window, returns `GRACEFUL_STOP_UNSUPPORTED` without broadcasting `Ctrl+C` and without auto-escalating to `TerminateProcess`.
2. `workctl proc kill <pid> [--dry-run] [--confirm] [--expected-creation-ticks <ticks>] [--timeout-ms <ms>] [--json] [--pretty]`
   - Explicit forced termination via `TerminateProcess` on the same open, identity-verified handle, followed by bounded `WaitForSingleObject` exit confirmation (`PROCESS_EXITED` vs `PROCESS_EXIT_UNCONFIRMED`).
3. `workctl proc priority <pid> [<level>] [--dry-run] [--confirm] [--expected-creation-ticks <ticks>] [--json] [--pretty]`
   - Read-only inspection when `<level>` is omitted (`READ_ONLY`, no confirmation required).
   - Guarded priority mutation when `<level>` is supplied; accepts only `Idle`, `BelowNormal`, `Normal`, `AboveNormal` and rejects `High` and `RealTime` fail-closed.
   - Captures `previousPriority` and emits a concrete reversible `restoreCommand` (`workctl proc priority <pid> <previous> --confirm --expected-creation-ticks <ticks>`).
4. `workctl port free <port> [--protocol tcp|udp] [--family ipv4|ipv6] [--address <ip>] [--pid <pid>] [--force] [--dry-run] [--confirm] [--expected-creation-ticks <ticks>] [--timeout-ms <ms>] [--json] [--pretty]`
   - Defaults to TCP `LISTEN` sockets; rejects `TIME_WAIT`, kernel PIDs (`0`, `4`), and non-listeners by default; returns `AMBIGUOUS_TARGET` on multi-owner or multi-binding ambiguity unless disambiguated.
   - Revalidates the live socket table **while holding the open verified process handle** (`TARGET_CHANGED` on race/rebind).
   - Reports explicit post-action verification: `PROCESS_EXITED_PORT_RELEASED`, `PROCESS_EXITED_PORT_REBOUND`, `PROCESS_EXITED_PORT_STILL_PRESENT`, `PROCESS_EXIT_UNCONFIRMED`, or `TARGET_CHANGED`.

## Authorization, Identity, Safety & Audit Invariants
- **Dispatcher Policy Mode**: `DispatcherPolicyMode.GuardedSystemControl` gates mutations in `CapabilityDispatcher` while preserving `DispatcherPolicyMode.ReadOnly` as strictly read-only.
- **Authorization Gate**: Mutating commands default to safe `DRY_RUN_PREVIEW` (`--dry-run` or no `--confirm`). Execution requires `--confirm` **and** `--expected-creation-ticks <ticks>` (bare `--confirm` without identity binding is rejected with `CONFIRMATION_REQUIRED` / `IDENTITY_BINDING_REQUIRED`).
- **Fail-Closed Protected-Process Policy**: Blocks PID `0`, `4`, current `workctl` process, parent/ancestor processes, Windows system/security binaries (`csrss`, `lsass`, `wininit`, `winlogon`, `services`, `smss`, `svchost`, `dwm`, `explorer`, `spoolsv`, `msmpeng`, etc.), cross-session/service-hosted targets, and `System32`/`SysWOW64` core paths. Fails closed when image path or session cannot be verified.
- **CLI Output (`ENTRY-10` Closure)**: Omitting `--json`/`--pretty` renders concise ANSI-free human-readable text; passing `--json`/`--pretty` emits strict ANSI-free JSON envelopes.
- **Privacy-Safe Audit Trail**: Every preview, denial, execution, and failure logs structured redacted metadata through `WorkCtlTelemetryLogger` (`SystemMutationAudit`).
- **SC.2 Entry-Gate Hardening (`ENTRY-SC3-01`..`ENTRY-SC3-14`)**: Closed observational vs mutation-authoritative socket attribution, bounded 64-entry FIFO submission-sequence anti-eviction, bounded `ProcessRunner` NVML invocation with streaming stdout/stderr caps and explicit exit confirmation, multi-instance WDDM LUID summation and partial error preservation, complete `EnumServicesStatusExW` enumeration with fail-closed `IsComplete`, `Unknown` vs `NoBattery` distinction, clarified disk quota notes, raised service hint cap (`512`), causal documentation of parallel timing tests, and canonical roadmap reconciliation.


## Process, Terminal & Error-Dialog Lifecycle Remediation (Mandatory Policy)
All SC.3 and subsequent WorkCtl milestones enforce the following native Windows process and terminal hygiene invariants (`WorkCtlNext.Core.ManagedProcessLifecycle`):
1. **ConPTY Teardown Ordering:** Every `ConPtyTerminalSession` MUST terminate its child process tree via a per-session `DisposableProcessJob` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) and confirm exit (bounded wait) **before** invoking `ClosePseudoConsole`, preventing ConDrv teardown mid-`DllMain` (`0xC0000142` / `STATUS_DLL_INIT_FAILED`).
2. **Child-Scoped Error Mode (No Global OS/Registry/WER Edits):** Child creation (`CreateProcessW` / `Process.Start`) MUST execute inside `ManagedProcessLifecycle.EnterChildErrorModeScope()` (`SetThreadErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX)` restored immediately on scope exit) so fatal child init failures return structured exit codes instead of blocking behind modal `Application Popup` dialogs.
3. **Headless Default:** `TerminalSession` defaults to `CreateNoWindow = true` whenever `ManagedProcessLifecycle.HasConsoleWindow()` is `false` (headless/automated/test runs), preventing stray desktop console windows.
4. **Durable Ownership & Strict Refusal Boundaries:** `ProcessOwnershipLedger` tracks mission-owned disposable PIDs with 100ns UTC creation ticks and refuses to touch reused PIDs or shared/operator hosts (`WindowsTerminal`, `explorer`, `Code`, `Antigravity`). `OwnedErrorDialogGuard` dismisses only `#32770` error dialogs positively linked to an owned PID and refuses (`DO_NOT_CLOSE`) all unrelated or ambiguous windows.

### Permanent Hygiene Policy (SC.3–SC.9)
- **Process Hygiene:** Every bounded CLI runner (`ProcessRunner`) and ConPTY shell (`ConPtyTerminalSession`) binds only its own short-lived child tree to `DisposableProcessJob` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), never attaching detached/interactive/persistent operator apps; actual process exit is verified via handle/creation-time identity rather than assumed.
- **Desktop Hygiene:** Headless launches default to `CreateNoWindow = true` when `!ManagedProcessLifecycle.HasConsoleWindow()`; `OwnedErrorDialogGuard` requires positive owned-PID match and refuses (`DO_NOT_CLOSE`) unrelated/ambiguous windows or shared `WindowsTerminal.exe` hosts; actual window closure and socket release are verified via before/after inventories.
- **Execution Hygiene:** Child creation executes inside thread-scoped `EnterChildErrorModeScope()` (restored immediately on dispose; zero global/registry/WER changes) while preserving observable initialization failure reporting (`INITIALIZATION_SUCCEEDED`, `INITIALIZATION_FAILED_NO_DIALOG`, `INITIALIZATION_FAILED_DIALOG_DISMISSED`, `INITIALIZATION_UNVERIFIED`) and connector interruption recovery via durable `ProcessOwnershipLedger`.
- **Disk Hygiene:** Disposable worktrees, temporary qualification scripts, and scratch logs are inventoried and removed post-seal with actual bytes reclaimed recorded outside the sealed archive, while preserving canonical source, frozen candidates, historical archives, and shared caches.
