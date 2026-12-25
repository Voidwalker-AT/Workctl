<#
.SYNOPSIS
    WorkCtl R8.3 SC.4 Executable Operator Tooling & Trust-Boundary Test Harness (ER-01..ER-06 + OT-01..OT-06).
.DESCRIPTION
    Executes syntax checks, static non-recursive cleanup invariant checks, real frozen-candidate Preflight,
    positive non-privileged Rehearsal + Cleanup, and 26 discriminating negative controls (NC01..NC26)
    strictly against disposable non-privileged scratch fixtures. Never requests UAC or mutates real SCM/Program Files.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateDir,
    [Parameter(Mandatory)][string]$EvidenceZipPath,
    [Parameter(Mandatory)][string]$OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$modulePath = Join-Path $PSScriptRoot 'Sc4Qualification.Common.psm1'
$runnerPath = Join-Path $PSScriptRoot 'Invoke-WorkCtlSc4Qualification.ps1'
Import-Module -Name $modulePath -Force

if (-not (Test-Path -LiteralPath $OutputDir)) {
    [void][IO.Directory]::CreateDirectory($OutputDir)
}

$scratchRoot = Join-Path ([IO.Path]::GetTempPath()) ("workctl_sc4_harness_" + [Guid]::NewGuid().ToString('N').Substring(0, 12))
[void][IO.Directory]::CreateDirectory($scratchRoot)
$null = Set-Sc4HardenedDirectoryAcl -Path $scratchRoot -RehearsalMode

