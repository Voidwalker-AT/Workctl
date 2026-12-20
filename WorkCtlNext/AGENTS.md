# WorkCtl Engineering Governance (`AGENTS.md`)

All human and AI contributors modifying WorkCtl MUST follow these permanent engineering rules.

## 1. Modular-Monolith Architecture Rules
1. **Preserve the 3-Project Dependency DAG**: `WorkCtlTerminal -> WorkCtlNext -> WorkCtl.Predictor`. Never introduce project-reference cycles (`AR10`).
2. **Keep Core Domain UI-Free**: `WorkCtlNext` and `WorkCtl.Predictor` MUST NOT reference WPF (`PresentationFramework`, `PresentationCore`, `WindowsBase`), `WorkCtlTerminal`, or `WebView2` (`AR01`).
3. **Keep Terminal Engine Model-Free**: `WorkCtlNext.TerminalEngine` MUST NOT depend on `WorkCtlNext.Assistant`, Ollama, or any LLM inference backend (`AR02`).
4. **Keep Deterministic Baseline Always Functional**: Startup, terminal, workspaces, completion, and service observation MUST work when local LLMs, Laya, or external providers are disabled or absent (`AR03`, `AR12`).
5. **No Upward Domain Dependencies**: `DevelopmentServiceObservation`, `DevelopmentServiceActionAuthority`, and `DevelopmentServiceExperience` MUST NOT import `WorkCtlNext.Assistant` or WPF controls (`AR04`). Place shared low-level utilities (e.g. `SensitiveTextRedactor`) in `WorkCtlNext.Core`.
6. **Single Authority for Ownership, Preview & Browser Launch**: Never duplicate Win32 process/TCP enumeration in UI or preview layers (`AR05`). Route all browser launch authorization through `IEndpointActionAuthority` (`DevelopmentServiceActionAuthority`), require fresh authoritative `EndpointRevalidationContext` snapshots (never synthetic snapshots or legacy boolean-only callbacks), verify unshadowed wildcard-to-loopback mapping from the live OS TCP table, enforce pre-launch cancellation/context checks, and invalidate previews on full authoritative endpoint identity (`AR06`, `AR09`).
7. **No Synchronous Discovery or PATH Scanning on UI Thread**: UI surfaces and `UpdateSessionEffectivePath` MUST NOT perform synchronous repository discovery or filesystem PATH scanning on the WPF dispatcher or keystroke path (`AR07`).
8. **Strict Readiness Stage Contract**: `TryAwaitOrRefreshPreparedSnapshotAsync` and `IntelligenceIpcHandler` MUST NEVER report `IntelligenceSnapshotStatus.Ready` for manifest-dependent (`WorkspaceEnriched`) requests when only `ProviderReady` is available.
9. **Centralize External Provider Authority**: All `wsctl`, `ulvo`, `utavo`, and `git` integration stays in `WorkCtlNext.Providers` and `WorkCtlNext.Intelligence` behind executable provenance checks (`AR08`, `AR11`).
10. **No Oversized Accumulation**: Do not add new domain logic into `MainWindow.*.cs` or existing >1,500-LOC coordinator classes when a cohesive domain class in `WorkCtlNext` is appropriate.

## 2. Verification & Evidence Rules
11. **Zero Warnings, Zero Errors**: Production Release builds (`WorkCtl.Predictor`, `WorkCtlNext`, `WorkCtlTerminal`) must succeed with `0 Warning(s), 0 Error(s)`.
12. **Zero Skipped or Weakened Tests**: Never weaken assertions, skip failing tests, or hide regressions to obtain a green run. Fix root causes cleanly.
13. **Honest Evidence Provenance**: Label verification claims accurately (`OBSERVED`, `DERIVED`, `PARTIAL`, `PENDING_OPERATOR`, `BLOCKED_NOT_EXECUTED`). Never fabricate screenshots, soak durations, UTAVO runs, or benchmark numbers.
14. **Preserve Protected Boundaries**: Never modify external tool installations (`ULVO`, `UTAVO`, `WSCTL`, `Laya`), legacy `workctl.cmd`, global PATH, PowerShell profiles, or unrelated operator files during WorkCtl development.
