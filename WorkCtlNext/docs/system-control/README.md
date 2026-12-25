# WorkCtl Native Windows System Control (SC.0 - SC.3)

This directory contains the canonical, sanitized System Control architecture, provider comparison, command contracts, ADRs, threat model, performance budget, master roadmap, implemented capability records, and phase technical handoffs.

- **Current Status**:
  - **SC.0 Architecture Foundation**: Complete (`c76333d9c601b8c6b269101adf906830c731d5f9`)
  - **SC.1 Native System Observability**: Published on experimental feature branch (`6d10f90f09e7532f1801628b8cee9e54d68c0386`)
  - **SC.1.1 Observability Hardening**: Published on experimental feature branch (`9d12e8ccc428410d88429a7773e4bb5544f6deba`)
  - **SC.2 Hardware & System Observability**: Published & sealed (`ea950c9dc55bff2df22c0560b102a4030cc16d09`)
  - **SC.3 Safe Native Process, Priority & Port Control**: Implemented on `feat/workctl-r83-sc-3-native-process-port-control` (strictly non-elevated, guarded standard-user mutations)
  - **SC.4 - SC.7**: `IMPLEMENTATION_NOT_STARTED` / `PENDING_OPERATOR`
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
  - [SC.2 Implemented Capabilities](sc2_implemented_capabilities.md)
  - [SC.2 -> SC.3 Technical Handoff](sc2_sc3_technical_handoff.md)
  - [SC.3 Implemented Capabilities](sc3_implemented_capabilities.md)
  - [SC.3 -> SC.4 Technical Handoff](sc3_sc4_technical_handoff.md)

- [SC.3.1 Mutation Authorization, Process Protection, Verified Outcomes & Lifecycle Safety Closure](sc3_1_mutation_safety_closure.md)
- [SC.4 Scoped Elevation Broker & Native Service Control](sc4_scoped_elevation_and_service_control.md)
- [SC.4 Operator Elevation Qualification Plan](sc4_operator_elevation_qualification_plan.md)

- [SC.4.1 Privileged Execution Readiness & Broker Trust Hardening](sc4_1_privileged_execution_readiness.md)
