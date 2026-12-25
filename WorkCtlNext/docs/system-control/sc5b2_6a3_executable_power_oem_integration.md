# WorkCtl R8.3 ? SC.5B.2 & SC.6A.3: Executable Native Power Control & Production OEM Telemetry Integration

## 1. Mission Scope & Architectural Boundaries
- **Branch:** `feat/workctl-r83-sc-5b2-6a3-executable-power-oem-integration`
- **Published Predecessor:** `8f50c7dbdd0a65e4133528edfde55fb12ac2be1a` (`feat/workctl-r83-sc-5b1-6a2-power-control-oem-telemetry`)
- **Protected Active Source:** `E:\Workspace\Active\WorkCtlNext` (untouched)
- **Installed Release:** `WorkCtl 1.0.0-rc.3` (untouched)
- **Live Mutation Boundary:** Zero live workstation mutations performed during qualification (`LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`).

## 2. Closed External Audit Findings
- **PC-01 (Authoritative Rollback Ownership):** `PowerModeMutationService` records authoritative owned outcomes (`AppliedVerified` and confirmed `PartiallyApplied`) in `_authoritativeOperations`, binds rollback HMAC-SHA256 digests to `OperationId`, `ProviderIdentity`, `Scope`, `TargetModeGuid`, `OutcomeKind`, original/verified GUIDs, and expiry, and rejects forged, modified, cross-instance, unowned, or replayed rollback outcomes.
- **PC-02 (Dispatch-Time Authorization Recheck):** Re-verifies authorization expiry and cancellation immediately before native write dispatch (after async pre-write revalidation) on both forward mutation and rollback.
- **PC-03 (Rollback Reconciliation Parity):** `ReconcileRollbackAfterUncertainDispatchAsync` reconciles rollback exceptions, cancellations, permission denials, and concurrent external changes with full parity to forward mutation.
- **PC-04 (No Inferred Ownership on Partial Application):** Requires confirmed per-scope native write evidence (`Attempted && Succeeded`) before marking `OwnershipVerified=true`; matching observed state alone never grants WorkCtl ownership.
- **PC-05 / PC-06 & Bounded Retention:** Documents cooperative 2-second reconciliation deadline semantics, pins the native effective-power-mode callback delegate/context if unregister fails (`LeakedEffectiveCallbackPinCount`), and enforces bounded TTL pruning on `_consumedOperations`, `_consumedRollbacks`, and `_authoritativeOperations` without evicting unexpired tickets.
- **OEM-01..OEM-04 (Production OEM Telemetry Integration):**
  - Opt-in `WorkCtlSettings.Observability.OmenMonFanPipe` (`Enabled=false` by default) wired into `workctl hardware fan --json` (`fan.status`).
  - Authenticates connected pipe server PID, executable path, and SHA-256 via Win32 `GetNamedPipeServerProcessId`; never trusts JSON `"provider"` field (`PROVIDER_IDENTITY_UNVERIFIED` on mismatch).
  - Accepts upstream `seakyy/OmenMon-Reborn` v1.5.0?v1.6.2 JSON-line frame (`{"cpu":4022,"gpu":3623}\n`) while honestly reporting `FreshnessStatus="UNKNOWN_OBSERVATION_FRESHNESS"` when provider timestamp is absent; rejects duplicate JSON keys, invalid timestamp types, and missing newline terminators.
  - Separates board compatibility (`8C3F` HP Victus 15, upstream v1.6.1/v1.6.2) from live verification (`LIVE_OEM_PROVIDER_NOT_CONNECTED`).
- **NI-P03 (Power-Hint Cache Refresh Separation):** Separates `LastRefreshAttemptUtc` and retry backoff from `LastSuccessfulObservationUtc` so failed refreshes never refresh observation freshness.
- **EV-03 (Primary Evidence Preservation):** Preserves raw Release build logs, targeted TRX, disjoint partitioned full regression TRX, Python evaluator output, raw benchmarks, raw Git byte-exact staged/published patches, frozen candidate, retained operator qualification bundle, and single fresh-context blind adversarial review.

## 3. Executable Operator Entrypoints
- `workctl power mode preview <target> [--ac|--dc|--both] [--rehearsal] [--json]` (read-only, 0 native writes)
- `workctl power mode qualify <target> [--ac] [--rehearsal] [--json]` (single-session interactive preview -> typed `APPLY <Mode> <Scope>` confirmation -> verification -> typed `RESTORE <orig>` confirmation -> verification; rejects `--yes` as `SILENT_AUTO_APPROVAL_FORBIDDEN`, rejects non-interactive stdin, and blocks live writes under shipped defaults `productionMutationEnabled=false`, `allowBothScopeProductionMutation=false`).
