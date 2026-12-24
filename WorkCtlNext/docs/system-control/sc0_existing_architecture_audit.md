# WorkCtl SC.0 Existing Command & Provider Architecture Audit

- **Provenance**: `READ_ONLY_HOST_VERIFIED` (inspected against NI.1 commit `ad94946ee4e5496fa0a006b57f8522280939dd86`)
- **Objective**: Map existing WorkCtl routing, IPC safety gates, and Windows providers so SC.1?SC.7 extend the existing architecture cleanly without creating parallel engines.

## 1. Audited Entry Points & Callsites
1. **`WorkCtlNext/src/WorkCtlNext/Program.cs` (L7?58)**: Top-level dispatcher selecting between Agent CLI, Live IPC CLI, and Interactive TUI.
2. **`WorkCtlNext/src/WorkCtlNext/Cli/AgentCli.cs` (L70?120)**: Maps CLI verbs (`tasks`, `processes`, `storage`, `network`, `health`, `context`, `capabilities`, `complete`, `knowledge`) to canonical capability IDs (`windows.processes`, `windows.storage`, `windows.network`, etc.) and hard-blocks mutating capabilities (`fs.delete`, `tasks.terminate`, `shell.exec`) with `POLICY_BLOCKED`.
3. **`WorkCtlNext/src/WorkCtlNext/Cli/LiveIpcCliRouter.cs` (L13?190)**: Parses live IPC commands with safety flags (`--json`, `--confirm`, `--expected-revision`, `--request-id`, `--force`).
4. **`WorkCtlNext/src/WorkCtlNext/Core/CapabilityDispatcher.cs` (L63?1541)**: Single deterministic dispatch hub across all providers.
5. **`WorkCtlNext/src/WorkCtlNext/Terminal/TuiApp.Commands.cs` (L771?1120)**: Interactive TUI command switch already exposing `tasks`, `kill`, `perf`, `storage`, `network`, `apps`, `health`, `capabilities`.
6. **`WorkCtlNext/src/WorkCtlNext/Ipc/IpcProtocol.cs` (L8?81)** & **`WorkCtlNext/src/WorkCtlTerminal/Ipc/TerminalIpcActionHost.cs` (L19?400)**: Named-pipe IPC with `MUTATION_DISABLED`, `CONFIRMATION_REQUIRED`, `STALE_STATE_REVISION`, `DUPLICATE_REQUEST_ID`, and policy-epoch gating.
7. **`WorkCtlNext/src/WorkCtlNext/Providers/WindowsMachineProvider.cs`** & **`WindowsTelemetryProvider.cs`**: Existing native Windows data providers; SC.1 will refactor and extend these rather than introducing a competing telemetry stack.

## 2. Architectural Gaps Identified for SC.1?SC.7
- No unified `ISystemControlProvider` capability/degradation contract yet.
- No WDDM GPU counter provider or Optimus D3cold-safe fallback yet.
- No port-to-PID mapping (`port who`) or structured Windows Service inspection (`svc list/inspect`) yet.
- No isolated elevated broker pattern for `PrivilegedMutation` operations (SC.4+).
- No structured audit log for privileged or destructive system actions.
