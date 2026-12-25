# WorkCtl R8.3 — SC.5B.1 Verified Native Power Control, SC.6A.2 OEM Telemetry Integration & Native Intelligence Hot-Path Correction

## 1. Mission Scope & Safety Boundaries
- **Branch:** `feat/workctl-r83-sc-5b1-6a2-power-control-oem-telemetry`
- **Predecessor:** `830e26abfefc204389fd45fbfd68bf3b17bba103` (`feat/workctl-r83-sc-5b-6a1-native-power-oem-qualification`)
- **Production Mutation Defaults:** `productionMutationEnabled = false`, `allowBothScopeProductionMutation = false`.
- **Non-Goals:** No SC.4 broker redesign (`TC-01`..`TC-06` preserved), no live host power-mode/power-plan mutations in this mission, no Windows Sudo enablement, no UAC prompts, no `OmenMon.exe` launch, no kernel driver installation/load, no EC writes, no `HPOmenCap` service modification.

## 2. External Audit Findings Closed (`PM-01`..`PM-06`, `NI-P01`, `NI-P02`, `EV-01`, `EV-02`)
| Finding | Defect Closed | Primary Verification |
|---|---|---|
| `PM-01` | Mandatory fresh `recheck.Success` validation before dispatch (including `NO_OP` drift rejection) | `PM01_RecheckReadFailsWithMatchingGuids_RefusesDispatchWithZeroWrites`, `PM01_NoOpPreviewWithDriftBeforeExecute_RefusesAsStateChanged` |
| `PM-02` | Explicit `PowerModeOutcomeKind` (`NOT_DISPATCHED`, `APPLIED_VERIFIED`, `PARTIALLY_APPLIED`, `NOT_APPLIED_VERIFIED`, `UNKNOWN_OUTCOME`, `EXTERNAL_CHANGE_DETECTED`), per-scope `PowerModeScopeWriteResult`, `AllowBothScopeProductionMutation = false` | `PM02_BothScope_AcSucceedsDcFails_*`, `PM02_BothScope_AcFails_*`, `PM02_BothScope_CancelledBetweenAcAndDc_*`, `PM02_NativeProvider_RefusesBothScopeProductionByDefault` |
| `PM-03` | Ownership-verified `RollbackAsync` refusing to overwrite concurrent external changes; explicit OS compare-and-set race disclosure | `T15_Rollback_ConcurrentExternalChange_RefusesToOverwrite`, `PM03_Rollback_ExternalChangeBeforeRollback_RefusesToOverwrite` |
| `PM-04` | Per-instance HMAC-SHA256 `BindingDigest`, `PowerModeAuthorizationTicket`, `PowerModeRollbackAuthorization`, TTL expiry, and anti-replay `_consumedOperations` checked prior to revalidation | `PM04_AuthorizationBinding_RejectsTamperedExpiredMismatchedAndReplayedTickets` |
| `PM-05` | Strict `IsSupportedRestorableModeGuid` reversibility gate blocking unknown/unsupported original GUIDs; safe `EffectiveModeCallbackState` unregister lifetime | `PM05_Preview_UnsupportedOriginalGuid_BlockedAsUnrestorable` |
| `PM-06` | Bounded 2s reconciliation read after uncertain/failed/cancelled/throwing dispatch; attempted scope write receipt populated on provider exception | `PM06_ProviderThrowsAfterApplyingWrite_*`, `PM06_ProviderThrowsAndReconciliationReadFails_*` |
| `NI-P01` | Non-blocking immutable snapshot hot path for `GetCachedPowerPlanHints` and `GetCachedPowerModeHints` with coalesced background refresh and failure TTL stamping (zero synchronous provider calls on hot path) | `Sc5b1NativeIntelligenceHotPathTests` (`NI_P01_*`) |
| `NI-P02` | Single consistent `GetPowerModeStatus()` snapshot shared by `GetPowerModeList`, `GetPowerModeInspect`, and `RefreshPowerModeHintsSync()`; documented modes distinguished from verified writable capability | `NI_P02_PowerModeListAndInspect_DistinguishDocumentedFromVerifiedWritable` |
| `EV-01` | Final sealed `checkpoint.json` accurately reflects `SEALED` state inside the Evidence ZIP | Sealed ZIP inspection |
| `EV-02` | Deterministic transmission-stage synchronization in `OP01_Control1` (`LastTransmissionStage >= CompleteTransmissionObserved`) with primary `ReadMutationCallCount == 0` assertion | `R83SC4FinalOperatorPreflightTests` (`9/9` passed) |

