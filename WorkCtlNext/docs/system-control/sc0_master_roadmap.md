# WorkCtl Canonical Master Roadmap (SC.0-SC.10 + Preserved F2-F12 & R8.2)

- **Provenance**: `OBSERVED` for SC.0-SC.4, SC.5A, and SC.6A; `DESIGN_CONTRACT_ONLY` (`IMPLEMENTATION_NOT_STARTED`) for SC.5B, SC.6B, and SC.7; `ROADMAP_PROPOSAL_ONLY` for SC.8-SC.9.
- **Preservation Invariant**: Preserves WorkCtl's Quiet Graphite design, plain terminal default, native PowerShell/PSReadLine and Neovim authority, existing R8.3 F0/F1/F1.1/NI.1 foundations, and the broader F2-F12 & R8.2 roadmap.

## System Control Track (SC.0-SC.10)

| Phase | Title | Privilege / Safety Scope | Status |
|---|---|---|---|
| **SC.0** | Native Windows System Control Foundation | Read-only research, host inventory, ADRs, threat model, contracts, roadmap | **COMPLETE (Docs Only, `c76333d9`)** |
| **SC.1** | Read-Only Native System Observability | Non-elevated `sys`, `proc` (read), `port` (read), `disk` + unified intelligence | **PUBLISHED (Feature Branch, `6d10f90f`)** |
| **SC.1.1** | Observability Hardening | Non-elevated performance, IPv4/IPv6 sockets, cross-volume junctions, fail-closed intelligence | **PUBLISHED (Feature Branch, `9d12e8cc`)** |
| **SC.2** | GPU, Network, Service & Power Inspection | Non-elevated WDDM GPU (zero dGPU wake), bounded on-demand NVML, read-only `svc`/`net`/`power`/`thermal` | **PUBLISHED (Feature Branch, `ea950c9d`)** |
| **SC.3** | Safe Native Process, Priority & Port Control | Non-elevated guarded `proc stop/kill/priority`, `port free`, handle-verified identity, dry-run/confirm auth, protected denylist, audit log, human-readable CLI (`ENTRY-10`) | **PUBLISHED (Feature Branch `feat/workctl-r83-sc-3-native-process-port-control`)** |
| **SC.4** | Service & Config Control (Elevated Broker) | Short-lived UAC `WorkCtl.ElevationBroker`, allowlisted `svc start/stop/restart`, rollback snapshot, Retained Operator Bundle | **FROZEN (`4824a7db`) ? `SC4_EXPERIMENTAL_PUBLISHED`, `SC4_CONTROLLED_REHEARSAL_VERIFIED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`)** |
| **SC.5A** | Windows Sudo & Power Management Foundation (Read-Only) | Non-elevated read-only `elevate sudo`/`elevate sudo-doctor`, `power inspect/capabilities`, Modern Standby (`S0`) & OEM restriction discovery, unified completion & catalog integration (zero UAC, zero Sudo enablement, zero power mutation) | **IMPLEMENTED & VERIFIED (Feature Branch `feat/workctl-r83-sc-5a-6a-power-hardware-foundation`)** |
| **SC.5B** | Guarded Power Plan & Sudo Execution | Explicit reversible power scheme switching & governed Sudo execution | `DESIGN_CONTRACT_ONLY` (`IMPLEMENTATION_NOT_STARTED`) |
| **SC.6A** | Dynamic Hardware, GPU, Thermal & Fan Capability Discovery (Read-Only) | Non-elevated `gpu capabilities` (zero dGPU wake), `hardware fan`, `hardware capabilities/providers/doctor`, `HPOmenCap` conflict detection, read-only OmenMon `0.61.1` binary metadata inspection (never launches OmenMon, zero EC writes) | **IMPLEMENTED & VERIFIED (Feature Branch `feat/workctl-r83-sc-5a-6a-power-hardware-foundation`)** |
| **SC.6B** | Optional OEM Thermal/Fan & GPU Control Adapter | Opt-in out-of-process `OmenMon` / `OmenMon-Reborn` CLI adapter (GPL-3.0 boundary), `HPOmenCap` conflict gate, dead-man restore, EC writes forbidden | `DESIGN_CONTRACT_ONLY` (`IMPLEMENTATION_NOT_STARTED`) |
| **SC.7** | Unified Dynamic Native System Intelligence | Native Windows command/argument specs, history-independent completion, verified insert-only failure correction, SGR dim+italic ghost text, unified Guide & read-only system context | **SEALED & CLOSED (`b866f54e`; Evidence ZIP `7abb6226...`; `ATTENDED_DESKTOP_PENDING_OPERATOR`)** |
| **SC.8** | Interactive System Monitor & Native Process Control | Integrated `workctl monitor`/`top`/`htop` TUI (60 FPS decoupled diff renderer, bounded async sampling, search/sort/tree/mouse, `:` command mode, SC.3 two-step process control) | **IMPLEMENTED & QUALIFIED (Feature Branch `feat/workctl-r83-sc-8-interactive-system-monitor`; `ATTENDED_DESKTOP_PENDING_OPERATOR`)** |
| **SC.9** | Explicit Reversible System Profiles (Proposed; formerly SC.8) | Reversible gaming, development, battery, quiet, and custom profiles | `ROADMAP_PROPOSAL_ONLY` |
| **SC.10** | Security, Compatibility, Upgrade & Dogfood (Proposed; formerly SC.9) | System-control security hardening, install/upgrade/rollback, and dogfooding | `ROADMAP_PROPOSAL_ONLY` |

