# WorkCtl R8.3 - SC.7 Unified System Intelligence Development Handoff

**Status:** `HANDOFF_SPECIFICATION_ONLY` (SC.7 is **NOT** implemented in SC.5B.3 / SC.6A.4 Closure).
**Authoritative Baseline:** `feat/workctl-r83-sc-5b3-6a4-operator-readiness` (follow-up closure on top of published `1df45724bab06b2d1f7f995ea134be386e73e312`; frozen candidate `workctl-next.dll` SHA-256 `71d269ff8e7aacf087b339fb579076427301474cc54e43ac9411403c60301cc2`).

---

## 1. Objective
Deliver unified, Linux-inspired native system intelligence on Windows by composing WorkCtl's existing telemetry, command catalog, structured completion, error correction, and Guide surfaces into actionable diagnostics and safe workflow guidance—**without** creating a parallel hardware engine, completion engine, command registry, or background monitoring daemon.

## 2. Reusable Production Foundations (Consume, Do Not Duplicate)
- **Dispatch & Registry:** `CapabilityDispatcher` and `CapabilityRegistry` (single authoritative routing and exit-code contract: `0` read-only/verified, `1` execution/cancellation/restoration failure, `2` policy/validation/declined block).
- **Knowledge & Completion:** `CommandKnowledgeCatalog` and `StructuredCompletionService` (non-blocking hot-path completion providers, risk-aware ranking, destructive flag ghost suppression as established for `--admit-live-ac-qualification`).
- **Power Control & Operator Workflow:** `PowerModeMutationService` and `PowerModeOperatorWorkflow` (single-snapshot observation, explicit `QualificationOutcomeKind`, AC-online pre-write guard, cooperative `ConsolePowerModeInteractionHost`, `Ctrl+C` structured cancellation + `RecoveryInstructions`).
- **Hardware & OEM Telemetry:** `WindowsTelemetryProvider`, `WindowsTelemetryProvider.Sc6a.HardwareDiscovery`, and `OmenMonFanPipeTelemetryAdapter` (explicit `ProviderProvenance`, `ObservedSensorCount` vs `ActualLiveHardwareSensorCount`, `ObservationFreshness` anchored to post-frame `LocalReceiptUtc`, `CoexistenceStatus`, and `WorkCtlSettingsStore` / `WORKCTL_SETTINGS_PATH`).

## 3. Non-Negotiable Invariants for SC.7
1. **Strict Provenance Propagation:** Any intelligence summary, recommendation, or Guide card must preserve `ProviderProvenance` (`CONTROLLED_FIXTURE` vs `LiveProvider`), `ObservationFreshness` (`UNKNOWN_OBSERVATION_FRESHNESS` for timestamp-free OEM frames), and `ActualLiveHardwareSensorCount` without upgrading fixtures to live hardware.
2. **Safety-First Suggestion Ranking:** Destructive or mutation-admitting flags (`--admit-live-ac-qualification`, `proc kill`, `port free`, etc.) must never appear in default examples or auto-completed inline ghost text (`inlineGhostSuffix = null`).
3. **Zero Silent Mutations & Zero Auto-Elevation:** SC.7 advisory and diagnostic workflows remain strictly read-only unless invoking an existing operator-gated command that enforces interactive terminal confirmation.
4. **Hot-Path Latency Discipline:** Completion and Guide queries must remain non-blocking and bounded (no synchronous WMI/pipe probes on the typing hot path).
5. **Preserved Frozen Boundaries:** Do not reopen SC.4 (`TC-01`..`TC-06`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`), do not implement SC.6B (EC/fan writes remain design-only), and do not touch `origin/main` or installed `WorkCtl 1.0.0-rc.3` without separate release approval.

## 4. Recommended SC.7 Entry Deliverables
- Unified read-only diagnostic correlation (`workctl doctor` / `workctl guide` integration) synthesizing power mode, thermal/fan provenance, `HPOmenCap` coexistence posture, and process/port pressure from existing providers.
- Risk-aware command correction and Guide explanations referencing verified exit codes and recovery workflows.
- Deterministic unit & ConPTY smoke qualification with single-candidate SHA-256 provenance verification.
