# WorkCtl R8.3 SC.4 ? Scoped Elevation Broker & Native Windows Service Control

## 1. Purpose & Non-Goals
SC.4 establishes WorkCtl's **scoped elevation contract** and **native Windows service control** (`svc.dependencies`, `svc.start`, `svc.stop`, `svc.restart`, `elevate.status`, `elevate.doctor`) while preserving the non-negotiable security invariant: **WorkCtl never becomes an always-elevated terminal or unrestricted administrator shell**.

### Explicit Qualification Status (Unattended SC.4 Gate)
- `LIVE_UAC_QUALIFICATION`: `NOT_EXECUTED` (requires explicit operator authorization and interactive UAC consent)
- `LIVE_PRIVILEGED_SERVICE_MUTATION`: `NOT_EXECUTED` (zero production services mutated; zero disposable services installed)
- `PROTECTED_BROKER_DEPLOYMENT`: `NOT_QUALIFIED` (requires admin-owned protected install directory outside user-writable paths)

## 2. Predecessor Entry Closure (ENTRY-01 through ENTRY-08)
All eight SC.3.1 predecessor audit findings are closed in SC.4:
- **ENTRY-01**: Raw approval tokens removed from `confirmationCommandHint` (`<approval-token>` placeholder); central `ApprovalTokenRedactor` redacts and scans nested JSON, CLI hints, arguments, exceptions, audit logs, completion context, and evidence bundles with negative-control canary verification.
- **ENTRY-02**: Cross-process named `Mutex` + crash-safe atomic temp-file swap (`File.Move(overwrite: true)`) + in-lock `_clock()` capture + explicit size/entry/token/retention bounds (`512 KB`, `256` entries, `256` char token cap, `24h` retention, `5s` lock timeout) and explicit `ApprovalStoreHealthState` (`MissingStore`, `ValidEmptyStore`, `ValidPopulatedStore`, `CorruptedStore`, `InterruptedPersistence`, `AccessDenied`, `UnavailableStorage`).
- **ENTRY-03**: `ScopeMatches` symmetrically validates `OriginalPriority` and `ExpectedCurrentPriority`; priority restoration commands bind `--expected-creation-ticks`, verified original priority, observed current priority, and verified post-action readback.
- **ENTRY-04**: `ManagedProcessLifecycle` keeps `ACCESS_DENIED` and `IDENTITY_UNVERIFIED` visible in `GetUnresolvedResources()` (never counted as completed cleanup) and adds cross-process named `Mutex` synchronization, `ReloadMergedLocked()`, and `retryUnresolved`.
- **ENTRY-05**: `CommandCorrectionEngine` adds the `wctl` alias, splits `svc` and `power` into distinct inspect vs mutation families, and blocks read-only-to-mutating rewrites, `svc start -> svc restart`, and flag injection (`--execute`, `--elevate`, `--confirm`, `--force`, `--approval-token`).
- **ENTRY-06**: `WorkCtl.ElevationBroker` is compiled as a minimal standalone executable with zero shell/script execution paths and explicit `--self-check` (`realElevationAllowed: false` outside protected deployment).
- **ENTRY-07 / ENTRY-08**: Predecessor TRX count (1102 vs 1103) and M04 (`CS8629`) reconciled in `sc4_predecessor_independent_audit.md`; all SC.4 security mutants compile cleanly (`0 Warning(s), 0 Error(s)`) and are killed by their intended assertions.

## 3. Architecture & Threat Model
### 3.1 Token & Elevation Inspection (`elevate.status`, `elevate.doctor`)
Uses native Win32 `OpenProcessToken` + `GetTokenInformation` (`TokenElevation`, `TokenElevationType`, `TokenIntegrityLevel`) and read-only Windows Sudo inspection (`%SystemRoot%\System32\sudo.exe` + `HKLM` configuration key). Never modifies UAC or Windows Sudo settings.

### 3.2 Broker Trust Boundary (`WorkCtl.ElevationBroker` & `BrokerTrustValidator`)
- Single-operation-per-launch enforcement (`Interlocked.Exchange` rejects concurrent or second requests).
- Strict capability allowlist (`svc.start`, `svc.stop`, `svc.restart` only) and protocol version check (`workctl-broker/1.0`).
- Local-only Named Pipe framing (`MaxFrameBytes = 65536`, duplicate JSON key rejection, strict unknown-field rejection).
- Caller binding: verifies caller SID, session ID, PID, request expiration, bounded lifetime, and single-use nonce replay cache.
- Protected deployment gate: refuses real elevation (`BROKER_REAL_ELEVATION_BLOCKED`) unless the broker binary resides in an admin-protected directory not writable by `Users`, `Authenticated Users`, or `Everyone`.