$results = New-Object 'System.Collections.Generic.List[object]'
function Add-TestResult {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $results.Add([PSCustomObject]@{ Name = $Name; Passed = $Passed; Detail = $Detail })
    Write-Output ("[{0}] {1} :: {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name, $Detail)
}

function Invoke-RunnerJson {
    param([hashtable]$RunnerParams)
    $raw = & $runnerPath @RunnerParams 2>&1
    $rc = $LASTEXITCODE
    $jsonText = ($raw | Where-Object { $_ -is [string] }) -join "`n"
    $obj = $null
    try { $obj = $jsonText | ConvertFrom-Json } catch { $obj = $null }
    return [PSCustomObject]@{ ExitCode = $rc; Receipt = $obj; Raw = $jsonText }
}

function New-MockServiceStateStore {
    param(
        [string]$InitialObservation = 'ABSENT',
        [int]$InitialNativeRc = 1060,
        [string]$InitialState = 'ABSENT',
        [object]$InitialConfig = $null,
        [switch]$ForceDeletePendingOnDelete,
        [switch]$ForceUnknownOnQuery
    )
    $st = [hashtable]::Synchronized(@{
        Observation = $InitialObservation
        NativeRc    = $InitialNativeRc
        State       = $InitialState
        Config      = $InitialConfig
        DeletePendingOnDelete = [bool]$ForceDeletePendingOnDelete
        UnknownOnQuery = [bool]$ForceUnknownOnQuery
        Calls       = (New-Object 'System.Collections.Generic.List[string]')
    })
    $adapter = {
        param($op, $svcName, $arg)
        $st.Calls.Add($op)
        if ($op -eq 'query') {
            if ($st.UnknownOnQuery) {
                return [PSCustomObject]@{ ServiceName = $svcName; ObservationState = 'UNKNOWN'; NativeErrorCode = 5; State = 'UNKNOWN'; Config = $null; RawOutput = 'ACCESS_DENIED'; Source = 'mock' }
            }
            return [PSCustomObject]@{ ServiceName = $svcName; ObservationState = $st.Observation; NativeErrorCode = $st.NativeRc; State = $st.State; Config = $st.Config; RawOutput = 'mock'; Source = 'mock' }
        }
        if ($op -eq 'create') {
            $st.Observation = 'PRESENT'
            $st.NativeRc = 0
            $st.State = 'STOPPED'
            $st.Config = [PSCustomObject]@{
                ServiceName      = $svcName
                BinaryPathName   = $arg.BinaryPathName
                ServiceStartName = $arg.ServiceStartName
                StartMode        = $arg.StartMode
                ServiceType      = $arg.ServiceType
                Dependencies     = @($arg.Dependencies)
                LaunchProtection = $arg.LaunchProtection
            }
            return $true
        }
        if ($op -eq 'stop') {
            $st.State = 'STOPPED'
            return $true
        }
        if ($op -eq 'delete') {
            if ($st.DeletePendingOnDelete) {
                $st.Observation = 'PRESENT'
                $st.NativeRc = 1072
                $st.State = 'DELETE_PENDING'
            } else {
                $st.Observation = 'ABSENT'
                $st.NativeRc = 1060
                $st.State = 'ABSENT'
                $st.Config = $null
            }
            return $true
        }
    }.GetNewClosure()
    return [PSCustomObject]@{ Store = $st; Adapter = $adapter }
}

function New-CleanProcessAdapter {
    return {
        param($bDir, $qDir)
        return [PSCustomObject]@{ Exited = $true; Verified = $true; ActiveProcesses = @(); Reason = 'None' }
    }
}

function Copy-CandidateFixture {
    param([string]$DestDir)
    [void][IO.Directory]::CreateDirectory($DestDir)
    foreach ($f in (Get-ChildItem -LiteralPath $CandidateDir -Recurse -File -Force)) {
        $rel = $f.FullName.Substring($CandidateDir.TrimEnd('\').Length + 1)
        $dst = Join-Path $DestDir $rel
        $dp = Split-Path -Parent $dst
        if (-not (Test-Path -LiteralPath $dp)) { [void][IO.Directory]::CreateDirectory($dp) }
        [IO.File]::Copy($f.FullName, $dst, $false)
    }
}

try {
    # --------------------------------------------------------------------------
    # 1. Static Syntax & Non-Recursive Cleanup Invariant Checks
    # --------------------------------------------------------------------------
    $parseOk = $true
    foreach ($sf in @($modulePath, $runnerPath, $PSCommandPath)) {
        $toks = $null; $errs = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile($sf, [ref]$toks, [ref]$errs)
        if ($errs.Count -gt 0) { $parseOk = $false }
    }
    Add-TestResult -Name 'STATIC_01_SyntaxParseAllScripts' -Passed $parseOk -Detail 'Parser::ParseFile on Common, Invoke, Test scripts'

    $modText = Get-Content -LiteralPath $modulePath -Raw -Encoding UTF8
    $runText = Get-Content -LiteralPath $runnerPath -Raw -Encoding UTF8
    $hasRecurseDelete = ($modText -match 'Remove-Item[^\r\n]*-Recurse') -or ($runText -match 'Remove-Item[^\r\n]*-Recurse')
    Add-TestResult -Name 'STATIC_02_ZeroRemoveItemRecurseInProdTooling' -Passed (-not $hasRecurseDelete) -Detail 'OT-04: Zero Remove-Item -Recurse in Common or Invoke'

    # --------------------------------------------------------------------------
    # 2. Live Read-Only Preflight against Frozen Candidate + Evidence ZIP
    # --------------------------------------------------------------------------
    $pfOut = Join-Path $scratchRoot 'preflight_out'
    $pfSvc = New-MockServiceStateStore -InitialObservation 'ABSENT' -InitialNativeRc 1060 -InitialState 'ABSENT'
    $pfRes = Invoke-RunnerJson -RunnerParams @{
        Mode = 'Preflight'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath
        OutputDir = $pfOut; RehearsalScratchRoot = (Join-Path $scratchRoot 'pf_scratch')
        RehearsalServiceAdapter = $pfSvc.Adapter
    }
    $pfOk = ($pfRes.ExitCode -eq 0) -and $pfRes.Receipt.Success -and ($pfRes.Receipt.Status -eq 'PreflightReady') -and ($pfRes.Receipt.Details.VerifiedFiles -eq 28)
    Add-TestResult -Name 'PREFLIGHT_01_FrozenCandidateVerified' -Passed $pfOk -Detail ("Status=$($pfRes.Receipt.Status), VerifiedFiles=$($pfRes.Receipt.Details.VerifiedFiles)")

    # --------------------------------------------------------------------------
    # 3. Positive End-to-End Rehearsal + Strict Cleanup
    # --------------------------------------------------------------------------
    $posScratch = Join-Path $scratchRoot 'pos_rehearsal'
    $posOut = Join-Path $scratchRoot 'pos_out'
    $posSvc = New-MockServiceStateStore -InitialObservation 'ABSENT' -InitialNativeRc 1060 -InitialState 'ABSENT'
    $posDeploy = Invoke-RunnerJson -RunnerParams @{
        Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath
        OutputDir = $posOut; RehearsalScratchRoot = $posScratch
        RehearsalServiceAdapter = $posSvc.Adapter
    }
    $posDeployOk = ($posDeploy.ExitCode -eq 0) -and $posDeploy.Receipt.Success -and ($posDeploy.Receipt.NativeAdapterCalls -ge 2) -and
                   (Test-Path -LiteralPath (Join-Path $posScratch 'ProgramFiles\WorkCtl\ElevationBroker\qualification_fixture_manifest.json')) -and
                   (Test-Path -LiteralPath (Join-Path $posScratch 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'))
    Add-TestResult -Name 'REHEARSAL_01_PositiveDeployAndVerify' -Passed $posDeployOk -Detail ("Status=$($posDeploy.Receipt.Status), NativeCalls=$($posDeploy.Receipt.NativeAdapterCalls)")

    $posClean = Invoke-RunnerJson -RunnerParams @{
        Mode = 'Cleanup'; OutputDir = $posOut; RehearsalScratchRoot = $posScratch
        RehearsalServiceAdapter = $posSvc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter)
    }
    $posCleanOk = ($posClean.ExitCode -eq 0) -and $posClean.Receipt.Success -and ($posClean.Receipt.Status -eq 'CleanedUp') -and
                  (-not (Test-Path -LiteralPath (Join-Path $posScratch 'ProgramFiles\WorkCtl\ElevationBroker'))) -and
                  (-not (Test-Path -LiteralPath (Join-Path $posScratch 'ProgramFiles\WorkCtl\Qualification'))) -and
                  (-not (Test-Path -LiteralPath (Join-Path $posScratch 'ProgramData\WorkCtl\ElevationBroker')))
    Add-TestResult -Name 'REHEARSAL_02_PositiveStrictCleanup' -Passed $posCleanOk -Detail ("Status=$($posClean.Receipt.Status), ServiceState=$($posSvc.Store.Observation)")
    # --------------------------------------------------------------------------
    # 4. Negative Controls NC01..NC16 (ER-01..ER-06 + Extended NC15)
    # --------------------------------------------------------------------------

    # NC01: Tampered candidate file hash rejected
    $nc01Cand = Join-Path $scratchRoot 'nc01_cand'; Copy-CandidateFixture -DestDir $nc01Cand
    [IO.File]::AppendAllText((Join-Path $nc01Cand 'qual_disposable_svc\QualDisposableTestSvc.deps.json'), ' ')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $nc01Cand; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = (Join-Path $scratchRoot 'nc01_s'); RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC01_TamperedCandidateFileHashRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -in @('CANDIDATE_SIZE_MISMATCH','CANDIDATE_HASH_MISMATCH')) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC02: Unexpected extra file in candidate rejected
    $nc02Cand = Join-Path $scratchRoot 'nc02_cand'; Copy-CandidateFixture -DestDir $nc02Cand
    [IO.File]::WriteAllText((Join-Path $nc02Cand 'qual_disposable_svc\rogue.txt'), 'rogue')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $nc02Cand; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = (Join-Path $scratchRoot 'nc02_s'); RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC02_UnexpectedExtraFileInCandidateRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'CANDIDATE_UNEXPECTED_FILE') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC03: Missing qual_disposable_svc file rejected
    $nc03Cand = Join-Path $scratchRoot 'nc03_cand'; Copy-CandidateFixture -DestDir $nc03Cand
    [IO.File]::Delete((Join-Path $nc03Cand 'qual_disposable_svc\QualDisposableTestSvc.runtimeconfig.json'))
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $nc03Cand; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = (Join-Path $scratchRoot 'nc03_s'); RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC03_MissingQualFileRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'CANDIDATE_FILE_MISSING') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC04: Non-existent / corrupt Evidence ZIP rejected
    $nc04Zip = Join-Path $scratchRoot 'nc04_bad.zip'
    [IO.File]::WriteAllText($nc04Zip, 'NOT_A_VALID_ZIP')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $CandidateDir; EvidenceZipPath = $nc04Zip; RehearsalScratchRoot = (Join-Path $scratchRoot 'nc04_s'); RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC04_TamperedEvidenceZipManifestRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -ne $null) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC05: Candidate directory reparse point rejected
    $nc05Link = Join-Path $scratchRoot 'nc05_junc'
    $null = cmd /c mklink /J "`"$nc05Link`"" "`"$CandidateDir`"" 2>&1
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $nc05Link; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = (Join-Path $scratchRoot 'nc05_s'); RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC05_CandidateReparsePointRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'CANDIDATE_REPARSE_POINT') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")
    $null = cmd /c rmdir "`"$nc05Link`"" 2>&1

    # NC06: Collision on existing BrokerDir rejected with NativeAdapterCalls == 0
    $nc06s = Join-Path $scratchRoot 'nc06_s'
    [void][IO.Directory]::CreateDirectory((Join-Path $nc06s 'ProgramFiles\WorkCtl\ElevationBroker'))
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc06s; RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC06_CollisionExistingBrokerDirRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'TARGET_COLLISION' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode), NativeCalls=$($r.Receipt.NativeAdapterCalls)")

    # NC07: Collision on existing QualDir rejected
    $nc07s = Join-Path $scratchRoot 'nc07_s'
    [void][IO.Directory]::CreateDirectory((Join-Path $nc07s 'ProgramFiles\WorkCtl\Qualification'))
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc07s; RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC07_CollisionExistingQualDirRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'TARGET_COLLISION' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC08: Collision on existing NonceFile rejected
    $nc08s = Join-Path $scratchRoot 'nc08_s'
    [void][IO.Directory]::CreateDirectory((Join-Path $nc08s 'ProgramData\WorkCtl\ElevationBroker'))
    [IO.File]::WriteAllText((Join-Path $nc08s 'ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'), 'preexisting')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc08s; RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC08_CollisionExistingNonceFileRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'TARGET_COLLISION' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC09: Collision on existing authoritative ledger rejected
    $nc09s = Join-Path $scratchRoot 'nc09_s'
    [void][IO.Directory]::CreateDirectory((Join-Path $nc09s 'ProgramData\WorkCtl\QualificationRuns'))
    [IO.File]::WriteAllText((Join-Path $nc09s 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'), '{}')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc09s; RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC09_CollisionExistingLedgerRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'TARGET_COLLISION' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC10: Collision on existing service (PRESENT) rejected
    $nc10s = Join-Path $scratchRoot 'nc10_s'
    $nc10Svc = New-MockServiceStateStore -InitialObservation 'PRESENT' -InitialNativeRc 0 -InitialState 'STOPPED'
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc10s; RehearsalServiceAdapter = $nc10Svc.Adapter }
    Add-TestResult -Name 'NC10_CollisionExistingServiceRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'SERVICE_COLLISION_OR_UNKNOWN' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC11: Missing ownership ledger blocks cleanup
    $nc11s = Join-Path $scratchRoot 'nc11_s'
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc11s; RehearsalServiceAdapter = $pfSvc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    Add-TestResult -Name 'NC11_MissingOwnershipLedgerBlocksCleanup' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'LEDGER_MISSING') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC12: Ledger path drift blocks cleanup
    $nc12s = Join-Path $scratchRoot 'nc12_s'
    $nc12Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc12s; RehearsalServiceAdapter = $nc12Svc.Adapter }
    $lp12 = Join-Path $nc12s 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'
    $l12 = Get-Content -LiteralPath $lp12 -Raw | ConvertFrom-Json
    $l12.Resources.BrokerDir.Path = 'C:\Windows\System32'
    Write-Sc4AtomicJson -Path $lp12 -Object $l12
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc12s; RehearsalServiceAdapter = $nc12Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    Add-TestResult -Name 'NC12_LedgerPathDriftBlocksCleanup' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'LEDGER_PATH_DRIFT') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC13: Missing RunId in ledger blocks cleanup
    $nc13s = Join-Path $scratchRoot 'nc13_s'
    $nc13Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc13s; RehearsalServiceAdapter = $nc13Svc.Adapter }
    $lp13 = Join-Path $nc13s 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'
    $l13 = Get-Content -LiteralPath $lp13 -Raw | ConvertFrom-Json
    $l13.RunId = ''
    Write-Sc4AtomicJson -Path $lp13 -Object $l13
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc13s; RehearsalServiceAdapter = $nc13Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    Add-TestResult -Name 'NC13_LedgerRunIdMissingBlocksCleanup' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'LEDGER_RUNID_MISSING') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC14: Rehearsal adapter strictly forbidden in production mode
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Preflight'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalServiceAdapter = $pfSvc.Adapter }
    Add-TestResult -Name 'NC14_RehearsalAdapterInProductionForbidden' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'REHEARSAL_ADAPTER_IN_PRODUCTION_FORBIDDEN') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC15 (EXTENDED OT-03): Service DeletePending stops cleanup BEFORE touching ANY filesystem resource
    $nc15s = Join-Path $scratchRoot 'nc15_s'
    $nc15Svc = New-MockServiceStateStore -ForceDeletePendingOnDelete
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc15s; RehearsalServiceAdapter = $nc15Svc.Adapter }
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc15s; RehearsalServiceAdapter = $nc15Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc15Intact = (Test-Path -LiteralPath (Join-Path $nc15s 'ProgramFiles\WorkCtl\ElevationBroker')) -and
                  (Test-Path -LiteralPath (Join-Path $nc15s 'ProgramFiles\WorkCtl\Qualification')) -and
                  (Test-Path -LiteralPath (Join-Path $nc15s 'ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'))
    $nc15Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'ServiceDeletePending') -and (-not $r.Receipt.Details.Cleanup.FilesystemTouched) -and $nc15Intact
    Add-TestResult -Name 'NC15_ServiceDeletePendingNotComplete' -Passed $nc15Ok -Detail ("Status=$($r.Receipt.Status), FsTouched=$($r.Receipt.Details.Cleanup.FilesystemTouched), RuntimeIntact=$nc15Intact")

    # NC16: Exclusive operation lock prevents overlapping run
    $nc16s = Join-Path $scratchRoot 'nc16_s'
    $lockDir16 = Join-Path $nc16s 'ProgramData\WorkCtl\QualificationRuns'
    [void][IO.Directory]::CreateDirectory($lockDir16)
    $heldLock = Enter-Sc4OperationLock -LockPath (Join-Path $lockDir16 'sc4_qualification.lock')
    try {
        $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc16s; RehearsalServiceAdapter = $pfSvc.Adapter }
        Add-TestResult -Name 'NC16_OverlapLockPreventsConcurrentRun' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'OPERATION_LOCK_HELD' -and $r.Receipt.NativeAdapterCalls -eq 0) -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")
    } finally {
        Exit-Sc4OperationLock -LockHandle $heldLock
    }

    # --------------------------------------------------------------------------
    # 5. Discriminating OT-01..OT-05 Trust-Boundary Controls (NC17..NC26)
    # --------------------------------------------------------------------------

    # NC17 (OT-01): Untrusted writable ACE on ownership ledger rejected before cleanup
    $nc17s = Join-Path $scratchRoot 'nc17_s'
    $nc17Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc17s; RehearsalServiceAdapter = $nc17Svc.Adapter }
    $lp17 = Join-Path $nc17s 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'
    $acl17 = Get-Acl -LiteralPath $lp17
    $usersSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-545')
    $acl17.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usersSid, [Security.AccessControl.FileSystemRights]::Write, [Security.AccessControl.AccessControlType]::Allow)))
    Set-Acl -LiteralPath $lp17 -AclObject $acl17
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc17s; RehearsalServiceAdapter = $nc17Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc17Intact = (Test-Path -LiteralPath (Join-Path $nc17s 'ProgramFiles\WorkCtl\Qualification'))
    Add-TestResult -Name 'NC17_UntrustedOwnershipLedgerRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'PROTECTED_PATH_UNTRUSTED' -and $nc17Intact) -Detail ("ErrorCode=$($r.Receipt.ErrorCode), RuntimeIntact=$nc17Intact")

    # NC18 (OT-01): Extra / expanded resource key in ownership ledger rejected
    $nc18s = Join-Path $scratchRoot 'nc18_s'
    $nc18Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc18s; RehearsalServiceAdapter = $nc18Svc.Adapter }
    $lp18 = Join-Path $nc18s 'ProgramData\WorkCtl\QualificationRuns\sc4_ownership_ledger.json'
    $l18 = Get-Content -LiteralPath $lp18 -Raw | ConvertFrom-Json
    $l18.Resources | Add-Member -NotePropertyName 'ExtraEvilDir' -NotePropertyValue ([PSCustomObject]@{ Path = 'C:\Windows\Temp' })
    Write-Sc4AtomicJson -Path $lp18 -Object $l18
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc18s; RehearsalServiceAdapter = $nc18Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    Add-TestResult -Name 'NC18_UnexpectedLedgerResourceRejected' -Passed ($r.ExitCode -ne 0 -and $r.Receipt.ErrorCode -eq 'LEDGER_RESOURCE_KEYS_INVALID') -Detail ("ErrorCode=$($r.Receipt.ErrorCode)")

    # NC19 (OT-02): Protected trust failure prior to native execution yields NativeAdapterCalls == 0
    $nc19s = Join-Path $scratchRoot 'nc19_s'
    $nc19Svc = New-MockServiceStateStore
    $nativeCount19 = [ref]0
    $nativeAdapter19 = {
        param($op, $exe, $arg)
        $nativeCount19.Value++
        return $true
    }.GetNewClosure()
    $r = Invoke-RunnerJson -RunnerParams @{
        Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath
        RehearsalScratchRoot = $nc19s; RehearsalServiceAdapter = $nc19Svc.Adapter
        RehearsalNativeAdapter = $nativeAdapter19; RehearsalFaultInject = 'FailTrustBeforeNative'
    }
    $nc19Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.ErrorCode -eq 'TRUST_PREREQUISITE_FAILED_BEFORE_NATIVE') -and ($r.Receipt.NativeAdapterCalls -eq 0) -and ($nativeCount19.Value -eq 0)
    Add-TestResult -Name 'NC19_ProtectedTrustFailureBeforeNativeExecution' -Passed $nc19Ok -Detail ("ErrorCode=$($r.Receipt.ErrorCode), NativeCalls=$($r.Receipt.NativeAdapterCalls), CallbackCalls=$($nativeCount19.Value)")

    # NC20 (OT-02): Production-only stage admission blocked when non-elevated or without -ConfirmPrivilegedAction
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'PrepareDeployment'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath }
    $nc20Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.ErrorCode -in @('PRIVILEGED_ADMISSION_DENIED','PRIVILEGED_CONFIRMATION_REQUIRED')) -and ($r.Receipt.NativeAdapterCalls -eq 0)
    Add-TestResult -Name 'NC20_ProductionOnlyStageAdmissionBlockedNonElevated' -Passed $nc20Ok -Detail ("ErrorCode=$($r.Receipt.ErrorCode), NativeCalls=$($r.Receipt.NativeAdapterCalls)")

    # NC21 (OT-05/OT-03): Service state UNKNOWN stops cleanup & preserves all runtime files
    $nc21s = Join-Path $scratchRoot 'nc21_s'
    $nc21Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc21s; RehearsalServiceAdapter = $nc21Svc.Adapter }
    $nc21Svc.Store.UnknownOnQuery = $true
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc21s; RehearsalServiceAdapter = $nc21Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc21Intact = (Test-Path -LiteralPath (Join-Path $nc21s 'ProgramFiles\WorkCtl\ElevationBroker')) -and
                  (Test-Path -LiteralPath (Join-Path $nc21s 'ProgramFiles\WorkCtl\Qualification')) -and
                  (Test-Path -LiteralPath (Join-Path $nc21s 'ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'))
    $nc21Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'UnresolvedServiceState') -and (-not $r.Receipt.Details.Cleanup.FilesystemTouched) -and $nc21Intact
    Add-TestResult -Name 'NC21_ServiceStateUnknownStopsCleanup' -Passed $nc21Ok -Detail ("Status=$($r.Receipt.Status), FsTouched=$($r.Receipt.Details.Cleanup.FilesystemTouched), RuntimeIntact=$nc21Intact")

    # NC22 (OT-05): Service config mismatch preserves service and runtime files
    $nc22s = Join-Path $scratchRoot 'nc22_s'
    $nc22Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc22s; RehearsalServiceAdapter = $nc22Svc.Adapter }
    $nc22Svc.Store.Config.ServiceStartName = 'LocalSystem'
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc22s; RehearsalServiceAdapter = $nc22Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc22Intact = ($nc22Svc.Store.Observation -eq 'PRESENT') -and (Test-Path -LiteralPath (Join-Path $nc22s 'ProgramFiles\WorkCtl\Qualification'))
    $nc22Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'ServiceConfigMismatch') -and (-not $r.Receipt.Details.Cleanup.FilesystemTouched) -and $nc22Intact
    Add-TestResult -Name 'NC22_ServiceConfigMismatchMarksUnresolved' -Passed $nc22Ok -Detail ("Status=$($r.Receipt.Status), ServiceStillPresent=$($nc22Svc.Store.Observation -eq 'PRESENT'), RuntimeIntact=$nc22Intact")

    # NC23 (OT-04): Unexpected untracked file in owned QualDir preserved & marks UnresolvedOwnership
    $nc23s = Join-Path $scratchRoot 'nc23_s'
    $nc23Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc23s; RehearsalServiceAdapter = $nc23Svc.Adapter }
    $unexpectedFile23 = Join-Path $nc23s 'ProgramFiles\WorkCtl\Qualification\operator_note.txt'
    [IO.File]::WriteAllText($unexpectedFile23, 'do not delete me')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc23s; RehearsalServiceAdapter = $nc23Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc23Preserved = (Test-Path -LiteralPath $unexpectedFile23) -and (Test-Path -LiteralPath (Split-Path -Parent $unexpectedFile23))
    $nc23Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'UnresolvedOwnership') -and $nc23Preserved
    Add-TestResult -Name 'NC23_UnexpectedFileInOwnedDirPreserved' -Passed $nc23Ok -Detail ("Status=$($r.Receipt.Status), Preserved=$nc23Preserved")

    # NC24 (OT-04): Modified tracked file in owned QualDir preserved & marks UnresolvedOwnership
    $nc24s = Join-Path $scratchRoot 'nc24_s'
    $nc24Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc24s; RehearsalServiceAdapter = $nc24Svc.Adapter }
    $trackedFile24 = Join-Path $nc24s 'ProgramFiles\WorkCtl\Qualification\QualDisposableTestSvc.deps.json'
    [IO.File]::AppendAllText($trackedFile24, ' ')
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc24s; RehearsalServiceAdapter = $nc24Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc24Preserved = (Test-Path -LiteralPath $trackedFile24)
    $nc24Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'UnresolvedOwnership') -and $nc24Preserved
    Add-TestResult -Name 'NC24_ChangedExpectedFileInOwnedDirPreserved' -Passed $nc24Ok -Detail ("Status=$($r.Receipt.Status), Preserved=$nc24Preserved")

    # NC25 (OT-04): Nested NTFS junction inside owned QualDir preserved & marks UnresolvedOwnership
    $nc25s = Join-Path $scratchRoot 'nc25_s'
    $nc25Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc25s; RehearsalServiceAdapter = $nc25Svc.Adapter }
    $nc25Target = Join-Path $scratchRoot 'nc25_external_target'
    [void][IO.Directory]::CreateDirectory($nc25Target)
    [IO.File]::WriteAllText((Join-Path $nc25Target 'canary.txt'), 'must_survive')
    $nestedJunc25 = Join-Path $nc25s 'ProgramFiles\WorkCtl\Qualification\nested_link'
    $null = cmd /c mklink /J "`"$nestedJunc25`"" "`"$nc25Target`"" 2>&1
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc25s; RehearsalServiceAdapter = $nc25Svc.Adapter; RehearsalProcessAdapter = (New-CleanProcessAdapter) }
    $nc25Preserved = (Test-Path -LiteralPath $nestedJunc25) -and (Test-Path -LiteralPath (Join-Path $nc25Target 'canary.txt'))
    $nc25Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'UnresolvedOwnership') -and $nc25Preserved
    Add-TestResult -Name 'NC25_NestedReparsePointInOwnedDirPreserved' -Passed $nc25Ok -Detail ("Status=$($r.Receipt.Status), JunctionAndCanaryPreserved=$nc25Preserved")
    $null = cmd /c rmdir "`"$nestedJunc25`"" 2>&1

    # NC26 (OT-03/OT-04): Active owned process stops cleanup & preserves all runtime files
    $nc26s = Join-Path $scratchRoot 'nc26_s'
    $nc26Svc = New-MockServiceStateStore
    $null = Invoke-RunnerJson -RunnerParams @{ Mode = 'Rehearse'; CandidateDir = $CandidateDir; EvidenceZipPath = $EvidenceZipPath; RehearsalScratchRoot = $nc26s; RehearsalServiceAdapter = $nc26Svc.Adapter }
    $activeProcAdapter = {
        param($bDir, $qDir)
        return [PSCustomObject]@{ Exited = $false; Verified = $true; ActiveProcesses = @([PSCustomObject]@{ Pid = 99999; Name = 'WorkCtl.ElevationBroker.exe' }); Reason = 'Owned broker process active' }
    }
    $r = Invoke-RunnerJson -RunnerParams @{ Mode = 'Cleanup'; RehearsalScratchRoot = $nc26s; RehearsalServiceAdapter = $nc26Svc.Adapter; RehearsalProcessAdapter = $activeProcAdapter }
    $nc26Intact = (Test-Path -LiteralPath (Join-Path $nc26s 'ProgramFiles\WorkCtl\ElevationBroker')) -and
                  (Test-Path -LiteralPath (Join-Path $nc26s 'ProgramFiles\WorkCtl\Qualification')) -and
                  (Test-Path -LiteralPath (Join-Path $nc26s 'ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'))
    $nc26Ok = ($r.ExitCode -ne 0) -and ($r.Receipt.Status -eq 'OwnedProcessesActive') -and (-not $r.Receipt.Details.Cleanup.FilesystemTouched) -and $nc26Intact
    Add-TestResult -Name 'NC26_UnresolvedProcessOwnershipStopsCleanup' -Passed $nc26Ok -Detail ("Status=$($r.Receipt.Status), FsTouched=$($r.Receipt.Details.Cleanup.FilesystemTouched), RuntimeIntact=$nc26Intact")

    $passedCount = @($results | Where-Object { $_.Passed }).Count
    $failedCount = @($results | Where-Object { -not $_.Passed }).Count
    $summary = [ordered]@{
        SchemaVersion     = '1.0'
        TimestampUtc      = (Get-Date).ToUniversalTime().ToString('o')
        PowerShellVersion = $PSVersionTable.PSVersion.ToString()
        TotalTests        = $results.Count
        Passed            = $passedCount
        Failed            = $failedCount
        AllPassed         = ($failedCount -eq 0)
        Results           = $results.ToArray()
    }
    Write-Sc4AtomicJson -Path (Join-Path $OutputDir 'harness_summary.json') -Object $summary
    Write-Output ("HARNESS_SUMMARY: Passed=$passedCount / $($results.Count), Failed=$failedCount")
    if ($failedCount -gt 0) { exit 1 }
    exit 0
}
finally {
    if (Test-Path -LiteralPath $scratchRoot) {
        try { [IO.Directory]::Delete($scratchRoot, $true) } catch { }
    }
}