## 3. First Live Single-Scope AC Power-Control Operator Procedure (Prepared — Not Executed)
1. **Precondition Gate:** Confirm `productionMutationEnabled` remains `false` in shipped defaults; live qualification requires an explicit, operator-approved separate session with single-scope AC (`PowerSupplyScope.Ac`) only (`allowBothScopeProductionMutation = false`).
2. **Preview:** Capture current AC/DC power-mode GUIDs via `PowerModeMutationService.PreviewAsync(target, PowerSupplyScope.Ac)`. Verify `Valid == true`, `IsSupportedRestorableMode == true`, and inspect `RollbackSummary` and `BindingDigest`.
3. **Explicit Operator Authorization:** Issue a short-lived single-use `PowerModeAuthorizationTicket` bound to `(OperationId, TargetModeGuid, Scope, ObservedAcModeGuid, ObservedDcModeGuid, ProviderIdentity, ExpiresAtUtc)` via `AuthorizePreview(preview, confirmationReference)`.
4. **Execute & Verify:** Run `ExecuteAsync(preview, ticket)`. Require `OutcomeKind == APPLIED_VERIFIED` and `VerificationPassed == true`. On any `UNKNOWN_OUTCOME` or `PARTIALLY_APPLIED`, inspect per-scope `AcWriteResult` / `DcWriteResult` without silent retry.
5. **Restore / Rollback:** Issue `AuthorizeRollback(outcome, confirmationReference)` and run `RollbackAsync(outcome, rbAuth)`. Confirm `Status == ROLLBACK_VERIFIED` and exact original AC GUID restored. If `EXTERNAL_CHANGE_DETECTED`, do not overwrite external changes.

## 4. SC.6A.2 Clean-Room OEM Telemetry Consumer (`OmenMonFanPipeTelemetryAdapter`)
- **Upstream Research Basis:** `seakyy/OmenMon-Reborn` (`https://github.com/seakyy/OmenMon-Reborn`, GPL-3.0; Releases v1.5.0 JSON-line named pipe `\\.\pipe\OmenMon_FanData` `{"cpu":4022,"gpu":3623}\n`; v1.6.1 HP Victus 15 `8C3F` `<Model>` profile & `HasMaxFanFreeze` guard; Issue #131).
- **Clean-Room & Licensing Boundary:** Zero GPL-3.0 code copied or linked. WorkCtl implements an independent out-of-process read-only IPC consumer (`PipeDirection.In` only), disabled by default (`Enabled = false`), never launches `OmenMon.exe`, enforces board compatibility (`8C3F` allowlist), bounded connect/read timeouts, max frame bytes, strict JSON/units/range/freshness/identity validation, and distinguishes missing sensors from `0 RPM`.
- **Honest Live Host State:** Active `OmenMon` named pipes on this workstation = `0` (`LIVE_OEM_PROVIDER_NOT_CONNECTED`, `LIVE_FAN_TELEMETRY_NOT_EXECUTED`). Controlled disposable named-pipe fixture verified `17/17` cases (`CONTROLLED_OEM_TELEMETRY_VERIFIED`).

## 5. `ProcessRunner` Process-Tree Cleanup Qualification
- Qualified on Windows with real disposable child + grandchild process trees (`PR01`..`PR04`): bounded stdout/stderr, owned PID & start time capture, deterministic byte truncation, and verified exit of both parent and descendant processes on timeout and cancellation.