### 3.3 Native Windows Service Control & Conservative Protection Policy
Uses native SCM (`OpenSCManagerW`, `OpenServiceW`, `QueryServiceStatusEx`, `QueryServiceConfigW`, `EnumDependentServicesW`, `StartServiceW`, `ControlService`) with minimum required access rights:
- Preview-first by default (`--dry-run` / preview emits zero native mutations).
- Strict canonical service-name validation (rejects display names, wildcards, whitespace, or ambiguous targets).
- `ServiceProtectionPolicy` fails closed whenever config or dependent metadata is unavailable, and blocks kernel/FS drivers, Boot/System startup services, system-process services, protected core Windows/security services, security/agent prefixes, and operator-protected services.
- Dependency & state checks: `svc.stop` / `svc.restart` block when active dependent services exist or `SERVICE_ACCEPT_STOP` is absent; `svc.start` blocks on `Disabled` services or stopped dependencies.
- Bounded checkpoint/wait-hint verification with honest outcomes: `VERIFIED_DESIRED_STATE`, `ALREADY_IN_DESIRED_STATE`, `PARTIAL_RESTART_FAILED`, `TIMED_OUT_UNVERIFIED`, `CANCELLED_BEFORE_AUTHORIZATION`, `CANCELLED_BEFORE_DISPATCH`, `CANCELLED_AFTER_DISPATCH`.

## 4. Reconciled SC.0 Roadmap Preservation
SC.4 preserves the full R8.3 roadmap without dropping or collapsing downstream milestones:
- **SC.4** (Current): Scoped elevation broker contract, native Windows service control (`svc.*`, `elevate.*`), ENTRY-01..ENTRY-08 closure.
- **SC.5**: Power plan & thermal/battery control (preserving `PowerInspect` vs `PowerMutation` split).
- **SC.6**: GPU, cooling, and supported OEM hardware observability/control.
- **SC.7**: Unified workstation orchestration & operator-approved privileged workflows.
- **F2?F12 / R8.2**: All existing workspace, terminal, predictor, and intelligence capabilities remain intact and verified by the full 1,111-test regression suite.

---

## Operator-Path Correction Addendum (`OG-01`?`OG-08`)

- **`OG-01` (Orthogonal Trust States):** Separated `ProtectedDeploymentMetadataVerified`, `RestrictedQualificationEligible`, `RestrictedQualificationAuthorized`, `LiveQualificationCompleted`, and `GeneralProductionExecutionAuthorized`. Restricted qualification is reachable on verified protected deployments while general production execution remains strictly blocked (`IsTrustedForRealElevation = false`).
- **`OG-02` (Production CLI Entry Point):** Added explicit `workctl-next svc start|stop|restart QualDisposableTestSvc --execute --qualify-disposable-service --json` routing through `AgentCli` -> `CapabilityDispatcher` -> `NativeServiceControlService` -> `NativeScopedBrokerLauncher` with strict exit-code propagation (`0` only on verified desired/already state AND `ExitVerified`).
- **`OG-03` (Verified Disposable Executable Identity):** Replaced substring path checks with `DefaultQualificationExecutableVerifier` enforcing exact canonical path, zero arguments, zero reparse points, protected storage, SHA-256 content identity, `NT AUTHORITY\LocalService`, `Manual`, `WIN32_OWN_PROCESS`, `NONE` launch protection, `0` dependencies, and post-confirmation / post-stop drift revalidation.
- **`OG-04` (Exclusive Broker Scope):** Enforced `enforceExclusiveQualificationScope: true` unconditionally in `WorkCtl.ElevationBroker`, requiring both `--qualification-mode` and `--interactive-confirm` on production `--pipe`.
- **`OG-05` (Dual-Peer IPC Verification):** Added `IpcSecurity.TryVerifyConnectedBrokerServer` (`GetNamedPipeServerProcessId` + `GetProcessTimes` + `QueryFullProcessImageNameW`) before transmitting any request bytes, plus bounded connect/response deadlines and response field verification.
- **`OG-06` (Bounded Confirmation & Process Lifecycle):** Replaced unbounded confirmation wait with thread-scoped `WM_CLOSE` watchdog (`min(ExpiresAtUtc - now, 45s)` + `CancellationToken`) and removed fabricated `DateTime.UtcNow.Ticks` fallback in native process spawning.
- **`OG-07` (Established Nonce-Store Production Wiring):** Added `--init-nonce-store` / `BrokerNonceStore.InitializeProtectedStore()`, ancestor directory protection checks, and `requireEstablishedStore: true` in production `--pipe`.
- **`OG-08` (Executable Runbook):** Updated `sc4_operator_elevation_qualification_plan.md` to match the exact production CLI, `--init-nonce-store`, service setup, negative controls, and teardown contract.
