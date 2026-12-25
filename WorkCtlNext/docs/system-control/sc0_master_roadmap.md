# WorkCtl Canonical Master Roadmap (SC.0-SC.7 + Preserved F2-F12 & R8.2)

- **Provenance**: `OBSERVED` for SC.0-SC.3; `ARCHITECTURE_DESIGNED`, `IMPLEMENTATION_NOT_STARTED` for SC.4-SC.7; `ROADMAP_PROPOSAL_ONLY` for SC.8-SC.9.
- **Preservation Invariant**: Preserves WorkCtl's Quiet Graphite design, plain terminal default, native PowerShell/PSReadLine and Neovim authority, existing R8.3 F0/F1/F1.1/NI.1 foundations, and the broader F2-F12 & R8.2 roadmap.

## System Control Track (SC.0-SC.7)

| Phase | Title | Privilege / Safety Scope | Status |
|---|---|---|---|
| **SC.0** | Native Windows System Control Foundation | Read-only research, host inventory, ADRs, threat model, contracts, roadmap | **COMPLETE (Docs Only, `c76333d9`)** |
| **SC.1** | Read-Only Native System Observability | Non-elevated `sys`, `proc` (read), `port` (read), `disk` + unified intelligence | **PUBLISHED (Feature Branch, `6d10f90f`)** |
| **SC.1.1** | Observability Hardening | Non-elevated performance, IPv4/IPv6 sockets, cross-volume junctions, fail-closed intelligence | **PUBLISHED (Feature Branch, `9d12e8cc`)** |
| **SC.2** | GPU, Network, Service & Power Inspection | Non-elevated WDDM GPU (zero dGPU wake), bounded on-demand NVML, read-only `svc`/`net`/`power`/`thermal` | **PUBLISHED (Feature Branch, `ea950c9d`)** |
| **SC.3** | Safe Native Process, Priority & Port Control | Non-elevated guarded `proc stop/kill/priority`, `port free`, handle-verified identity, dry-run/confirm auth, protected denylist, audit log, human-readable CLI (`ENTRY-10`) | **IMPLEMENTED (Feature Branch `feat/workctl-r83-sc-3-native-process-port-control`)** |
| **SC.4** | Service & Config Control (Elevated Broker) | Short-lived UAC `WorkCtl.ElevationBroker`, allowlisted `svc start/stop/restart`, rollback snapshot | `IMPLEMENTATION_NOT_STARTED` |
| **SC.5** | Windows Sudo & Power Plan Integration | `sudo status/run/audit` (never auto-enables), reversible `power plan set` | `IMPLEMENTATION_NOT_STARTED` |
| **SC.6** | Optional OEM Thermal/Fan Adapter | External opt-in `OmenMon` CLI adapter (GPL-3.0 boundary), `HPOmenCap` conflict detection, dead-man restore, EC writes forbidden | `IMPLEMENTATION_NOT_STARTED` |
| **SC.7** | Unified Intelligence & System Control Closure | Correlate command/build failures with live `port`/`proc`/`disk`/`gpu` diagnostics (read-only advice, never auto-mutate) | `IMPLEMENTATION_NOT_STARTED` |
| **SC.8** | Explicit Reversible System Profiles (Proposed) | Reversible gaming, development, battery, quiet, and custom profiles | `ROADMAP_PROPOSAL_ONLY` |
| **SC.9** | Security, Compatibility, Upgrade & Dogfood (Proposed) | System-control security hardening, install/upgrade/rollback, and dogfooding | `ROADMAP_PROPOSAL_ONLY` |

## Preserved Roadmap Tracks
- **R8.3 NI.1**: Native intelligence stabilization & verified command correction ? **PUBLISHED & SEALED**.
- **R8.3 F0 / F1 / F1.1**: Loopback API Inspector & security lifecycle hardening ? **PUBLISHED & SEALED**.
- **F2-F12 & R8.2**: Visual preview surfaces, workspace ergonomics, and downstream release milestones remain intact and unblocked; SC phases integrate through `CapabilityDispatcher` without parallel engines.

## Durable Checkpoint Protocol
Every SC phase must maintain a machine-readable `checkpoint.json` in its audit staging directory recording: phase ID, predecessor commit SHA, verified baseline hashes, artifact inventory, explicit provenance tags, and `HARD_STOP` boundary before any next phase begins.

## Completed System Control Milestones
- **SC.1.1 (`feat/workctl-r83-sc-1-1-observability-hardening`, `9d12e8cc`)**: Completed prerequisite hardening before SC.2 (`14/15 CLOSED`, `SC11-14 PARTIALLY_CLOSED` with root-cause audit and zero assertion weakening).
- **SC.2 (`feat/workctl-r83-sc-2-hardware-system-observability`, `ea950c9d`)**: Published and sealed (11 read-only hardware/OS commands + `ENTRY-01`..`ENTRY-09` closure; `OMENMON_TELEMETRY_DEFERRED_TO_SC6`; strictly non-elevated).
- **SC.3 (`feat/workctl-r83-sc-3-native-process-port-control`)**: Implemented and qualified (SC.2 entry-gate hardening `ENTRY-SC3-01`..`ENTRY-SC3-14`, guarded native `proc stop/kill/priority` and `port free`, handle-verified identity, dry-run/confirm authorization, fail-closed protected-process denylist, privacy-safe audit logging, and human-readable CLI default closing SC.2 `ENTRY-10`). **HARD STOP before SC.4** until explicit operator authorization.
