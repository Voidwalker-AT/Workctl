# WorkCtl R8.3 SC.4 — Operator-Supervised Elevation Qualification Runbook

**Status:** Executable Operator Qualification Procedure (Operator-Gate Implementation Closure Complete; Live UAC / Live SCM Qualification Pending Explicit Operator Execution)  
**Scope:** Strictly restricted to the dedicated standalone disposable Windows service `QualDisposableTestSvc` (`QualDisposableTestSvc.exe`, `WIN32_OWN_PROCESS`).  
**Prohibited:** Never use `svchost.exe`, real Windows services, Windows Defender, Windows Sudo, Scoop, or installed `WorkCtl 1.0.0-rc.3` during qualification.

## 1. Prerequisites (Administrator Setup — Executed Manually by Operator)

1. **Deploy Verified Protected Broker Tree (Admin-Owned, Non-Admin Read-Only, Zero Reparse Points):**
   - Copy the frozen `WorkCtl.ElevationBroker` directory to `C:\Program Files\WorkCtl\ElevationBroker\`.
   - Copy the frozen `QualDisposableTestSvc` directory to `C:\Program Files\WorkCtl\Qualification\`.
   - Verify owner is `BUILTIN\Administrators` or `NT AUTHORITY\SYSTEM`, and remove any non-admin write/delete/ACL-modify rights (`icacls "C:\Program Files\WorkCtl" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "Users:(OI)(CI)RX"`).
   - Confirm self-check passes from protected location:
     ```powershell
     "C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe" --self-check
     "C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe" --self-check
     ```
     Verify `realElevationAllowed: true`, `trustState: "PROTECTED_SYSTEM_DEPLOYMENT"`, and `protectedNonceStorePath: "C:\\ProgramData\\WorkCtl\\ElevationBroker\\broker_nonces.json"`.

2. **Initialize Protected Nonce Storage Directory (`%ProgramData%`):**
   ```powershell
   New-Item -ItemType Directory -Force -Path "C:\ProgramData\WorkCtl\ElevationBroker" | Out-Null
   icacls "C:\ProgramData\WorkCtl\ElevationBroker" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
   ```
   Standard users MUST NOT have write, delete, or ACL-modify access to `C:\ProgramData\WorkCtl\ElevationBroker`.

3. **Register Dedicated Disposable Service (`WIN32_OWN_PROCESS`, Manual Start, Zero Side Effects):**
   > Note: Do NOT include `"WorkCtl"` in `DisplayName` so the protected `'WorkCtl'` service-family guard remains intact.
   ```powershell
   sc.exe create QualDisposableTestSvc binPath= "\"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe\"" start= demand type= own DisplayName= "Disposable Qualification Test Service"
   sc.exe qc QualDisposableTestSvc
   sc.exe query QualDisposableTestSvc
   ```

## 2. Supervised Operator Qualification Sequence

1. **Standard-User Read-Only & Dry-Run Checks (0 UAC):**
   - `workctl-next.exe svc dependencies QualDisposableTestSvc --json`
   - `workctl-next.exe svc start QualDisposableTestSvc --dry-run --json`
2. **Protected & Production-Blocked Refusal Checks (0 UAC):**
   - Default `ProductionBlocked` mode refuses real elevation (`BROKER_REAL_ELEVATION_BLOCKED`) without triggering UAC.
   - Protected services (e.g., `WinDefend`, `EventLog`, launch-protected PPL services, shared-host `WIN32_SHARE_PROCESS` services) are refused (`BLOCKED`) without triggering UAC.
3. **Restricted Qualification Mode (`BrokerExecutionMode.RestrictedQualification`, `--qualification-mode --interactive-confirm`):**
   - **UAC Cancel Control:** Cancel the Windows UAC prompt -> verify `CANCELLED_BEFORE_AUTHORIZATION`, zero broker process left running.
   - **Elevated Confirmation Deny Control:** Approve UAC, then click **No** (default) in the elevated `Win32TrustedElevatedConfirmationProvider` dialog -> verify `BLOCKED` (`ELEVATED_CONFIRMATION_DENIED`), zero SCM mutation, broker exits cleanly.
   - **Elevated Confirmation Approve Control (Start / Stop / Restart):** Approve UAC, inspect the broker-authoritative live metadata (`ServiceName`, `BinaryPath`, `ServiceAccount`, `LaunchProtectionStatus`, `RequestId`, `ExpiresAtUtc`), click **Yes** -> verify `VERIFIED_DESIRED_STATE`, `ExitVerified=true`, zero lingering `WorkCtl.ElevationBroker.exe`, and hashed nonce recorded in `C:\ProgramData\WorkCtl\ElevationBroker\broker_nonces.json`.
   - **Cross-Launch Replay Control:** Attempt to replay the same nonce -> verify `BLOCKED` (`NONCE_REPLAY_DETECTED`).

## 3. Mandatory Cleanup & Recovery

```powershell
sc.exe stop QualDisposableTestSvc
sc.exe delete QualDisposableTestSvc
Remove-Item -Recurse -Force "C:\ProgramData\WorkCtl\ElevationBroker" -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force "C:\Program Files\WorkCtl\Qualification" -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force "C:\Program Files\WorkCtl\ElevationBroker" -ErrorAction SilentlyContinue
Get-Process WorkCtl.ElevationBroker, QualDisposableTestSvc -ErrorAction SilentlyContinue
```
Verify `sc.exe query QualDisposableTestSvc` returns `1060` (does not exist) and zero lingering processes remain.