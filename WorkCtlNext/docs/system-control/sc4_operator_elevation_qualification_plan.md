# WorkCtl R8.3 SC.4 / SC.4.1 ? Operator-Supervised Live UAC Qualification Plan

> **HARD STOP NOTICE:** This plan MUST ONLY be executed manually by the workstation operator with explicit UAC consent. Never run this plan unattended.

## 1. Prerequisites
- Deploy `WorkCtl.ElevationBroker.exe` and its companion runtime files (`*.dll`, `*.deps.json`, `*.runtimeconfig.json`) into a protected `Program Files` directory owned by `Administrators` / `SYSTEM` / `TrustedInstaller` with no standard-user write ACLs and zero reparse points in the ancestor chain.
- Verify `workctl elevate doctor --json` reports `trustTier = "OPERATOR_QUALIFICATION_PENDING"` (or `PROTECTED_DEPLOYMENT_VERIFIED`) and matches the sealed `CanonicalExecutableSha256`.
- Verify protocol constants match source of truth (`ElevationBrokerModels.cs`):
  - `ProtocolVersion = "1.0"`
  - `MaxFrameBytes = 32768`
  - `MaxJsonDepth = 8`
  - `MaxRequestLifetimeSeconds = 120`
  - `DefaultPollBudgetMs = 15000`

## 2. Create a Non-Protected Disposable Test Service
> **CRITICAL:** Do NOT name the disposable service with a `WorkCtl*` prefix, because `ServiceProtectionPolicy` permanently blocks all `WorkCtl*` service names. Use a neutral name such as **`QualDisposableTestSvc`**.

From an explicitly elevated operator terminal:
```powershell
sc.exe create QualDisposableTestSvc binPath= "C:\Windows\System32\svchost.exe -k LocalService" start= demand DisplayName= "Qualification Disposable Test Service"
sc.exe query QualDisposableTestSvc
```

## 3. Supervised Qualification Checks (Manual UAC Approval)
1. **Standard-user preview & dry-run (no UAC):**
   - `workctl svc dependencies QualDisposableTestSvc --json`
   - `workctl svc start QualDisposableTestSvc --dry-run --json`
2. **Protected service refusal (no UAC):**
   - `workctl svc stop WinDefend --execute --json` -> MUST return `BLOCKED` without launching broker or UAC.
3. **Interactive elevated-side confirmation denial:**
   - Trigger scoped broker for `QualDisposableTestSvc` and deny confirmation -> MUST return `ELEVATED_CONFIRMATION_REQUIRED` / denied with zero native dispatch.
4. **Interactive elevated-side confirmation approval:**
   - Approve single-use operation -> verify broker exits cleanly (`zero lingering WorkCtl.ElevationBroker.exe`), nonce is recorded in `BrokerNonceStore` (SHA-256 hash only), and replay of the same nonce is rejected (`REPLAY_DETECTED`).

## 4. Mandatory Cleanup
```powershell
sc.exe stop QualDisposableTestSvc
sc.exe delete QualDisposableTestSvc
```