## SC.4 Freeze Record & External Audit Findings (`TC-01`?`TC-06`)

SC.4 (`feat/workctl-r83-sc-4-operator-tooling-trust-closure`, commit `4824a7db5393caa37bc29e78aaa32225288618e3`, Retained Operator Bundle at `E:\Workspace\Audits\WorkCtl\Operator_Bundles\WorkCtl_R8_3_SC_4`, Evidence ZIP SHA-256 `63578705529c6a62e74d9629d432eb65244d23f2a4ada776d2b56f3fa3e55796`) is **frozen without further indefinite hardening**. Its status classifications are:
- `SC4_EXPERIMENTAL_PUBLISHED`
- `SC4_CONTROLLED_REHEARSAL_VERIFIED`
- `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`

Recorded external audit findings retained for any future operator-supervised live qualification:
- **`TC-01`**: Live privileged UAC qualification has never been executed; all SC.4 verification to date is controlled non-privileged rehearsal and automated testing.
- **`TC-02`**: Privileged deployment and ACL hardening of `Program Files\WorkCtl` require an elevated human operator executing the Retained Operator Bundle outside agent autonomy.
- **`TC-03`**: End-to-end UAC broker IPC handoff under real `SYSTEM`/High-IL token elevation remains unverified until human-supervised qualification.
- **`TC-04`**: Real Windows SCM `StartService`/`ControlService` mutation against a disposable Windows service has not been executed live.
- **`TC-05`**: Post-qualification cleanup of elevated Program Files deployment and disposable service state must be executed and verified by the human operator.
- **`TC-06`**: SC.4 remains strictly gated from merging to `main` or replacing installed `WorkCtl 1.0.0-rc.3` until live privileged qualification is explicitly completed and approved.

## Preserved Roadmap Tracks
- **R8.3 NI.1**: Native intelligence stabilization & verified command correction ? **PUBLISHED & SEALED**.
- **R8.3 F0 / F1 / F1.1**: Loopback API Inspector & security lifecycle hardening ? **PUBLISHED & SEALED**.
- **F2-F12 & R8.2**: Visual preview surfaces, workspace ergonomics, and downstream release milestones remain intact and unblocked; SC phases integrate through `CapabilityDispatcher` without parallel engines.

## Durable Checkpoint Protocol
Every SC phase must maintain a machine-readable `checkpoint.json` in its audit staging directory (and external checkpoint archive post-seal) recording: phase ID, predecessor commit SHA, verified baseline hashes, artifact inventory, explicit provenance tags, and `HARD_STOP` boundary before any next phase begins.

