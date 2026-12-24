# WorkCtl SC.0 System Control Threat Model

- **Provenance**: `ARCHITECTURE_DESIGNED`, `RESEARCH_VERIFIED`

| Threat ID | Vector / Scenario | Severity | Mitigation in SC Architecture |
|---|---|---|---|
| `TM-SC-01` | **Vulnerable Kernel Driver / BYOVD** (e.g., `WinRing0` `CVE-2020-14979`) | Critical | Permanently reject `WinRing0` / `LibreHardwareMonitor`; require VBS/HVCI compatibility and standard-user native APIs. |
| `TM-SC-02` | **Unintended Mutation via Automation / AI Agent** | High | Keep `AgentCli` strictly read-only (`POLICY_BLOCKED` on all mutations); require `--confirm` + `--dry-run` + protected-PID denylist on interactive/IPC mutations. |
| `TM-SC-03` | **Elevated Console Input Spoofing** (Windows Sudo `normal` inline mode) | High | Never auto-enable Sudo; recommend `forceNewWindow` or `disableInput`; isolate elevated actions in short-lived UAC broker. |
| `TM-SC-04` | **Privilege Escalation via Persistent Admin Daemon / Named Pipe** | Critical | Zero persistent admin daemon; IPC pipe remains user-scoped with existing `IpcSecurity` ACLs, `expected-revision`, and `request-id` replay protection. |
| `TM-SC-05` | **Thermal Runaway / Firmware Corruption via OEM/EC Writes** | Critical | Forbid direct EC writes (`OmenMon -Ec`); detect competing OEM services (`HPOmenCap`); enforce dead-man auto-fan restore in SC.6. |
| `TM-SC-06` | **GPL-3.0 License Contamination** | Medium | Never link, vendor, or bundle `OmenMon`; invoke only as an optional, user-installed external CLI process. |
| `TM-SC-07` | **Battery Drain via dGPU Polling** | Medium | Use WDDM PerfCounters by default; forbid background NVML/`nvidia-smi` polling. |
| `TM-SC-08` | **Sensitive Host Data Leakage in Diagnostics/Exports** | Medium | Redact serial numbers, product keys, machine GUIDs, and local user paths from public docs and shareable diagnostics. |
