<#
.SYNOPSIS
    WorkCtl R8.3 SC.4 Operator Elevation Qualification Runner (OT-01..OT-06 Trust-Boundary Hardened).
.DESCRIPTION
    Executes Preflight, Rehearse, PrepareDeployment, Cleanup, or Recover with:
      - OT-01: Authoritative administrator-protected ownership ledger & exclusive operation lock
      - OT-02: Strict protected deployment trust ordering before any native execution
      - OT-03: Strict cleanup dependency ordering (service ABSENT + processes exited before filesystem)
      - OT-04: Exact non-recursive leaf-file and empty-directory ownership cleanup
      - OT-05: Authoritative tri-state SCM observation (PRESENT / ABSENT / UNKNOWN) and full config verification
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Preflight', 'Rehearse', 'PrepareDeployment', 'Cleanup', 'Recover')]
    [string]$Mode,

    [string]$CandidateDir,
    [string]$EvidenceZipPath,
    [string]$OutputDir,
    [string]$RehearsalScratchRoot,
    [switch]$ConfirmPrivilegedAction,

    # Rehearsal-only controlled test adapters (strictly forbidden in production mode)
    [scriptblock]$RehearsalServiceAdapter = $null,
    [scriptblock]$RehearsalProcessAdapter = $null,
    [scriptblock]$RehearsalNativeAdapter  = $null,
    [ValidateSet('', 'FailTrustBeforeNative')]
    [string]$RehearsalFaultInject = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$modulePath = Join-Path $PSScriptRoot 'Sc4Qualification.Common.psm1'
Import-Module -Name $modulePath -Force

function Get-Sc4ModePaths {
    param([string]$ScratchRoot)
    $c = Get-Sc4ExpectedConstants
    if ([string]::IsNullOrWhiteSpace($ScratchRoot)) {
        return [PSCustomObject]@{
            IsRehearsal     = $false
            TrustAnchorRoot = $null
            BrokerDir       = $c.BrokerDir
            QualDir         = $c.QualDir
            NonceDir        = $c.NonceDir
            NonceFile       = $c.NonceFile
            LedgerDir       = $c.LedgerDir
            LedgerPath      = $c.LedgerPath
            LockPath        = $c.LockPath
            ServiceName     = $c.ServiceName
        }
    }
    $rootFull = [IO.Path]::GetFullPath($ScratchRoot)
    $qualDir  = Join-Path $rootFull 'ProgramFiles\WorkCtl\Qualification'
    $ledgerDir = Join-Path $rootFull 'ProgramData\WorkCtl\QualificationRuns'
    $nonceDir  = Join-Path $rootFull 'ProgramData\WorkCtl\ElevationBroker'
    return [PSCustomObject]@{
        IsRehearsal     = $true
        TrustAnchorRoot = $rootFull
        BrokerDir       = (Join-Path $rootFull 'ProgramFiles\WorkCtl\ElevationBroker')
        QualDir         = $qualDir
        NonceDir        = $nonceDir
        NonceFile       = (Join-Path $nonceDir 'broker_nonces.json')
        LedgerDir       = $ledgerDir
        LedgerPath      = (Join-Path $ledgerDir 'sc4_ownership_ledger.json')
        LockPath        = (Join-Path $ledgerDir 'sc4_qualification.lock')
        ServiceName     = $c.ServiceName
    }
}

$paths = Get-Sc4ModePaths -ScratchRoot $RehearsalScratchRoot
$nativeAdapterCalls = 0
$lockHandle = $null

$receipt = [ordered]@{
    SchemaVersion      = '1.0'
    Mode               = $Mode
    IsRehearsal        = $paths.IsRehearsal
    TimestampUtc       = (Get-Date).ToUniversalTime().ToString('o')
    RunId              = $null
    Success            = $false
    Status             = 'Failed'
    NativeAdapterCalls = 0
    ErrorCode          = $null
    ErrorMessage       = $null
    Details            = [ordered]@{}
}

