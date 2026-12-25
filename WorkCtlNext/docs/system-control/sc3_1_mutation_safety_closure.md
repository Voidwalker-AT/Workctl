# WorkCtl R8.3 SC.3.1 ? Mutation Authorization, Process Protection, Verified Action Outcomes & Durable Lifecycle Safety Closure

## Status & Scope
- **Branch:** `feat/workctl-r83-sc-3-1-mutation-safety-closure`
- **Predecessor Commit:** `bb4f5469c543268fdf165cd0c7a339717e15af29` (`feat/workctl-r83-sc-3-native-process-port-control`)
- **Boundary:** Standard-user only (`SC.3.1` mandatory prerequisite prior to `SC.4` elevation). Zero elevation, zero UAC, zero `SeDebugPrivilege`, zero registry/WER/service/power/GPU/fan/Ollama mutations.

## Resolved Findings (`SC31-01` through `SC31-10`)
1. **`SC31-01` Cross-Process Expiring Single-Use Approval Store (`Core/MutationApprovalStore.cs`):**
   - Replaced in-process `_consumedAuthorizations` dictionary with an OS-locked (`FileShare.None`) durable JSON store (`%LOCALAPPDATA%\WorkCtlNext\state\mutation_approvals.json`, overridable via `WORKCTL_APPROVAL_STORE_PATH`).
   - Preview issues an expiring single-use `(approval_id, approval_token)` pair bound to action, PID, creation ticks, port, protocol, address family, local address, scope ID, requested priority, expected current priority, force flag, caller SID, and caller session ID.
   - `DRY_RUN` never issues approval tokens. Bare `--confirm` without valid approval fails closed (`APPROVAL_REQUIRED`).
   - Disk store persists only SHA-256 token digests verified via `CryptographicOperations.FixedTimeEquals` (zero plaintext secrets on disk or in audit logs).
   - Corrupt store fails closed (`APPROVAL_STORE_CORRUPT`) and preserves a `.corrupt.<timestamp>.json` backup.
2. **`SC31-02` Fail-Closed Process Protection (`Core/SystemMutationService.cs`, `Providers/Win32ProcessControlInterop.cs`):**
   - Unknown `IsCritical`, `ProtectionLevel`, `IsElevated`, or incomplete `CallerIdentitySnapshot.AncestryComplete` fail closed on all mutation paths (`TARGET_CRITICAL_STATUS_UNKNOWN`, `TARGET_PROTECTION_LEVEL_UNKNOWN`, `TARGET_ELEVATION_STATUS_UNKNOWN`, `CALLER_ANCESTRY_INCOMPLETE`), while read-only inspection (`proc priority <pid>`) remains functional.
3. **`SC31-03` Standard-User Caller Boundary (`Core/SystemMutationService.cs`):**
   - Rejects elevated (`ELEVATED_CALLER_DISALLOWED_IN_SC3`) or unverified (`CALLER_ELEVATION_UNKNOWN`) callers across all four SC.3 mutation paths (`proc stop`, `proc kill`, `proc priority <level>`, `port free`).
4. **`SC31-04` Exact Port Endpoint Binding, Collateral Endpoints & Honest Socket Verification (`Core/SystemMutationService.PortFree.cs`):**
   - Binds approvals to exact selected endpoint `(Protocol, AddressFamily, LocalAddress, LocalPort, ScopeId, OwningPid)`.
   - Surfaces `CollateralEndpoints` held by the same owning PID during preview.
   - Stops discarding `EnumeratePortEndpoints()` errors: handle-held revalidation failure returns `PORT_REVALIDATION_UNAVAILABLE` (zero mutation) and post-action verification failure returns `PORT_VERIFICATION_UNAVAILABLE` (never falsely claims `PROCESS_EXITED_PORT_RELEASED`).
5. **`SC31-05` Honest Priority Readback & Safe Restoration (`Core/SystemMutationService.ProcessOps.cs`):**
   - Removes `?? requestedPriority` fallback; distinguishes `VERIFIED_APPLIED`, `APPLIED_READBACK_UNAVAILABLE`, `APPLIED_READBACK_MISMATCH`, and `MUTATION_FAILED`.
   - Supports `--expected-current-priority` guard (`EXPECTED_CURRENT_PRIORITY_MISMATCH`).
   - Emits preview-first restore hints only for allowed standard-user priorities (never `High`/`RealTime`, never unapproved `--confirm`).
