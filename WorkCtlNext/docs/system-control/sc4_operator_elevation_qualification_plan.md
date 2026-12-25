# WorkCtl R8.3 SC.4 — Operator-Supervised Live Elevation Qualification Runbook

**Authoritative Scope:** Narrowly restricted live operator qualification of `WorkCtl.ElevationBroker.exe` against the single disposable service `QualDisposableTestSvc` (`NT AUTHORITY\LocalService`, `Manual`/`Demand` start).
**Executable Tooling (Single Source of Truth):** Operational logic lives exclusively in `WorkCtlNext/scripts/sc4/Invoke-WorkCtlSc4Qualification.ps1` and `WorkCtlNext/scripts/sc4/Sc4Qualification.Common.psm1` (verified by `WorkCtlNext/scripts/sc4/Test-WorkCtlSc4Qualification.ps1`). Do not duplicate or manually stitch PowerShell fragments across terminal sessions.
**Safety Contract:** Default invocation displays read-only `Help`. There is no unattended execute-everything mode, no automatic UAC elevation, and no automatic broker confirmation approval. Privileged stages require an explicitly human-elevated Administrator PowerShell session plus `-ConfirmPrivilegedAction`. Ordinary production privileged execution remains blocked until live operator qualification is completed and separately authorized.

## Authoritative Resource Identities (PF-01 / ER-01–ER-05)
- **Qualification Service Name:** `QualDisposableTestSvc` (never `WorkCtlQualDisposableTestSvc`)
- **Service Account / Start Type:** `NT AUTHORITY\LocalService` / `Manual` (`demand`) / `Win32OwnProcess` / Launch Protection `None`
- **Protected Broker Directory:** `C:\Program Files\WorkCtl\ElevationBroker`
- **Protected Broker Executable:** `C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe`
- **Trusted Fixture Manifest:** `C:\Program Files\WorkCtl\ElevationBroker\qualification_fixture_manifest.json` (generated strictly from sealed verified hashes after destination verification; never from unverified destination files)
- **Protected Qualification Directory:** `C:\Program Files\WorkCtl\Qualification`
- **Protected Qualification Executable:** `C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe`
- **Protected Nonce Directory:** `C:\ProgramData\WorkCtl\ElevationBroker`
- **Authoritative Nonce Store File:** `C:\ProgramData\WorkCtl\ElevationBroker\broker_nonces.json` (never `nonces.json`)
- **Per-Run Ownership Ledger Directory:** `C:\ProgramData\WorkCtl\QualificationRuns`

## Runtime Dependency Closure (PF-06)
- **App-local closure (4 files, zero third-party DLLs):** `QualDisposableTestSvc.exe`, `QualDisposableTestSvc.dll`, `QualDisposableTestSvc.deps.json`, `QualDisposableTestSvc.runtimeconfig.json` (verified under `qual_disposable_svc/` in the frozen retained candidate).
- **Machine-wide shared runtime prerequisite:** `Microsoft.NETCore.App` `10.0.*` (`net10.0`) under `C:\Program Files\dotnet\shared\Microsoft.NETCore.App` for `NT AUTHORITY\LocalService`.

## Deadline, Trust & Ownership Guarantees
- **Deadlines (OP-01 / PF-04 / PF-05):** Connect `10s` · Monotonic Local Confirmation `45s` (`Stopwatch.GetTimestamp`) · Native Budget `20s` · Client Response Wait `70s` (clamped `<=115s`) · Exit Verification `10s`. Any failure after `TransmissionStarted` conservatively reports `OUTCOME_UNKNOWN` with zero silent retries; unexpected extra pipe bytes trigger immediate pre-dispatch cancellation (`IPC_PROTOCOL_VIOLATION_UNEXPECTED_DATA`).
- **Trust & ACL Verification (ER-02):** Uses SID-based checks (`S-1-5-18`, `S-1-5-32-544`, TrustedInstaller) with individual mutation-relevant `FileSystemRights` bits (never composite `Modify`/`FullControl` overlap), allowing read-only `BUILTIN\Users` (`S-1-5-32-545`), rejecting non-admin write/create/delete/ACL rights, untrusted owners, untrusted ancestors, and reparse points, and reusing read-only `WorkCtl.ElevationBroker.exe --self-check`.
- **Cross-Session Context & Atomic Ownership Ledger (ER-04 / ER-05):** Versioned `run_context.json` and atomic `<RunId>.ownership.json` (states: `Planned`, `CreationAttempted`, `CreationVerified`, `CreationFailed`, `CleanupPending`, `CleanupVerified`, `UnresolvedOwnership`, `PreExistingUntouched`). Privileged stages never trust arbitrary paths from a standard-user context file and always revalidate authoritative production paths and sealed archive hashes. Cleanup never removes `CreationAttempted`, `CreationFailed`, `PreExistingUntouched`, or `UnresolvedOwnership` resources, and never marks service cleanup complete while deletion is pending.

