# WorkCtl R8.3 SC.3 -> SC.4 Technical Handoff

## Boundary & HARD STOP
SC.3 is strictly **non-elevated** and terminates at a **HARD STOP** prior to SC.4. No UAC elevation broker, service mutation, Windows Sudo integration, power plan mutation, or OEM/OmenMon execution is included in SC.3.

## Ready Foundations for SC.4 (Service & Config Control via Elevated Broker)
1. **Guarded Mutation Architecture**: `CapabilityDispatcher` (`DispatcherPolicyMode.GuardedSystemControl`), `SystemMutationModels.Sc3.cs`, and `SystemMutationService` provide the unified dry-run/confirm, policy-verdict, and structured audit-log contract that SC.4 can extend for allowlisted service actions (`svc start/stop/restart`).
2. **Fail-Closed Service Enumeration**: `Win32HardwareObservabilityInterop.EnumerateServicesReadOnly` now returns `(Services, IsComplete, Error)` so SC.4 pre-flight and rollback snapshots can trust completeness or fail closed.
3. **Strict Privilege Separation**: SC.4 must introduce a short-lived, allowlisted UAC `WorkCtl.ElevationBroker` (per `ADR-SC-01`) rather than elevating the main `workctl` process or terminal host.
4. **Deferred Tracks Preserved**:
   - **SC.4**: Elevated broker + allowlisted service control + rollback snapshot.
   - **SC.5**: Windows Sudo integration (`sudo status/run/audit`, never auto-enables) + reversible `power plan set`.
   - **SC.6**: Optional external `OmenMon` CLI adapter (`OMENMON_TELEMETRY_DEFERRED_TO_SC6`, GPL-3.0 boundary, `HPOmenCap` conflict detection, dead-man restore).


## Mandatory Lifecycle & Resource Hygiene Gate (Carry Forward to SC.4+)
Every future WorkCtl milestone (SC.4–SC.7) MUST preserve and re-verify the SC.3 lifecycle remediation invariants before publication:
- Zero new `Application Popup` (Event ID `26`) `0xc0000142` events during targeted and full regression qualification.
- Zero residual mission-owned processes, console/terminal windows, `#32770` error dialogs, or socket fixtures verified via before/after desktop inventories.
- Zero modifications to unrelated operator terminals, shared `WindowsTerminal.exe` hosts, IDE windows, Windows Registry, WER configuration, or global `PATH`.
- All new child-spawning or ConPTY code paths must use `ManagedProcessLifecycle.EnterChildErrorModeScope()` and `ManagedProcessLifecycle.DisposableProcessJob`.


## SC.3.1 Mandatory Prerequisite Closure (Completed Prior to SC.4)
- All 10 SC.3.1 safety findings (`SC31-01`..`SC31-10`) are closed on `feat/workctl-r83-sc-3-1-mutation-safety-closure` (standard-user boundary strictly preserved; elevated callers explicitly rejected with `ELEVATED_CALLER_DISALLOWED_IN_SC3`).
- Cross-process expiring single-use approval store (`Core/MutationApprovalStore.cs`), fail-closed process protection, exact port endpoint binding, honest priority readback, pre-dispatch window revalidation, atomic 9-state `ProcessOwnershipLedger`, strict `OwnedErrorDialogGuard`, and structured `WorkCtlCommandIntent` contract classification are in place as the foundation for SC.4 elevation brokering.
- Roadmap continuity preserved untouched: **SC.4** (Elevation & Privilege Broker), **SC.5** (Windows Services & Startup Control), **SC.6** (Power, Thermal, Cooling & OEM Hardware Control ? including deferred GPL-3.0 OmenMon isolation), **SC.7** (GPU & Local AI Resource Control), **SC.8** (Unified Policy, Audit & Rollback), **SC.9** (Release Hardening & Packaging).

## Required Future SC.4 Elevation Boundaries (Not Implemented in SC.3.1)
- Elevated broker MUST NOT blindly trust authorization records created or modified by an unprivileged client.
- Required boundaries: explicit UAC-mediated user authorization, short-lived privileged execution, strict capability allowlist, canonical argument binding, caller identity verification, independent target revalidation, replay resistance, service dependency awareness, protected-service policy, post-action state verification, no arbitrary elevated shell execution, no persistent privileged daemon by default, and no automatic privilege escalation.
