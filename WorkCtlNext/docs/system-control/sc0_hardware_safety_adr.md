# ADR-SC-02: Hardware, Thermal & OEM Safety Boundaries

- **Status**: Accepted (Design Only ? `ARCHITECTURE_DESIGNED`, `HARDWARE_WRITE_NOT_TESTED`, `PRIVILEGED_OPERATION_NOT_TESTED`)
- **Context**: Modern Windows laptops run VBS/HVCI, Defender vulnerable-driver blocklists, Optimus hybrid GPUs, and active OEM thermal control services (`HPOmenCap` observed running automatically on reference HP Victus 15-fa1xxx host).

## Decision
1. **Zero Vulnerable Kernel Drivers**: `WinRing0` (`CVE-2020-14979`, flagged by Microsoft Defender as `VulnerableDriver:WinNT/Winring0`) and libraries depending on it (such as `LibreHardwareMonitor`) are **permanently rejected**. WorkCtl will never install unsigned or vulnerable kernel drivers.
2. **Embedded Controller (EC) Direct Writes Forbidden**: Direct EC register writes (e.g., `OmenMon -Ec ...`) are **forbidden** across SC.0?SC.7 due to bricking, thermal-runaway, and firmware-corruption risks.
3. **OEM Service Conflict Detection (SC.6)**: Before any opt-in external OEM thermal/fan adapter runs, WorkCtl must detect competing OEM services (e.g., `HPOmenCap`, `HPAppHelperCap`) and warn or block conflicting writes unless the operator explicitly acknowledges the conflict.
4. **Bounded Thermal Restore & Fault-Tolerance Requirement**: Any future SC.6 fan or thermal profile override must record the prior state and address crashes, power loss, sleep/resume, provider failure, and competing OEM services (process-exit restoration alone is not a guaranteed dead-man safety mechanism).
5. **GPL-3.0 Isolation**: External tools like `OmenMon` (GPL-3.0, self-signed, `requireAdministrator`) must never be linked, embedded, or redistributed inside WorkCtl; they remain optional, user-installed external CLI adapters.