## Completed System Control Milestones
- **SC.1.1 (`feat/workctl-r83-sc-1-1-observability-hardening`, `9d12e8cc`)**: Completed prerequisite hardening before SC.2 (`14/15 CLOSED`, `SC11-14 PARTIALLY_CLOSED` with root-cause audit and zero assertion weakening).
- **SC.2 (`feat/workctl-r83-sc-2-hardware-system-observability`, `ea950c9d`)**: Published and sealed (11 read-only hardware/OS commands + `ENTRY-01`..`ENTRY-09` closure; strictly non-elevated).
- **SC.3 (`feat/workctl-r83-sc-3-native-process-port-control`)**: Implemented and qualified (guarded native `proc stop/kill/priority` and `port free`, handle-verified identity, dry-run/confirm authorization, fail-closed protected-process denylist, privacy-safe audit logging, human-readable CLI default).
- **SC.4 (`feat/workctl-r83-sc-4-operator-tooling-trust-closure`, `4824a7db`)**: Frozen as `SC4_EXPERIMENTAL_PUBLISHED` / `SC4_CONTROLLED_REHEARSAL_VERIFIED` / `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` with Retained Operator Bundle and `TC-01`..`TC-06` audit record.
- **SC.5A & SC.6A (`feat/workctl-r83-sc-5a-6a-power-hardware-foundation`)**: Strictly read-only Windows Sudo, Power Management, GPU, Thermal, Fan, and OEM Hardware Capability Discovery foundation + unified `CapabilityRegistry`/`CommandKnowledgeCatalog`/`StructuredCompletionService` integration + SC.5B/SC.6B design contracts only. **HARD STOP before SC.5B/SC.6B**.
- **SC.5B & SC.6A.1 (eat/workctl-r83-sc-5b-6a1-native-power-oem-qualification)**: Closed external audit defects PH-01..PH-10; added documented native Windows power-mode observation (power mode, power mode list, power mode inspect), controlled reversible PowerModeMutationService contract (17 unit-qualified cases; production writes disabled by default), PH-09 live completion wiring (power_plan, power_mode, service_name, gpu_adapter, 
et_interface), and SC.6A.1 OEM compatibility qualification (PawnIO.sys, HPOmenCap, OmenMon 0.61.1, upstream seakyy/OmenMon-Reborn >= 1.6.1 HP Victus 8C3F + HasMaxFanFreeze guard; SC.6B remains design-only). Preserves frozen SC.4 status (TC-01..TC-06, SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED), origin/main, and installed WorkCtl 1.0.0-rc.3. **HARD STOP before any live power-mode mutation or SC.6B execution**.


## SC.5B.1 & SC.6A.2 â€” Verified Native Power Control, OEM Telemetry Integration & Hot-Path Correction
- **Status:** Implemented and qualified in controlled/read-only scope on `feat/workctl-r83-sc-5b1-6a2-power-control-oem-telemetry` (see `sc5b1_6a2_power_control_oem_telemetry.md`).
- **Closures:** `PM-01`..`PM-06` power-mode mutation/rollback hardening, `NI-P01`/`NI-P02` non-blocking completion hot-path & single-snapshot power mode reads, `EV-01`/`EV-02` evidence & deterministic `OP01` synchronization, clean-room `OmenMon_FanData` read-only named-pipe telemetry consumer (controlled fixture verified; live provider not connected), and `ProcessRunner` real descendant process-tree cleanup qualification.
- **Active Gates:** `productionMutationEnabled = false` and `allowBothScopeProductionMutation = false`; live single-scope AC power-mode qualification and live OEM provider connection remain gated behind separate explicit operator approval.


## SC.5B.2 & SC.6A.3 ? Executable Native Power Control & Production OEM Telemetry Integration
- Status: Qualified (Experimental Feature Branch `feat/workctl-r83-sc-5b2-6a3-executable-power-oem-integration`; `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`).
- Preserved Boundaries: SC.4 (`TC-01`..`TC-06`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`), SC.6B, SC.7, and R8.2/F2?F12 remain intact and unmodified.
- Canonical Reference: `sc5b2_6a3_executable_power_oem_integration.md`.


## SC.5B.3 & SC.6A.4 â€” Live Power Operator Readiness & Trusted OEM Telemetry Qualification
- Status: Qualified (Experimental Feature Branch `feat/workctl-r83-sc-5b3-6a4-operator-readiness`; `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`).
- Closures: `PW-01`..`PW-05` (restricted `--admit-live-ac-qualification` live AC admission, terminal rollback ownership, strict scope parsing, cancellation-aware interactive console host, non-zero CLI exit-code contract) and `OEM-05`..`OEM-09` (both-path-and-SHA-256 server trust, strict pipe-name validation + `TokenImpersonationLevel.Anonymous`, future-timestamp rejection, end-to-end async cancellation propagation, honest `HPOmenCap` coexistence classification).
- Preserved Boundaries: SC.4 (`TC-01`..`TC-06`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`), SC.6B, SC.7, and R8.2/F2-F12 remain intact and unmodified.
- Canonical Reference: `sc5b3_6a4_operator_readiness.md`.