try {
    # Guard 1: Rehearsal-only adapters/faults strictly forbidden outside rehearsal mode
    if (-not $paths.IsRehearsal) {
        if ($null -ne $RehearsalServiceAdapter -or $null -ne $RehearsalProcessAdapter -or $null -ne $RehearsalNativeAdapter -or -not [string]::IsNullOrWhiteSpace($RehearsalFaultInject)) {
            Stop-Sc4WithError -Code 'REHEARSAL_ADAPTER_IN_PRODUCTION_FORBIDDEN' -Message 'Rehearsal adapters and fault injection are forbidden when RehearsalScratchRoot is not specified.'
        }
    }

    # Guard 2: Production-only privileged stage admission (OT-02)
    if (-not $paths.IsRehearsal -and $Mode -in @('PrepareDeployment', 'Cleanup', 'Recover')) {
        if (-not (Test-Sc4IsElevatedAdmin)) {
            Stop-Sc4WithError -Code 'PRIVILEGED_ADMISSION_DENIED' -Message "Mode '$Mode' in production requires an elevated Administrator PowerShell session."
        }
        if (-not $ConfirmPrivilegedAction) {
            Stop-Sc4WithError -Code 'PRIVILEGED_CONFIRMATION_REQUIRED' -Message "Mode '$Mode' in production requires explicit -ConfirmPrivilegedAction."
        }
    }

    if ($Mode -eq 'Rehearse' -and -not $paths.IsRehearsal) {
        Stop-Sc4WithError -Code 'REHEARSE_SCRATCH_REQUIRED' -Message 'Mode Rehearse requires -RehearsalScratchRoot.'
    }

    if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
        if (-not (Test-Path -LiteralPath $OutputDir)) {
            [void][IO.Directory]::CreateDirectory($OutputDir)
        }
    }

    # ==========================================================================
    # MODE: PREFLIGHT (Read-Only)
    # ==========================================================================
    if ($Mode -eq 'Preflight') {
        if ([string]::IsNullOrWhiteSpace($CandidateDir) -or [string]::IsNullOrWhiteSpace($EvidenceZipPath)) {
            Stop-Sc4WithError -Code 'PREFLIGHT_ARGS_MISSING' -Message 'Preflight requires -CandidateDir and -EvidenceZipPath.'
        }
        $sealed = Get-Sc4SealedCandidateManifest -CandidateDir $CandidateDir -EvidenceZipPath $EvidenceZipPath
        $inv = Test-Sc4CandidateInventory -SealedManifest $sealed
        $svcObs = Get-Sc4ServiceState -ServiceName $paths.ServiceName -ServiceAdapter $RehearsalServiceAdapter

        $collisions = [ordered]@{
            BrokerDirExists  = (Test-Path -LiteralPath $paths.BrokerDir)
            QualDirExists    = (Test-Path -LiteralPath $paths.QualDir)
            NonceFileExists  = (Test-Path -LiteralPath $paths.NonceFile)
            LedgerExists     = (Test-Path -LiteralPath $paths.LedgerPath)
            ServiceState     = $svcObs.ObservationState
            ServiceNativeRc  = $svcObs.NativeErrorCode
        }
        $hasCollision = $collisions.BrokerDirExists -or $collisions.QualDirExists -or $collisions.NonceFileExists -or $collisions.LedgerExists -or ($svcObs.ObservationState -ne 'ABSENT')

        $receipt.Success = $true
        $receipt.Status  = if ($hasCollision) { 'PreflightBlockedCollision' } else { 'PreflightReady' }
        $receipt.Details = [ordered]@{
            PowerShellVersion = $PSVersionTable.PSVersion.ToString()
            IsElevatedAdmin   = (Test-Sc4IsElevatedAdmin)
            CandidateRoot     = $sealed.CandidateRoot
            EvidenceZipPath   = $sealed.EvidenceZipPath
            VerifiedFiles     = $inv.VerifiedFileCount
            BrokerFiles       = $inv.BrokerFileCount
            QualFiles         = $inv.QualFileCount
            TotalBytes        = $inv.TotalBytes
            Collisions        = $collisions
            ReadyForDeploy    = (-not $hasCollision)
        }
        if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
            Write-Sc4AtomicJson -Path (Join-Path $OutputDir 'preflight_receipt.json') -Object $receipt
        }
    }
    # ==========================================================================
    # MODE: REHEARSE / PREPARE DEPLOYMENT (Strict OT-02 Trust Ordering)
    # ==========================================================================
    elseif ($Mode -in @('Rehearse', 'PrepareDeployment')) {
        if ([string]::IsNullOrWhiteSpace($CandidateDir) -or [string]::IsNullOrWhiteSpace($EvidenceZipPath)) {
            Stop-Sc4WithError -Code 'DEPLOY_ARGS_MISSING' -Message "$Mode requires -CandidateDir and -EvidenceZipPath."
        }
        $runId = [Guid]::NewGuid().ToString('N')
        $receipt.RunId = $runId
        $rehearsalFlag = $paths.IsRehearsal

        # Step 1: Verify sealed source manifest & full candidate inventory
        $sealed = Get-Sc4SealedCandidateManifest -CandidateDir $CandidateDir -EvidenceZipPath $EvidenceZipPath
        $inv = Test-Sc4CandidateInventory -SealedManifest $sealed

        # Step 2: Verify existing ancestor chain trust BEFORE creating any directory or running any native command
        foreach ($tp in @($paths.BrokerDir, $paths.QualDir, $paths.NonceDir, $paths.LedgerDir)) {
            $null = Test-Sc4AncestorChainTrust -TargetPath $tp -StopAtRoot $paths.TrustAnchorRoot -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag -CheckAclOnExistingAncestors
        }

        # Step 3: Reject collisions (filesystem & SCM tri-state)
        if (Test-Path -LiteralPath $paths.BrokerDir)  { Stop-Sc4WithError -Code 'TARGET_COLLISION' -Message "BrokerDir already exists: $($paths.BrokerDir)" }
        if (Test-Path -LiteralPath $paths.QualDir)    { Stop-Sc4WithError -Code 'TARGET_COLLISION' -Message "QualDir already exists: $($paths.QualDir)" }
        if (Test-Path -LiteralPath $paths.NonceFile)  { Stop-Sc4WithError -Code 'TARGET_COLLISION' -Message "NonceFile already exists: $($paths.NonceFile)" }
        if (Test-Path -LiteralPath $paths.LedgerPath) { Stop-Sc4WithError -Code 'TARGET_COLLISION' -Message "Authoritative ledger already exists: $($paths.LedgerPath)" }

        $svcPre = Get-Sc4ServiceState -ServiceName $paths.ServiceName -ServiceAdapter $RehearsalServiceAdapter
        if ($svcPre.ObservationState -ne 'ABSENT') {
            Stop-Sc4WithError -Code 'SERVICE_COLLISION_OR_UNKNOWN' -Message "Service '$($paths.ServiceName)' must be ABSENT before deploy; observed '$($svcPre.ObservationState)' (rc=$($svcPre.NativeErrorCode))."
        }

        # Step 4: Ensure LedgerDir with hardened ACL and acquire exclusive operation lock
        $null = New-Sc4ProtectedDirectoryExclusive -Path $paths.LedgerDir -AllowExistingIfParent -RehearsalMode:$rehearsalFlag
        $lockHandle = Enter-Sc4OperationLock -LockPath $paths.LockPath

        # Step 5: Create protected deployment directories exclusively + harden ACLs + verify trust
        $null = New-Sc4ProtectedDirectoryExclusive -Path $paths.BrokerDir -GrantUsersReadExecute -RehearsalMode:$rehearsalFlag
        $null = New-Sc4ProtectedDirectoryExclusive -Path $paths.QualDir -GrantLocalServiceReadExecute -GrantUsersReadExecute -RehearsalMode:$rehearsalFlag
        $null = New-Sc4ProtectedDirectoryExclusive -Path $paths.NonceDir -GrantLocalServiceModify -RehearsalMode:$rehearsalFlag

        # Step 6: Initialize authoritative ownership ledger exclusively (CreateNewOnly) & verify trust
        $expectedQualExe = Join-Path $paths.QualDir 'QualDisposableTestSvc.exe'
        $ledgerObj = [ordered]@{
            SchemaVersion   = '1.0'
            RunId           = $runId
            Mode            = if ($rehearsalFlag) { 'Rehearsal' } else { 'Production' }
            CreatedUtc      = (Get-Date).ToUniversalTime().ToString('o')
            Status          = 'Deploying'
            CandidateRoot   = $sealed.CandidateRoot
            EvidenceZipPath = $sealed.EvidenceZipPath
            Resources       = [ordered]@{
                BrokerDir = [ordered]@{ Path = $paths.BrokerDir; CreatedFiles = @() }
                QualDir   = [ordered]@{ Path = $paths.QualDir;   CreatedFiles = @() }
                NonceDir  = [ordered]@{ Path = $paths.NonceDir }
                NonceFile = [ordered]@{ Path = $paths.NonceFile; ExpectedSha256 = $null; ExpectedBytes = [int64]0 }
                Service   = [ordered]@{
                    Name       = $paths.ServiceName
                    BinaryPath = ('"{0}"' -f $expectedQualExe)
                    Account    = (Get-Sc4ExpectedConstants).ServiceAccount
                    StartMode  = (Get-Sc4ExpectedConstants).ServiceStartMode
                    Created    = $false
                }
            }
        }
        Write-Sc4AtomicJson -Path $paths.LedgerPath -Object $ledgerObj -CreateNewOnly
        $null = Test-Sc4ProtectedPathTrust -Path $paths.LedgerPath -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag -ContextLabel 'ownership_ledger'

        # Step 7: Copy & verify EVERY deployed file (hash, size, owner, ACL, non-reparse)
        $brokerFiles = Copy-Sc4AndVerifyGroup -SealedManifest $sealed -Group 'elevation_broker' -DestinationDir $paths.BrokerDir -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag
        $qualFiles   = Copy-Sc4AndVerifyGroup -SealedManifest $sealed -Group 'qual_disposable_svc' -DestinationDir $paths.QualDir -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag

        # Step 8: Write & verify qualification_fixture_manifest.json in BrokerDir (matching Program.cs ResolveProductionFixtureManifestPath)
        $fixtureReceipt = Write-Sc4QualificationFixtureManifest -SealedManifest $sealed -BrokerDir $paths.BrokerDir -QualDir $paths.QualDir -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag
        $allBrokerFiles = @($brokerFiles) + @([PSCustomObject]@{
            FileName       = $fixtureReceipt.FileName
            ExpectedSha256 = $fixtureReceipt.ExpectedSha256
            ExpectedBytes  = $fixtureReceipt.ExpectedBytes
        })

        $ledgerObj.Resources.BrokerDir.CreatedFiles = @($allBrokerFiles)
        $ledgerObj.Resources.QualDir.CreatedFiles   = @($qualFiles)
        Write-Sc4AtomicJson -Path $paths.LedgerPath -Object $ledgerObj

        # Step 9: Re-verify authoritative ledger & protected trust BEFORE permitting ANY native operation
        $null = Test-Sc4AuthoritativeLedger -LedgerPath $paths.LedgerPath -ExpectedPaths $paths -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag

        # Controlled rehearsal fault injection point: proves NativeAdapterCalls == 0 if trust fails before native execution
        if ($rehearsalFlag -and $RehearsalFaultInject -eq 'FailTrustBeforeNative') {
            Stop-Sc4WithError -Code 'TRUST_PREREQUISITE_FAILED_BEFORE_NATIVE' -Message 'Simulated protected trust prerequisite failure prior to native execution.'
        }

        # Step 10: ONLY AFTER ALL TRUST CHECKS PASS -> permit native operations
        $brokerExe = Join-Path $paths.BrokerDir 'WorkCtl.ElevationBroker.exe'
        if ($rehearsalFlag) {
            if ($null -ne $RehearsalNativeAdapter) {
                $nativeAdapterCalls++
                $initRes = & $RehearsalNativeAdapter 'init-nonce-store' $brokerExe $paths.NonceFile
                $nativeAdapterCalls++
                $svcCreateRes = & $RehearsalServiceAdapter 'create' $paths.ServiceName ([PSCustomObject]@{
                    BinaryPathName   = ('"{0}"' -f $expectedQualExe)
                    ServiceStartName = (Get-Sc4ExpectedConstants).ServiceAccount
                    StartMode        = 'Manual'
                    ServiceType      = 'WIN32_OWN_PROCESS'
                    Dependencies     = @()
                    LaunchProtection = 'None'
                })
                $nativeAdapterCalls++
                $selfCheckRes = & $RehearsalNativeAdapter 'self-check' $brokerExe $paths.QualDir
            } else {
                # Default non-privileged rehearsal adapter: creates local scratch nonce file & validates service adapter
                $nativeAdapterCalls++
                [IO.File]::WriteAllText($paths.NonceFile, ("REHEARSAL_NONCE_STORE:" + $runId), (New-Object System.Text.UTF8Encoding($false)))
                if ($null -ne $RehearsalServiceAdapter) {
                    $nativeAdapterCalls++
                    $null = & $RehearsalServiceAdapter 'create' $paths.ServiceName ([PSCustomObject]@{
                        BinaryPathName   = ('"{0}"' -f $expectedQualExe)
                        ServiceStartName = (Get-Sc4ExpectedConstants).ServiceAccount
                        StartMode        = 'Manual'
                        ServiceType      = 'WIN32_OWN_PROCESS'
                        Dependencies     = @()
                        LaunchProtection = 'None'
                    })
                }
                $nativeAdapterCalls++
            }
        } else {
            # Production privileged native execution (requires admin + -ConfirmPrivilegedAction, already gated above)
            $nativeAdapterCalls++
            $initOut = & $brokerExe --init-nonce-store 2>&1
            if ($LASTEXITCODE -ne 0) {
                Stop-Sc4WithError -Code 'BROKER_INIT_NONCE_FAILED' -Message ("Broker --init-nonce-store failed (rc=$LASTEXITCODE): " + ($initOut -join ' '))
            }
            $nativeAdapterCalls++
            $scPath = Join-Path ([Environment]::GetFolderPath('System')) 'sc.exe'
            $binArg = '"{0}"' -f $expectedQualExe
            $scOut = & $scPath create $paths.ServiceName binPath= $binArg obj= 'NT AUTHORITY\LocalService' start= demand type= own 2>&1
            if ($LASTEXITCODE -ne 0) {
                Stop-Sc4WithError -Code 'SC_CREATE_FAILED' -Message ("sc.exe create failed (rc=$LASTEXITCODE): " + ($scOut -join ' '))
            }
            $nativeAdapterCalls++
            $selfOut = & $brokerExe --self-check 2>&1
            if ($LASTEXITCODE -ne 0) {
                Stop-Sc4WithError -Code 'BROKER_SELF_CHECK_FAILED' -Message ("Broker --self-check failed (rc=$LASTEXITCODE): " + ($selfOut -join ' '))
            }
        }

        # Record NonceFile hash/size and Service.Created in authoritative ledger
        if (Test-Path -LiteralPath $paths.NonceFile -PathType Leaf) {
            $nfi = Get-Item -LiteralPath $paths.NonceFile -Force
            $ledgerObj.Resources.NonceFile.ExpectedSha256 = (Get-Sc4Sha256Hex -LiteralPath $paths.NonceFile)
            $ledgerObj.Resources.NonceFile.ExpectedBytes  = [int64]$nfi.Length
        }
        $ledgerObj.Resources.Service.Created = $true
        $ledgerObj.Status = 'Deployed'
        Write-Sc4AtomicJson -Path $paths.LedgerPath -Object $ledgerObj

        # Write non-authoritative run_context.json for operator diagnostics only
        if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
            $runCtx = [ordered]@{
                SchemaVersion   = '1.0'
                IsAuthoritative = $false
                Notice          = 'Diagnostic receipt only. Cleanup and recovery strictly require the protected authoritative ownership ledger.'
                RunId           = $runId
                Mode            = $Mode
                LedgerPath      = $paths.LedgerPath
                VerifiedFiles   = $inv.VerifiedFileCount
                NativeAdapterCalls = $nativeAdapterCalls
            }
            Write-Sc4AtomicJson -Path (Join-Path $OutputDir 'run_context.json') -Object $runCtx
        }

        $receipt.Success = $true
        $receipt.Status  = 'Deployed'
        $receipt.NativeAdapterCalls = $nativeAdapterCalls
        $receipt.Details = [ordered]@{
            LedgerPath      = $paths.LedgerPath
            BrokerFileCount = $allBrokerFiles.Count
            QualFileCount   = $qualFiles.Count
            NonceFileHash   = $ledgerObj.Resources.NonceFile.ExpectedSha256
        }
    }

    # ==========================================================================
    # MODE: CLEANUP / RECOVER (Strict OT-01 / OT-03 / OT-04 / OT-05)
    # ==========================================================================
    elseif ($Mode -in @('Cleanup', 'Recover')) {
        $rehearsalFlag = $paths.IsRehearsal
        # Acquire exclusive lock if LedgerDir exists
        if (Test-Path -LiteralPath $paths.LedgerDir -PathType Container) {
            $lockHandle = Enter-Sc4OperationLock -LockPath $paths.LockPath
        }
        # OT-01: Strictly verify authoritative ownership ledger (never consult run_context.json)
        $ledger = Test-Sc4AuthoritativeLedger -LedgerPath $paths.LedgerPath -ExpectedPaths $paths -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag
        $receipt.RunId = $ledger.RunId

        # OT-03 / OT-04 / OT-05: Strict dependency-ordered, non-recursive ownership cleanup
        $cleanup = Invoke-Sc4OwnershipCleanup `
            -Ledger $ledger `
            -ExpectedPaths $paths `
            -AllowCurrentUserOwnerForRehearsal:$rehearsalFlag `
            -ServiceAdapter $RehearsalServiceAdapter `
            -ProcessAdapter $RehearsalProcessAdapter

        # Reconcile authoritative ledger
        $ledger.Status = $cleanup.Status
        if ($cleanup.Completed) {
            $ledger | Add-Member -NotePropertyName 'CleanupCompletedUtc' -NotePropertyValue ((Get-Date).ToUniversalTime().ToString('o')) -Force
        }
        Write-Sc4AtomicJson -Path $paths.LedgerPath -Object $ledger

        $receipt.Success = $cleanup.Completed
        $receipt.Status  = $cleanup.Status
        $receipt.ErrorCode = if ($cleanup.Completed) { $null } else { $cleanup.Status }
        $receipt.ErrorMessage = $cleanup.StopReason
        $receipt.Details = [ordered]@{
            Cleanup = $cleanup
        }
        if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
            Write-Sc4AtomicJson -Path (Join-Path $OutputDir 'cleanup_receipt.json') -Object $receipt
        }
    }
}
catch {
    $receipt.Success = $false
    $receipt.Status = 'Error'
    $receipt.NativeAdapterCalls = $nativeAdapterCalls
    if ($_.Exception.Data.Contains('Sc4ErrorCode')) {
        $receipt.ErrorCode = $_.Exception.Data['Sc4ErrorCode']
    } else {
        $receipt.ErrorCode = 'UNHANDLED_EXCEPTION'
    }
    $receipt.ErrorMessage = $_.Exception.Message
}
finally {
    Exit-Sc4OperationLock -LockHandle $lockHandle
}

$receipt.NativeAdapterCalls = $nativeAdapterCalls
$receipt | ConvertTo-Json -Depth 10
if (-not $receipt.Success) {
    exit 1
}
exit 0
