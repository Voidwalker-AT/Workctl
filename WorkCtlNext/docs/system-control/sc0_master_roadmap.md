# WorkCtl Canonical Master Roadmap (SC.0?SC.7 + Preserved F2?F12 & R8.2)

- **Provenance**: `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED` (for SC.1?SC.7)
- **Preservation Invariant**: Preserves WorkCtl's Quiet Graphite design, plain terminal default, native PowerShell/PSReadLine and Neovim authority, existing R8.3 F0/F1/F1.1/NI.1 foundations, and the broader F2?F12 & R8.2 roadmap.

## System Control Track (SC.0?SC.7)

| Phase | Title | Privilege / Safety Scope | Status |
|---|---|---|---|
| **SC.0** | Native Windows System Control Foundation | Read-only research, host inventory, ADRs, threat model, contracts, roadmap | **COMPLETE (Docs Only)** |
| **SC.1** | Read-Only Native System Observability | Non-elevated `sys`, `proc` (read), `port` (read), `disk` + unified intelligence | **IMPLEMENTED (Experimental Feature Branch)** |
| **SC.2** | GPU, Network, Service & Power Inspection | Non-elevated WDDM GPU (zero dGPU wake), on-demand NVML, read-only `svc`/`net`/`power`/`thermal` | `IMPLEMENTATION_NOT_STARTED` |
| **SC.3** | Safe User-Space Process & Port Control | Non-elevated `proc stop/kill`, `port free` with `--dry-run`, `--confirm`, protected-PID denylist, audit log | `IMPLEMENTATION_NOT_STARTED` |
| **SC.4** | Service & Config Control (Elevated Broker) | Short-lived UAC `WorkCtl.ElevationBroker`, allowlisted `svc start/stop/restart`, rollback snapshot | `IMPLEMENTATION_NOT_STARTED` |
| **SC.5** | Windows Sudo & Power Plan Integration | `sudo status/run/audit` (never auto-enables), reversible `power plan set` | `IMPLEMENTATION_NOT_STARTED` |
| **SC.6** | Optional OEM Thermal/Fan Adapter | External opt-in `OmenMon` CLI adapter (GPL-3.0 boundary), `HPOmenCap` conflict detection, dead-man restore, EC writes forbidden | `IMPLEMENTATION_NOT_STARTED` |
| **SC.7** | Unified Intelligence & System Control Closure | Correlate command/build failures with live `port`/`proc`/`disk`/`gpu` diagnostics (read-only advice, never auto-mutate) | `IMPLEMENTATION_NOT_STARTED` |
| **SC.8** | Explicit Reversible System Profiles (Proposed) | Reversible gaming, development, battery, quiet, and custom profiles | `ROADMAP_PROPOSAL_ONLY` |
| **SC.9** | Security, Compatibility, Upgrade & Dogfood (Proposed) | System-control security hardening, install/upgrade/rollback, and dogfooding | `ROADMAP_PROPOSAL_ONLY` |

## Preserved Roadmap Tracks
- **R8.3 NI.1**: Native intelligence stabilization & verified command correction ? **PUBLISHED & SEALED**.
- **R8.3 F0 / F1 / F1.1**: Loopback API Inspector & security lifecycle hardening ? **PUBLISHED & SEALED**.
- **F2?F12 & R8.2**: Visual preview surfaces, workspace ergonomics, and downstream release milestones remain intact and unblocked; SC phases integrate through `CapabilityDispatcher` without parallel engines.

## Durable Checkpoint Protocol
Every SC phase must maintain a machine-readable `checkpoint.json` in its audit staging directory recording: phase ID, predecessor commit SHA, verified baseline hashes, artifact inventory, explicit provenance tags, and `HARD_STOP` boundary before any next phase begins.

## SC.1.1 Prerequisite Hardening Status
- **SC.1.1 (`feat/workctl-r83-sc-1-1-observability-hardening`)**: Completed prerequisite hardening before SC.2 (`14/15 CLOSED`, `SC11-14 PARTIALLY_CLOSED` with root-cause audit and zero assertion weakening). Warm `proc.list` meets `<= 80 ms` budget (`p50=19.972 ms`, `p95=37.302 ms`), IPv4/IPv6 sockets and cross-volume junctions live-verified, intelligence contracts fail-closed. **HARD STOP before SC.2** until explicit operator authorization.

## SC.2 Status
- **SC.2 Status:** Implemented and qualified on `feat/workctl-r83-sc-2-hardware-system-observability` (11 read-only hardware/OS commands + `ENTRY-01`?`ENTRY-09` closure; `OMENMON_TELEMETRY_DEFERRED_TO_SC6`; strictly non-elevated).