## Executable Operator Procedure

### Step 1 — Read-Only Host & Candidate Preflight (Standard Non-Elevated Shell)
Run first. **STOP immediately** if exit code != `0`.
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File '<REPO_ROOT>\WorkCtlNext\scripts\sc4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Stage Preflight `
  -CandidateRoot 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -ExpectedEvidenceZipSha256 '472d5946883f0f2391712a893c9d351859c0b69a0bf51fe2ea393d012558fd40'
```

### Step 2 — Non-Privileged Deployment Rehearsal (Standard Non-Elevated Shell)
Exercises the exact deployment, verification, fresh-session continuation, and cleanup logic inside a disposable scratch directory (zero UAC, zero `Program Files`/`ProgramData` writes, zero real SCM changes):
```powershell
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("sc4_rehearsal_" + (Get-Date -Format 'yyyyMMddHHmmss'))
$ctx     = Join-Path $scratch 'run_context.json'
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File '<REPO_ROOT>\WorkCtlNext\scripts\sc4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Stage Rehearse -CandidateRoot 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -ExpectedEvidenceZipSha256 '472d5946883f0f2391712a893c9d351859c0b69a0bf51fe2ea393d012558fd40' `
  -RehearsalScratchRoot $scratch -RunContextPath $ctx
```
Then run `-Stage VerifyDeployment`, `-Stage InspectQualificationState`, and `-Stage Cleanup` in fresh shells passing `-RehearsalScratchRoot $scratch -RunContextPath $ctx`.

### Step 3 — Explicitly Authorized Protected Deployment (Human-Elevated Administrator Shell ONLY)
Only proceed after Steps 1 and 2 succeed:
```powershell
& 'C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe' -NoProfile -File '<REPO_ROOT>\WorkCtlNext\scripts\sc4\Invoke-WorkCtlSc4Qualification.ps1' `
  -Stage PrepareDeployment `
  -CandidateRoot 'E:\Workspace\Audits\WorkCtl\Retained_Candidates\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata' `
  -EvidenceZipPath 'E:\Workspace\Audits\WorkCtl\WorkCtl_R8_3_SC_4_Operator_Preflight_Errata_Evidence.zip' `
  -ExpectedEvidenceZipSha256 '472d5946883f0f2391712a893c9d351859c0b69a0bf51fe2ea393d012558fd40' `
  -RunContextPath '<OPERATOR_RUN_CONTEXT_JSON>' `
  -ConfirmPrivilegedAction
```

### Step 4 — Deployment Verification & Live Operator UAC / Confirmation (Standard Non-Elevated Shell)
1. Verify deployment: `Invoke-WorkCtlSc4Qualification.ps1 -Stage VerifyDeployment -RunContextPath '<OPERATOR_RUN_CONTEXT_JSON>'`
2. Execute the restricted live operator qualification command (`workctl-next.exe elevate qualify-service ...`) interactively, observing each UAC prompt, elevated confirmation dialog display, explicit approval/denial click, and clean dialog close (closing `ACTUAL_DIALOG_LIFECYCLE_PENDING_OPERATOR`), followed by independent `sc.exe query QualDisposableTestSvc` verification and live negative controls (UAC cancel, confirmation deny, non-disposable service rejection).
3. Collect final receipt: `Invoke-WorkCtlSc4Qualification.ps1 -Stage CollectReceipt -RunContextPath '<OPERATOR_RUN_CONTEXT_JSON>' -ReceiptOutputPath '<RECEIPT_JSON>'`

### Step 5 — Cleanup & Interrupted-Run Recovery (Human-Elevated Administrator Shell ONLY)
- Normal cleanup: `Invoke-WorkCtlSc4Qualification.ps1 -Stage Cleanup -RunContextPath '<OPERATOR_RUN_CONTEXT_JSON>' -ConfirmPrivilegedAction`
- Interrupted-run recovery: `Invoke-WorkCtlSc4Qualification.ps1 -Stage Recover -RunContextPath '<OPERATOR_RUN_CONTEXT_JSON>' -ConfirmPrivilegedAction`

## Canonical Roadmap Preservation
- **SC.5:** Windows Sudo and reversible power management (not started; blocked until SC.4 live qualification closes).
- **SC.6:** OmenMon and supported OEM hardware, thermal, fan, and GPU control.
- **SC.7:** Unified contextual system intelligence.
- **R8.2 & F2–F12 Tracks:** Preserved unchanged.
