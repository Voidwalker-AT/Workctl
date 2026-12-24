# WorkCtl SC.1 Implementation Handoff (Read-Only Native System Observability)

- **Provenance**: `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED`, `PENDING_OPERATOR`
- **Status**: **NOT STARTED in SC.0.** Requires explicit operator authorization before opening SC.1 branch.

## 1. Authorized SC.1 Scope (Strict Read-Only, Non-Elevated)
1. Implement `ISystemControlProvider` contract with deterministic JSON envelope and `degraded_reasons`.
2. Extend `WindowsMachineProvider` / `WindowsTelemetryProvider` with native non-elevated providers:
   - `sys summary`, `sys health`, `sys hardware`, `sys security` (UAC/VBS/HVCI read-only)
   - `proc list`, `proc inspect <pid>`, `proc tree`, `proc top`
   - `port list`, `port who <port>` (TCP/UDP listener-to-PID mapping)
   - `disk list`, `disk usage`
3. Wire into `CapabilityDispatcher`, `AgentCli` (read-only), and `TuiApp.Commands`.
4. Maintain `0 Warning(s), 0 Error(s)` Release build and full unit/integration test qualification without elevation.

## 2. Explicitly Out of Scope for SC.1
- No process killing/port freeing mutations (deferred to SC.3).
- No Windows Service control or elevated broker (deferred to SC.4).
- No Windows Sudo integration or power plan writes (deferred to SC.5).
- No OmenMon / OEM thermal/fan writes (deferred to SC.6).
- No kernel drivers (`WinRing0` permanently rejected).
