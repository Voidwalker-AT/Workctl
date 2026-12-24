# WorkCtl R8.3 SC.2 -> SC.3 Technical Handoff

## Authoritative SC.2 Baseline
- **Branch:** `feat/workctl-r83-sc-2-hardware-system-observability`
- **Predecessor:** `SC.1.1` (`9d12e8ccc428410d88429a7773e4bb5544f6deba`)
- **Protected `origin/main`:** `57fbbf92c30ca706b2cbe7575c87a82567d08124` (untouched)
- **Installed Release:** `WorkCtl 1.0.0-rc.3` (untouched)

## Ready for SC.3 (Safe Action Framework & Confirmation Gates)
- Read-only observability across processes, ports, disks, GPU, thermal, power, services, and network is complete and verified under `standard_user`.
- `CapabilityDispatcher` enforces strict privilege metadata (`RequiredPrivilege`, `ActualExecutionPrivilege`) and read-only contracts.
- `AgentCli` enforces strict per-command flag allowlists and rejects mutating subcommands cleanly (`exitCode = 2`).

## Explicit Deferrals Preserved
- **SC.3+:** Privileged elevation / Windows sudo integration, confirmation-gated process termination, port freeing, service start/stop/restart, power plan switching.
- **SC.6:** OEM hardware/fan/EC telemetry and control (OmenMon at `C:\Users\hp\Downloads\OmenMon-0.61.1-Release` remains untouched read-only; GPL-3.0 boundary recorded as `OMENMON_TELEMETRY_DEFERRED_TO_SC6`).
- **Out of Scope:** Local LLM / Ollama startup, model downloads, RC.3 replacement, `main` merge.
