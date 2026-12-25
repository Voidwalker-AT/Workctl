# WorkCtl R8.3 SC.4 ? Operator-Supervised Elevation Qualification Plan

## 1. Purpose
Unattended SC.4 execution deliberately stops before triggering real UAC prompts, installing disposable services, or mutating any Windows service (`LIVE_UAC_QUALIFICATION = NOT_EXECUTED`, `LIVE_PRIVILEGED_SERVICE_MUTATION = NOT_EXECUTED`, `PROTECTED_BROKER_DEPLOYMENT = NOT_QUALIFIED`). This plan defines the exact operator-supervised steps to qualify real elevation when explicitly authorized.

## 2. Prerequisites (Operator-Executed)
1. **Protected Deployment**: Copy the verified frozen `WorkCtl.ElevationBroker.exe` and its runtime dependencies from `Retained_Candidates\WorkCtl_R8_3_SC_4\elevation-broker\` into an administrator-owned directory under `C:\Program Files\WorkCtl\Broker\` with ACLs denying write access to `Users`, `Authenticated Users`, and `Everyone`.
2. **Hash Verification**: Confirm `Get-FileHash` of deployed `WorkCtl.ElevationBroker.exe` matches `sc4_frozen_candidate_manifest.json`.
3. **Doctor Check**: Run `workctl-next.exe elevate doctor --json` as a standard user and verify `brokerExecutablePresent: true` and `brokerTrustStatus: "PROTECTED_DEPLOYMENT_VERIFIED"`.

## 3. Disposable Non-Production Test Service
1. Register a minimal, reversible, non-production test service (e.g., `WorkCtlQualDisposableSvc`, `start= demand`, non-system account) solely for qualification. Never target production Windows services (`Spooler`, `EventLog`, `WinDefend`, etc.).
2. Verify `workctl-next.exe svc inspect WorkCtlQualDisposableSvc --json` and `svc dependencies WorkCtlQualDisposableSvc --json` as a standard user (0 UAC prompts).

## 4. Supervised Elevation & Rollback Matrix
1. **UAC Cancellation Test**: Run `workctl-next.exe svc start WorkCtlQualDisposableSvc --execute` and click **No** on the UAC prompt. Verify structured `ELEVATION_CANCELLED_BY_USER` outcome and zero service state change.
2. **Supervised Start / Stop / Restart**:
   - Generate preview -> approve with single-use approval ID + token -> consent to UAC prompt.
   - Verify `VERIFIED_DESIRED_STATE` via independent `sc.exe query WorkCtlQualDisposableSvc`.
   - Verify token replay immediately returns `REPLAY_DETECTED` with zero UAC prompt.
   - Verify `WorkCtl.ElevationBroker.exe` exits immediately after the single operation (0 orphan broker processes).
3. **Cleanup & Teardown**: Stop and delete `WorkCtlQualDisposableSvc` (`sc.exe delete WorkCtlQualDisposableSvc`), verify zero residual processes/Event ID 26 popups, and archive the operator qualification receipt.