6. **`SC31-06` Pre-Dispatch Window Revalidation (`Providers/Win32ProcessControlInterop.cs`):**
   - `PostWmCloseToWindowsVerified` revalidates `IsWindow`, `GetWindowThreadProcessId == expectedPid`, and `ReadCreationTimeTicksOnHandle == expectedCreationTicks` immediately before each `WM_CLOSE`.
7. **`SC31-07` Durable Atomic 9-State `ProcessOwnershipLedger` (`Core/ManagedProcessLifecycle.cs`):**
   - Temp-file + `Flush(true)` + atomic `File.Move`; tracks all 9 states (`ACTIVE`, `EXIT_CONFIRMED`, `TERMINATION_UNCONFIRMED`, `ACCESS_DENIED`, `IDENTITY_UNVERIFIED`, `PID_REUSED`, `PROTECTED_RESOURCE`, `CLEANUP_PENDING`, `LEDGER_CORRUPT`); preserves corrupt backups and recovers `TERMINATION_UNCONFIRMED` on subsequent cleanup passes.
8. **`SC31-08` Strict `OwnedErrorDialogGuard` (`Core/ManagedProcessLifecycle.cs`):**
   - `InspectAndDismissOwnedErrorDialogsStrict` requires `(Pid, CreationTimeUtcTicks, FixtureId)`, `#32770`, narrow application-error classification, explicit denylist (UAC/Security/Credential/Installer/Save), pre-dispatch `VerifyDialogIdentity`, `IDCANCEL`/`WM_CLOSE` only (never blind `IDOK`), and `DO_NOT_CLOSE` default. Legacy PID-only/HWND-only dismissal is disabled.
9. **`SC31-09` Real Non-Null Desktop Inventory & Call-Site Wiring:**
   - Qualification captures non-null `windows: []` JSON arrays with `ENUMERATION_SUCCEEDED`, disposable-window + unrelated-control sensitivity proof, and explicit production/qualification call-site map.
10. **`SC31-10` Structured Command Contract Classification & Frozen Candidate Completion Eval (`Intelligence/CommandCorrectionEngine.cs`):**
    - Replaced substring heuristics with `WorkCtlCommandIntent` + `ClassifyWorkCtlCommandContract` and hardened `ViolatesSc3CorrectionSafety` against `--confirm`/`--force`/`--approval-id`/`--approval-token` injection, inspect-to-mutate conversion, and `proc stop`-to-`proc kill` escalation.

## Approval Store Security Boundary & Native Completion Limitations
- **Approval Store Boundary:** The SC.3.1 approval store is standard-user writable and guards against accidental same-user execution, replay, and argument tampering. It is **not** automatically trustworthy to an elevated SC.4 broker.
- **Native Completion Limitations:** SC.3.1 completion evaluation covers the frozen CLI completion endpoint (`workctl-next.exe complete --json`) over a 12-case confirmation corpus (`8/10` positive Top-1/Top-3/MRR due to intentional safety abstention on `C08`?`C09` destructive `--` flags; `2/2` abstention; `0` unsafe; `0` sensitive). It is not promoted to Warm IPC, native PowerShell Tab, inline predictor, or interactive acceptance claims.

## M04 Final Disposition & Permanent Hygiene Policy
- **M04 Disposition:** Production `SystemMutationService.cs` already returned structured `TARGET_CRITICAL_STATUS_UNKNOWN` without throwing. Original single-line M04 triggered an `InvalidOperationException` on the subsequent `target.IsCritical.Value` access; a dedicated regression test (`SC31_02_M04_UnknownProtectionAttributes_ProduceStructuredDenial_NoUnhandledException_NoMutation_NoApprovalBypass`) and a valid compiling fail-open M04 mutant on a disposable copy confirmed explicit assertion kill (`11/11` mutants killed, byte-exact source restoration, zero production source edits).
- **Permanent Hygiene Policy:** All future milestones enforce process hygiene (zero residual owned processes), desktop hygiene (non-null Win32 inventory + sensitivity control + zero residual owned windows/error dialogs), execution hygiene (isolated worktree, no duplicate parallel suites), and disk hygiene (post-seal cleanup of mission-owned temporary artifacts).
