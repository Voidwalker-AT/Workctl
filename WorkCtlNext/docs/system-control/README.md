# WorkCtl Native Windows System Control (SC.0 / SC.1 / SC.1.1)

This directory contains the canonical, sanitized System Control architecture, provider comparison, command contracts, ADRs, threat model, performance budget, master roadmap, SC.1 implemented capabilities, SC.1.1 observability hardening record, and SC.2 technical handoff.

- **Current Status**:
  - **SC.0 Architecture Foundation**: Complete (`c76333d9c601b8c6b269101adf906830c731d5f9`)
  - **SC.1 Native System Observability**: Published on experimental feature branch (`6d10f90f09e7532f1801628b8cee9e54d68c0386`)
  - **SC.1.1 Observability Hardening**: Hardened & Qualified (`feat/workctl-r83-sc-1-1-observability-hardening`, strictly read-only, non-elevated)
  - **SC.2 ? SC.7**: `IMPLEMENTATION_NOT_STARTED` / `PENDING_OPERATOR`
- **Documents**:
  - [Provider Comparison](sc0_provider_comparison.md)
  - [Command Contracts](sc0_command_contracts.md)
  - [Existing Architecture Audit](sc0_existing_architecture_audit.md)
  - [Module Ownership Matrix](sc0_module_ownership_matrix.md)
  - [ADR-SC-01: Privilege Architecture](sc0_privilege_architecture_adr.md)
  - [ADR-SC-02: Hardware Safety](sc0_hardware_safety_adr.md)
  - [ADR-SC-03: Provider Selection](sc0_provider_selection_adr.md)
  - [System Control Threat Model](sc0_system_control_threat_model.md)
  - [Performance & Battery Budget](sc0_performance_budget.md)
  - [Canonical Master Roadmap](sc0_master_roadmap.md)
  - [SC.1 Implementation Handoff](sc0_sc1_implementation_handoff.md)
  - [SC.1 Implemented Capabilities](sc1_implemented_capabilities.md)
  - [SC.1.1 Observability Hardening](sc1_1_observability_hardening.md)
  - [SC.2 Technical Handoff](sc1_sc2_technical_handoff.md)

- [`sc2_implemented_capabilities.md`](sc2_implemented_capabilities.md) ? SC.2 native GPU, thermal, power, service, and network read-only observability + SC.1.1 entry-gate closure.
- [`sc2_sc3_technical_handoff.md`](sc2_sc3_technical_handoff.md) ? SC.2 -> SC.3 handoff and explicit deferrals (SC.3 mutations, SC.6 OEM/OmenMon).