## SC.5B.3 / SC.6A.4 Targeted Operator Qualification Closure & SC.7 Handoff
- **Status:** Qualified on experimental branch `feat/workctl-r83-sc-5b3-6a4-operator-readiness` (follow-up closure commit on top of remotely published `1df45724bab06b2d1f7f995ea134be386e73e312`).
- **Closures:** `OR-01`..`OR-08` (pre-write AC-online recheck, `Program.cs` `Ctrl+C` cancellation hook + 8-scenario actual Windows ConPTY interactive rehearsal, `QualificationOutcomeKind` & live no-op rejection, `WORKCTL_SETTINGS_PATH` disposable OEM settings verification, `BypassHashCache = true` fresh SHA-256 & safe path validation, post-frame `LocalReceiptUtc` freshness semantics, `CONTROLLED_FIXTURE` vs `LiveProvider` provenance separation, and 3-way `HASH_VERIFIED` final candidate `71d269ff8e7aacf087b339fb579076427301474cc54e43ac9411403c60301cc2`), plus destructive risk classification & inline ghost suppression for `--admit-live-ac-qualification`.
- **Preserved Boundaries:** `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED` (`TC-01`..`TC-06`), SC.6B design-only, SC.7 handoff-only, `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), `E:\Workspace\Active\WorkCtlNext`, and `WorkCtl 1.0.0-rc.3` untouched.
- **Canonical References:** `sc5b3_6a4_operator_readiness.md`, `sc7_unified_intelligence_handoff.md`.

## SC.7 - Unified Dynamic Native System Intelligence
- **Status:** Implemented and qualified on experimental feature branch `feat/workctl-r83-sc-7-unified-native-intelligence` (branched from published predecessor closure `dbc2050888b132d61c7687d3f7f58e52d09f09ce`; `ATTENDED_DESKTOP_PENDING_OPERATOR`, `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`).
- **Scope:** SC.7A (`taskkill`, `sc`, `powercfg` native catalog specs + destructive ghost suppression), SC.7B (history-independent completion + matched 5-mode eval `N=24`: `Top-3 86.36%`, `MRR 0.6277`, `0` destructive ghost violations), SC.7C (`CommandOutcomeIntelligence` verified-failure gate fix + `taskkill /f`/`sc delete` correction safety guards), SC.7D (SGR `2` dim+italic ghost styling with `$PROFILE` preservation + live `pwsh 7.6.5` predictor smoke), SC.7E/F (9 native Guide entries + authoritative diagnostic definitions).
- **Verification:** `224 / 224` tests passed (`46` SC.7 targeted, `99` SC.5B/SC.6A, `50` SC.4, `29` eval scorer); frozen candidate `WorkCtl_R8_3_SC_7_Unified_Native_Intelligence` (`workctl-next.exe` SHA-256 `27a7e0f3ae5a5b5b83717d15378327f8f2cea1846a97e842beab6651afb86185`).
- **Preserved Boundaries:** `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), `E:\Workspace\Active\WorkCtlNext`, installed `WorkCtl 1.0.0-rc.3`, SC.4 freeze (`TC-01`..`TC-06`), and SC.6B design-only status remain untouched.
- **Canonical Reference:** `sc7_unified_native_intelligence.md`.

## SC.8 - Interactive System Monitor and Native Process Control

- **Scope:** Integrated `workctl monitor` (aliases `top`, `htop`) reusing `WindowsTelemetryProvider`, `CapabilityDispatcher`, `SystemMutationService` (SC.3 two-step preview -> `ApprovalId` + `ApprovalToken` -> confirmed execution), `TerminalSession`, `DiffRenderer`, `StructuredCompletionService`, `CommandOutcomeIntelligence`, and `GuideCatalog`. Zero parallel telemetry engine, zero LLM/Ollama, zero permanent daemon.
- **Verification:** `202 / 202` tests passed (`7` SC.8 targeted, `46` SC.7, `99` SC.5B/SC.6A, `50` SC.4); headless 250-process renderer `p50 0.562 ms`, `p95 0.775 ms`, `p99 2.448 ms`, `0` missed `16.67 ms` deadlines; live Windows sampling `33.28 ms` fast / `87.82 ms` medium vs. `805.07 ms` p50 `workctl proc top --json` CLI baseline; redirected-TTY guard exit code `2`.
- **Preserved Boundaries & Gates:** Prior proposed SC.8 (Explicit Reversible System Profiles) and SC.9 (Security, Compatibility, Upgrade & Dogfood) cleanly renumbered to SC.9 and SC.10 without dropping; `ATTENDED_DESKTOP_PENDING_OPERATOR`, `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`, SC.7 `40.91%` Top-1, `origin/main` (`57fbbf92c30ca706b2cbe7575c87a82567d08124`), `E:\Workspace\Active\WorkCtlNext`, and `WorkCtl 1.0.0-rc.3` untouched.

- **SC.8.1 (Monitor Reliability & Desktop Qualification):** Remediated `MON-01`..`MON-14` on `feat/workctl-r83-sc-8-1-monitor-reliability` (`22/22` SC.8+SC.8.1 tests, `32/32` SC.7 regression, automated Windows ConPTY qualification passed; `ATTENDED_DESKTOP_PENDING_OPERATOR`, `LIVE_POWER_MUTATION_PENDING_OPERATOR`, `LIVE_OEM_PROVIDER_NOT_CONNECTED`, `SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED`, SC.9/SC.10/SC.6B/F2–F12 preserved).
